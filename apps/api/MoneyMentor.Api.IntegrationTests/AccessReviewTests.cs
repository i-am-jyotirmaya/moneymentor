using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Registration;
using MoneyMentor.Infrastructure.Persistence;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class AccessReviewTests(MoneyMentorApiFactory factory)
{
    private const string Api = "/api/admin/access-requests";
    private const string Shell = "/ops/access-requests";
    private const string Bookmark = "integration-test-bookmark-only";
    private const string Password = "MvpPassword1";
    private static string Email() => $"review-{Guid.NewGuid():N}@moneymentor.test";

    private WebApplicationFactory<Program> Host(Guid owner, RecordingEmailSender sender, bool enabled = true) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "RequestOnly");
            builder.UseSetting("AccessReview:Enabled", enabled.ToString());
            builder.UseSetting("AccessReview:OwnerUserId", owner.ToString());
            builder.UseSetting("AccessReview:BookmarkKey", Bookmark);
            builder.UseSetting("RateLimits:AccessRequestsPerHour", "10000");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITransactionalEmailSender>();
                services.AddSingleton<ITransactionalEmailSender>(sender);
            });
        });

    private async Task<(string Email, Guid Id, string Token)> CreateAccountAsync()
    {
        using var client = factory.CreateClient();
        var email = Email();
        var signup = await client.PostAsJsonAsync("/api/auth/users", new
        {
            email, displayName = "Tester", password = Password,
            privacyPolicyVersion = "2026-07-26-ai-planning.1", acceptPrivacyPolicy = true
        });
        signup.EnsureSuccessStatusCode();
        var session = (await signup.Content.ReadFromJsonAsync<JsonObject>())!;
        return (email, session["user"]!["id"]!.GetValue<Guid>(), session["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public async Task Queue_numbers_are_stable_ordered_unique_and_shared_across_entry_points()
    {
        await using var host = Host(Guid.NewGuid(), new RecordingEmailSender());
        using var client = host.CreateClient();
        var emails = new[] { Email(), Email(), Email() };
        foreach (var email in emails)
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/auth/access-requests",
                new { name = "Tester", email })).StatusCode);

        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IMvpAccessService>();
        var first = (await service.ListAsync("pending", CancellationToken.None))
            .Where(item => emails.Contains(item.Email)).ToArray();
        Assert.Equal(emails, first.Select(item => item.Email));
        Assert.All(first, item => Assert.True(item.QueueNumber > 0));
        Assert.Equal(3, first.Select(item => item.QueueNumber).Distinct().Count());
        Assert.True(first[0].QueueNumber < first[1].QueueNumber && first[1].QueueNumber < first[2].QueueNumber);

        // A case-insensitive duplicate is a no-op, even under concurrent submissions.
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            client.PostAsJsonAsync("/api/auth/access-requests", new { name = "Different", email = emails[0].ToUpperInvariant() })));
        Assert.All(duplicates, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var page = await service.ListPageAsync("pending", first[0].QueueNumber - 1, 2, CancellationToken.None);
        Assert.Equal(first.Take(2).Select(item => item.QueueNumber), page.Items.Select(item => item.QueueNumber));
        Assert.Equal(first[1].QueueNumber, page.NextAfter);
        var next = await service.ListPageAsync("pending", page.NextAfter!.Value, 2, CancellationToken.None);
        Assert.Equal(first[2].QueueNumber, next.Items[0].QueueNumber);
        Assert.Equal("Tester", page.Items[0].Name);
    }

    [Fact]
    public async Task Disabled_console_routes_are_not_mapped()
    {
        await using var host = Host(Guid.NewGuid(), new RecordingEmailSender(), enabled: false);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Shell + "/" + Bookmark)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(Api + "/login", new { email = Email(), password = Password })).StatusCode);
    }

    [Fact]
    public async Task Owner_only_dashboard_login_review_and_logout_preserve_invitation_workflow()
    {
        var owner = await CreateAccountAsync();
        var other = await CreateAccountAsync();
        var sender = new RecordingEmailSender();
        await using var host = Host(owner.Id, sender);
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(Shell + "/wrong-bookmark")).StatusCode);
        var html = await anonymous.GetAsync(Shell + "/" + Bookmark);
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.True(html.Headers.CacheControl!.NoStore);
        Assert.Contains("frame-ancestors 'none'", Assert.Single(html.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(Shell + "/dashboard.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(Shell + "/dashboard.css")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Api)).StatusCode);

        var email = Email();
        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync("/api/auth/access-requests",
            new { name = "Early tester", email })).StatusCode);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorAuthDbContext>();
        var entry = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.Email == email);
        Assert.Empty(sender.Messages);

        using var outsider = host.CreateClient();
        outsider.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(Api)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsync($"{Api}/{entry.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync(Api + "/login", new { email = other.Email, password = Password })).StatusCode);
        Assert.Empty(sender.Messages);

        using var reviewer = host.CreateClient();
        var login = await reviewer.PostAsJsonAsync(Api + "/login", new { email = owner.Email, password = Password });
        login.EnsureSuccessStatusCode();
        Assert.False(login.Headers.Contains("Set-Cookie"));
        Assert.True(login.Headers.CacheControl!.NoStore);
        var session = (await login.Content.ReadFromJsonAsync<JsonObject>())!;
        reviewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session["accessToken"]!.GetValue<string>());
        using (var foreign = new HttpRequestMessage(HttpMethod.Post, $"{Api}/{entry.Id}/approve"))
        {
            foreign.Headers.Add("Origin", "https://evil.example");
            var denied = await reviewer.SendAsync(foreign);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        }
        Assert.Empty(sender.Messages);
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.GetAsync(Api + "?limit=1000")).StatusCode);
        var page = await reviewer.GetAsync($"{Api}?status=pending&after={entry.QueueNumber - 1}&limit=1");
        page.EnsureSuccessStatusCode();
        Assert.True(page.Headers.CacheControl!.NoStore);
        var response = (await page.Content.ReadFromJsonAsync<JsonObject>())!;
        var request = response["items"]![0]!;
        Assert.Equal(entry.QueueNumber, request["queueNumber"]!.GetValue<long>());
        Assert.Equal(email, request["email"]!.GetValue<string>());
        Assert.Null(request["tokenHash"]);
        Assert.Null(request["lastDeliveryError"]);

        Assert.Equal(HttpStatusCode.NoContent, (await reviewer.PostAsync($"{Api}/{entry.Id}/approve", null)).StatusCode);
        var message = Assert.Single(sender.Messages);
        Assert.Equal(email, message.To);
        var approved = await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.Id == entry.Id);
        Assert.Equal("Approved", approved.Status);
        Assert.Equal(entry.QueueNumber, approved.QueueNumber);
        Assert.Equal($"owner:{owner.Id}", approved.ReviewedBy);
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsync($"{Api}/{entry.Id}/approve", null)).StatusCode);
        Assert.Single(sender.Messages);
        Assert.Equal(HttpStatusCode.NoContent, (await reviewer.PostAsync(Api + "/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await reviewer.GetAsync(Api)).StatusCode);
    }
}
