using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Registration;
using MoneyMentor.Infrastructure.Identity;
using MoneyMentor.Infrastructure.Persistence;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class LandingWaitlistTests(MoneyMentorApiFactory factory)
{
    private const string Path = "/api/public/waitlist";
    private const string Origin = "https://spndrr.com";
    private const string AppOrigin = "https://app.moneymentor.test";

    private WebApplicationFactory<Program> Host(bool enabled = true, int limit = 10000,
        string mode = "RequestOnly", RecordingEmailSender? sender = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LandingWaitlist:Enabled", enabled.ToString());
            builder.UseSetting("LandingWaitlist:AllowedOrigins:0", Origin);
            builder.UseSetting("LandingWaitlist:AllowedOrigins:1", "https://www.spndrr.com");
            builder.UseSetting("Cors:AllowedOrigins:0", AppOrigin);
            builder.UseSetting("Registration:Mode", mode);
            builder.UseSetting("RateLimits:AccessRequestsPerHour", limit.ToString());
            if (sender is not null)
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ITransactionalEmailSender>();
                    services.AddSingleton<ITransactionalEmailSender>(sender);
                });
        });

    private static string Email() => $"landing-{Guid.NewGuid():N}@moneymentor.test";
    private static object Body(string email, string name = "Tester") =>
        new { name, email, contactRequested = true };

    private static HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", Origin);
        return client;
    }

    [Fact]
    public async Task Disabled_by_default_and_open_registration_mode_do_not_persist_landing_submissions()
    {
        var email = Email();
        // Main appsettings has Enabled=false; do not set the feature flag on this host.
        await using var disabled = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "RequestOnly");
            builder.UseSetting("RateLimits:AccessRequestsPerHour", "10000");
        });
        using var client = Client(disabled);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Path, Body(email))).StatusCode);
        await using var open = Host(mode: "Open");
        using var openClient = Client(open);
        Assert.Equal(HttpStatusCode.NotFound, (await openClient.PostAsJsonAsync(Path, Body(email))).StatusCode);
        using var scope = disabled.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>();
        Assert.False(await db.MvpAccessRequests.AnyAsync(item => item.NormalizedEmail == email.ToUpperInvariant()));

        // The original invitation request endpoint is independent of this feature flag.
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.PostAsJsonAsync("/api/auth/access-requests", new { name = "Tester", email })).StatusCode);
        Assert.Equal("RequestOnly", (await client.GetFromJsonAsync<JsonObject>("/api/auth/registration"))!["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task Concurrent_submissions_and_existing_accounts_are_private_and_idempotent()
    {
        var sender = new RecordingEmailSender();
        await using var host = Host(sender: sender);
        using var client = Client(host);
        var email = Email();
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(index =>
            client.PostAsJsonAsync(Path, Body(index % 2 == 0 ? email : $" {email.ToUpperInvariant()} ", " Tester "))));
        Assert.All(responses, response =>
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        });
        var bodies = await Task.WhenAll(responses.Select(response => response.Content.ReadAsStringAsync()));
        Assert.Single(bodies.Distinct());
        Assert.DoesNotContain(email, bodies[0], StringComparison.OrdinalIgnoreCase);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>();
        var entry = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.NormalizedEmail == email.ToUpperInvariant());
        Assert.Equal("Tester", entry.Name);
        Assert.Equal("Pending", entry.Status);
        Assert.True(entry.QueueNumber > 0);
        Assert.Contains("Landing waitlist", entry.Reason!);
        Assert.Null(entry.TokenHash);
        Assert.Null(entry.ReviewedAt);
        Assert.False(await db.Users.AnyAsync(item => item.NormalizedEmail == email.ToUpperInvariant()));
        var appDb = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
        Assert.False(await appDb.UserProfiles.AnyAsync(item => item.Email.ToUpper() == email.ToUpperInvariant()));
        Assert.Empty(sender.Messages);
        var signup = await client.PostAsJsonAsync("/api/auth/users", new
        {
            email, displayName = "Tester", password = "MvpPassword1",
            acceptPrivacyPolicy = true, privacyPolicyVersion = "2026-07-26-ai-planning.1"
        });
        Assert.Equal(HttpStatusCode.Forbidden, signup.StatusCode);

        var existing = Email();
        await factory.SeedIdentityUserAsync(existing, "MvpPassword1", "Existing");
        var existingResponse = await client.PostAsJsonAsync(Path, Body(existing));
        Assert.Equal(HttpStatusCode.Accepted, existingResponse.StatusCode);
        Assert.Equal(bodies[0], await existingResponse.Content.ReadAsStringAsync());
        Assert.False(await db.MvpAccessRequests.AnyAsync(item => item.NormalizedEmail == existing.ToUpperInvariant()));
        Assert.Empty(sender.Messages);
    }

    [Fact]
    public async Task Approval_remains_manual_and_landing_duplicates_never_replace_review_or_token()
    {
        var sender = new RecordingEmailSender();
        await using var host = Host(sender: sender);
        using var client = Client(host);
        var email = Email();
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync(Path, Body(email))).StatusCode);
        Assert.Empty(sender.Messages);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>();
        var before = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.NormalizedEmail == email.ToUpperInvariant());
        await scope.ServiceProvider.GetRequiredService<IMvpAccessService>()
            .ReviewAsync(before.Id, "approve", "test-operator", CancellationToken.None);
        Assert.Single(sender.Messages);
        var approved = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.Id == before.Id);
        Assert.NotNull(approved.TokenHash);
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.PostAsJsonAsync(Path, Body(email.ToUpperInvariant(), "Different"))).StatusCode);
        var after = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.Id == before.Id);
        Assert.Equal("Approved", after.Status);
        Assert.Equal(approved.TokenHash, after.TokenHash);
        Assert.Equal(approved.ExpiresAt, after.ExpiresAt);
        Assert.Equal(approved.Name, after.Name);
        Assert.Equal(approved.RequestedAt, after.RequestedAt);
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task Only_the_landing_origins_get_noncredentialed_cors_and_can_submit()
    {
        await using var host = Host();
        using var client = host.CreateClient();
        foreach (var origin in new[] { Origin, "https://www.spndrr.com" })
        {
            using var preflight = new HttpRequestMessage(HttpMethod.Options, Path);
            preflight.Headers.Add("Origin", origin);
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
            var response = await client.SendAsync(preflight);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
            Assert.Contains("POST", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")));
        }

        var email = Email();
        foreach (var origin in new[] { AppOrigin, "https://spndrr.com.evil.test", "null", "" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(Body(email)) };
            if (origin.Length > 0) request.Headers.Add("Origin", origin);
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }

        using var rejectedPreflight = new HttpRequestMessage(HttpMethod.Options, Path);
        rejectedPreflight.Headers.Add("Origin", AppOrigin);
        rejectedPreflight.Headers.Add("Access-Control-Request-Method", "POST");
        Assert.False((await client.SendAsync(rejectedPreflight)).Headers.Contains("Access-Control-Allow-Origin"));

        // Original app CORS keeps credentials and does not get the landing origins.
        using var original = new HttpRequestMessage(HttpMethod.Get, "/api/auth/registration");
        original.Headers.Add("Origin", AppOrigin);
        var originalResponse = await client.SendAsync(original);
        Assert.Equal(AppOrigin, Assert.Single(originalResponse.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(originalResponse.Headers.GetValues("Access-Control-Allow-Credentials")));

        using var landingOnAuth = new HttpRequestMessage(HttpMethod.Get, "/api/auth/registration");
        landingOnAuth.Headers.Add("Origin", Origin);
        Assert.False((await client.SendAsync(landingOnAuth)).Headers.Contains("Access-Control-Allow-Origin"));

        using var scope = host.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>().MvpAccessRequests
            .AnyAsync(item => item.NormalizedEmail == email.ToUpperInvariant()));
    }

    [Fact]
    public async Task Invalid_input_and_oversized_bodies_never_persist()
    {
        await using var host = Host();
        using var client = Client(host);
        var email = Email();
        object[] invalid =
        [
            new { name = "", email, contactRequested = true },
            new { name = new string('a', 129), email, contactRequested = true },
            new { name = "Bad\u0000Name", email, contactRequested = true },
            new { name = "Tester", email, contactRequested = false },
            new { name = "Tester", email },
            new { name = "Tester", email = "not-an-email", contactRequested = true },
            new { name = "Tester", email = new string('a', 255) + "@example.test", contactRequested = true },
            new { name = "Tester", email, contactRequested = true, status = "Approved" }
        ];
        foreach (var body in invalid)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Path, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsync(Path, new StringContent("{", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await client.PostAsync(Path, new StringContent("name=Tester", Encoding.UTF8, "application/x-www-form-urlencoded"))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await client.PostAsync(Path, new StringContent(new string('x', 4097), Encoding.UTF8, "application/json"))).StatusCode);
        using var scope = host.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>().MvpAccessRequests
            .AnyAsync(item => item.NormalizedEmail == email.ToUpperInvariant()));
    }

    [Fact]
    public async Task Rate_limit_is_shared_with_invitation_requests_and_exposes_retry_after()
    {
        await using var host = Host(limit: 2);
        using var client = Client(host);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync(Path, Body(Email()))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.PostAsJsonAsync("/api/auth/access-requests", new { name = "Tester", email = Email() })).StatusCode);
        var response = await client.PostAsJsonAsync(Path, Body(Email()));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(response.Headers.Contains("Retry-After"));
        Assert.Contains("Retry-After", string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers")),
            StringComparison.OrdinalIgnoreCase);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }
}
