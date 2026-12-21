using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Infrastructure.Email;
using MoneyMentor.Infrastructure.Persistence;
using MoneyMentor.Operations;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class ExternalBetaReadinessTests(MoneyMentorApiFactory factory)
{
    private const string Password = "BetaPassword1";

    private sealed class InventedIncomeParser : IVoiceActionParser
    {
        public Task<VoiceActions> ParseAsync(string text, DateOnly today, string currency, CancellationToken ct) =>
            Task.FromResult(new VoiceActions([new("LOG_TRANSACTION", new(Type: "income", Amount: 10000,
                Description: "Full and final settlement"))]));
    }

    [Theory]
    [InlineData("Voice", "Text")]
    [InlineData("Voice", "Voice")]
    [InlineData("Text", "Text")]
    public async Task Settlement_waits_for_a_real_amount(string mode, string replyMode)
    {
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddSingleton<IVoiceActionParser>(new InventedIncomeParser())));
        using var client = host.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("settlement"), "Settlement");
        Authorize(client, session.AccessToken);
        async Task<JsonObject> Send(string text, string inputMode)
        {
            var response = await client.PostAsJsonAsync("/api/assistant/messages", new { text, inputMode });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        var question = await Send("I got my full and final settlement from my previous company.", mode);
        Assert.Equal("NeedsClarification", question["status"]!.GetValue<string>());
        Assert.Contains("How much", question["assistantMessage"]!.GetValue<string>());
        Assert.Null(question["transaction"]);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonObject>("/api/transactions"))!["totalCount"]!.GetValue<int>());
        var reply = await Send("₹12,345.50", replyMode);
        Assert.Equal("Responded", reply["status"]!.GetValue<string>());
        Assert.Equal(12345.50m, reply["transaction"]!["amount"]!.GetValue<decimal>());
        Assert.Equal("Income", reply["transaction"]!["type"]!.GetValue<string>());
        Assert.Equal("Full and final settlement", reply["transaction"]!["reason"]!.GetValue<string>());
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonObject>("/api/transactions"))!["totalCount"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("Spent 307 on groceries")]
    public async Task A_different_request_discards_the_unpriced_settlement(string next)
    {
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddSingleton<IVoiceActionParser>(new InventedIncomeParser())));
        using var client = host.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("cancel-settlement"), "Settlement");
        Authorize(client, session.AccessToken);
        var pending = await client.PostAsJsonAsync("/api/assistant/messages", new
        {
            text = "I got my full and final settlement from my previous company.", inputMode = "Voice"
        });
        pending.EnsureSuccessStatusCode();
        var result = await client.PostAsJsonAsync("/api/assistant/messages", new { text = next });
        result.EnsureSuccessStatusCode();
        var tx = (await result.Content.ReadFromJsonAsync<JsonObject>())!["transaction"];
        if (next == "cancel") Assert.Null(tx);
        else Assert.Equal("Expense", tx!["type"]!.GetValue<string>());
        var after = await client.PostAsJsonAsync("/api/assistant/messages", new { text = "10000" });
        after.EnsureSuccessStatusCode();
        Assert.Null((await after.Content.ReadFromJsonAsync<JsonObject>())!["transaction"]);
    }

    [Fact]
    public async Task Chat_sync_is_incremental_reinstallable_and_never_replays_capture()
    {
        const string route = "/api/assistant/history/sync";
        using var client = factory.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("sync"), "Chat sync");
        Authorize(client, session.AccessToken);
        var households = await client.GetFromJsonAsync<JsonObject>("/api/households");
        var householdId = households!["defaultHouseholdId"]!.GetValue<Guid>();
        var batch = Enumerable.Range(0, 40).Select(i => new
        {
            id = Guid.NewGuid(), role = "user", text = $"spent {i + 1} on dinner", sentAt = 1700000000000L + i
        }).ToArray();
        async Task<JsonObject> Sync(object body)
        {
            var response = await client.PostAsJsonAsync(route, body);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        var first = await Sync(new { householdId, messages = batch });
        Assert.Equal(40, first["messages"]!.AsArray().Count);
        var after = first["cursor"]!.GetValue<string>();
        var retry = await Sync(new { householdId, after, messages = batch });
        Assert.Empty(retry["messages"]!.AsArray());
        var late = new { id = Guid.NewGuid(), role = "assistant", text = "Earlier answer", sentAt = 1600000000000L, contextId = Guid.NewGuid() };
        var delta = await Sync(new { householdId, after, messages = new[] { late } });
        Assert.Equal(late.contextId, Assert.Single(delta["messages"]!.AsArray())!["contextId"]!.GetValue<Guid>());
        var restored = await Sync(new { householdId, messages = Array.Empty<object>() });
        Assert.True(restored["hasMore"]!.GetValue<bool>());
        Assert.Equal(after, restored["cursor"]!.GetValue<string>());
        Assert.Equal(batch.Select(x => x.id), restored["messages"]!.AsArray().Select(m => m!["id"]!.GetValue<Guid>()));
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonObject>("/api/transactions"))!["totalCount"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route,
            new { householdId, messages = new[] { late with { role = "system" } } })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(route,
            new { householdId, messages = new[] { late with { text = "Changed" } } })).StatusCode);
    }

    [Fact]
    public async Task First_transaction_month_uses_all_visible_dates_and_ignores_trash()
    {
        using var client = factory.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("month-range"), "Months");
        Authorize(client, session.AccessToken);
        async Task<string?> Earliest()
        {
            var page = await client.GetFromJsonAsync<JsonObject>("/api/transactions?month=2026-06");
            Assert.Empty(page!["items"]!.AsArray());
            return page["firstTransactionMonth"]?.GetValue<string>();
        }
        Assert.Null(await Earliest());
        async Task<Guid> Log(string transactionDate)
        {
            var response = await client.PostAsJsonAsync("/api/assistant/messages", new { text = "spent 120 on lunch", transactionDate });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!["transaction"]!["id"]!.GetValue<Guid>();
        }
        await Log("2026-07-01");
        var oldest = await Log("2026-05-10");
        Assert.Equal("2026-05", await Earliest());
        (await client.DeleteAsync($"/api/transactions/{oldest}")).EnsureSuccessStatusCode();
        Assert.Equal("2026-07", await Earliest());
        (await client.PostAsync($"/api/transactions/{oldest}/restore", null)).EnsureSuccessStatusCode();
        Assert.Equal("2026-05", await Earliest());
    }

    [Fact]
    public async Task Tracking_date_questions_are_read_only_even_with_a_quoted_amount_or_missing_context()
    {
        using var client = factory.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("tracking"), "Travel test");
        Authorize(client, session.AccessToken);
        async Task<JsonObject> SendAsync(object body)
        {
            var response = await client.PostAsJsonAsync("/api/assistant/messages", body);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }

        var saved = await SendAsync(new { text = "spent 8500 on a flight", transactionDate = "2026-06-08" });
        var original = saved["transaction"]!;
        var first = await SendAsync(new { text = "Where did I spend most of my money last month?" });
        Assert.Equal("Travel", first["financeAnswer"]!["categoryName"]!.GetValue<string>());
        var financeContextId = first["financeAnswer"]!["contextId"]!.GetValue<Guid>();
        const string question = "When did I track the travel? That is 8,500.";
        foreach (var (text, inputMode) in new[] { (question, "Text"), ("When did I track that?", "Text"),
            ("when did i track travel 8500", "Voice") })
        {
            var reply = await SendAsync(new { text, inputMode, financeContextId });
            Assert.Equal("AskFinanceQuestion", reply["intent"]!.GetValue<string>());
            Assert.Equal("Responded", reply["status"]!.GetValue<string>());
            Assert.Null(reply["transaction"]);
            Assert.Empty(reply["transactions"]!.AsArray());
            Assert.Contains("logged on 2 Jul 2026", reply["assistantMessage"]!.GetValue<string>());
            Assert.Contains("transaction date 8 Jun 2026", reply["assistantMessage"]!.GetValue<string>());
            financeContextId = reply["financeAnswer"]!["contextId"]!.GetValue<Guid>();
        }
        var missing = await SendAsync(new { text = question });
        Assert.Equal("NeedsClarification", missing["status"]!.GetValue<string>());
        Assert.Equal("AskFinanceQuestion", missing["intent"]!.GetValue<string>());
        Assert.Null(missing["transaction"]);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
        var household = original["householdId"]!.GetValue<Guid>();
        var entries = await db.Transactions.Where(row => row.HouseholdId == household).ToArrayAsync();
        Assert.Equal(original["id"]!.GetValue<Guid>(), Assert.Single(entries).Id);
    }

    [Fact]
    public async Task Health_checks_report_live_and_migrated_postgresql_ready()
    {
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Rate_limit_returns_problem_details_and_retry_after()
    {
        await using var limitedFactory = new RateLimitedApiFactory(
            factory.ConnectionString,
            factory.Clock,
            factory.EmailSender);
        using var client = limitedFactory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/public/privacy")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/public/privacy")).StatusCode);
        var rejected = await client.GetAsync("/api/public/privacy");
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(rejected.Headers.RetryAfter is not null || rejected.Headers.Contains("Retry-After"));
        var problem = await rejected.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(429, problem!["status"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(problem["traceId"]?.GetValue<string>()));
    }

    [Fact]
    public void Production_configuration_rejects_localhost_cors()
    {
        using var invalidFactory = new InvalidProductionApiFactory();
        var exception = Assert.ThrowsAny<Exception>(() => invalidFactory.CreateClient());
        Assert.Contains("CORS", exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Production_configuration_accepts_environment_localhost_cors_when_enabled()
    {
        await using var localCorsFactory = new LocalCorsProductionApiFactory(factory.ConnectionString);
        using var client = localCorsFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var request = new HttpRequestMessage(HttpMethod.Options, "/health/live");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.Add("Access-Control-Request-Method", "GET");

        using var response = await client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        Assert.Equal(
            "http://localhost:3000",
            response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Parallel_first_logins_provision_one_profile_personal_household_and_membership()
    {
        var email = UniqueEmail("parallel");
        var authUserId = await factory.SeedIdentityUserAsync(email, Password, "Parallel User");
        var clients = Enumerable.Range(0, 8).Select(_ => factory.CreateClient()).ToArray();

        var responses = await Task.WhenAll(clients.Select(client => client.PostAsJsonAsync(
            "/api/auth/login",
            new { email, password = Password })));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
        var profiles = await db.UserProfiles
            .Where(profile => profile.AuthProvider == "local" && profile.AuthSubject == authUserId.ToString())
            .ToArrayAsync();
        var profile = Assert.Single(profiles);
        var personalHousehold = Assert.Single(await db.Households
            .Where(household => household.CreatedByUserProfileId == profile.Id
                && household.Kind == HouseholdKind.Personal)
            .ToArrayAsync());
        Assert.Single(await db.HouseholdMembers
            .Where(member => member.HouseholdId == personalHousehold.Id
                && member.UserProfileId == profile.Id
                && member.Role == HouseholdRole.Owner)
            .ToArrayAsync());
    }

    [Fact]
    public async Task Personal_defaults_two_user_visibility_viewer_denial_and_invitation_history_work()
    {
        using var ownerClient = factory.CreateClient();
        using var viewerClient = factory.CreateClient();
        using var outsiderClient = factory.CreateClient();
        var owner = await SignupAsync(ownerClient, UniqueEmail("owner"), "Household Owner");
        var viewerEmail = UniqueEmail("viewer");
        var viewer = await SignupAsync(viewerClient, viewerEmail, "Household Viewer");
        var outsider = await SignupAsync(outsiderClient, UniqueEmail("outsider"), "Outsider");
        Authorize(ownerClient, owner.AccessToken);
        Authorize(viewerClient, viewer.AccessToken);
        Authorize(outsiderClient, outsider.AccessToken);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
            var ownerProfile = await db.UserProfiles.SingleAsync(profile => profile.AuthSubject == owner.UserId);
            ownerProfile.Plan = UserPlan.Premium;
            ownerProfile.DefaultTransactionVisibility = TransactionVisibility.Household;
            await db.SaveChangesAsync();
        }

        var createHousehold = await ownerClient.PostAsJsonAsync(
            "/api/households",
            new { name = "Beta family" });
        createHousehold.EnsureSuccessStatusCode();
        var householdId = (await createHousehold.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();

        var invitationResponse = await ownerClient.PostAsJsonAsync(
            $"/api/households/{householdId}/invitations",
            new { email = viewerEmail, role = "Viewer" });
        invitationResponse.EnsureSuccessStatusCode();
        var expiredInvitationId = (await invitationResponse.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await ownerClient.PostAsJsonAsync(
                $"/api/households/{householdId}/invitations",
                new { email = viewerEmail, role = "Viewer" })).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
            var expiredInvitation = await db.HouseholdInvitations.SingleAsync(
                invitation => invitation.Id == expiredInvitationId);
            expiredInvitation.ExpiresAt = factory.Clock.GetUtcNow().AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        Guid invitationId;
        using (var dispatcher = ActivatorUtilities.CreateInstance<InvitationEmailDispatcher>(factory.Services))
        {
            await dispatcher.StartAsync(CancellationToken.None);
            try
            {
                invitationResponse = await ownerClient.PostAsJsonAsync(
                    $"/api/households/{householdId}/invitations",
                    new { email = viewerEmail, role = "Viewer" });
                invitationResponse.EnsureSuccessStatusCode();
                invitationId = (await invitationResponse.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
                await WaitForEmailAsync(viewerEmail);
            }
            finally
            {
                await dispatcher.StopAsync(CancellationToken.None);
            }
        }

        var received = await viewerClient.GetFromJsonAsync<JsonArray>("/api/households/invitations");
        Assert.Contains(received!, item => item!["id"]!.GetValue<Guid>() == invitationId);
        (await viewerClient.PostAsync($"/api/households/invitations/{invitationId}/accept", null))
            .EnsureSuccessStatusCode();

        var capture = await ownerClient.PostAsJsonAsync(
            "/api/assistant/messages",
            new { text = "groceries for 110 from local market", inputMode = "Text", householdId });
        capture.EnsureSuccessStatusCode();
        var captureJson = await capture.Content.ReadFromJsonAsync<JsonObject>();
        var transactionId = captureJson!["transaction"]!["id"]!.GetValue<Guid>();

        const string sync = "/api/assistant/history/sync";
        var syncBody = new { householdId, messages = new[] { new { id = Guid.NewGuid(), role = "assistant",
            text = "Recorded", sentAt = 1700000000000L, transactionId } } };
        var ownerHistory = await ownerClient.PostAsJsonAsync(sync, syncBody);
        ownerHistory.EnsureSuccessStatusCode();
        Assert.Single((await ownerHistory.Content.ReadFromJsonAsync<JsonObject>())!["transactions"]!.AsArray());
        var read = new { householdId, messages = Array.Empty<object>() };
        var viewerHistory = await viewerClient.PostAsJsonAsync(sync, read);
        viewerHistory.EnsureSuccessStatusCode();
        Assert.Empty((await viewerHistory.Content.ReadFromJsonAsync<JsonObject>())!["messages"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsJsonAsync(sync, read)).StatusCode);

        var viewerFamilyRead = await viewerClient.GetAsync($"/api/transactions?householdId={householdId}");
        viewerFamilyRead.EnsureSuccessStatusCode();
        var viewerItems = (await viewerFamilyRead.Content.ReadFromJsonAsync<JsonObject>())!["items"]!.AsArray();
        Assert.Contains(viewerItems, item => item!["id"]!.GetValue<Guid>() == transactionId);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewerClient.DeleteAsync($"/api/transactions/{transactionId}")).StatusCode);

        var personalRead = await viewerClient.GetFromJsonAsync<JsonObject>("/api/transactions");
        Assert.DoesNotContain(
            personalRead!["items"]!.AsArray(),
            item => item!["id"]!.GetValue<Guid>() == transactionId);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsiderClient.GetAsync($"/api/transactions?householdId={householdId}")).StatusCode);

        var sent = await ownerClient.GetFromJsonAsync<JsonArray>(
            $"/api/households/{householdId}/invitations");
        Assert.Contains(
            sent!,
            item => item!["id"]!.GetValue<Guid>() == invitationId
                && item["deliveryStatus"]!.GetValue<string>() == "Sent");
        Assert.Contains(factory.EmailSender.Messages, message => message.To == viewerEmail);

        var export = await ownerClient.GetFromJsonAsync<JsonObject>("/api/privacy/export");
        Assert.Equal(1, export!["schemaVersion"]!.GetValue<int>());
        Assert.Contains(
            export["transactions"]!.AsArray(),
            item => item!["id"]!.GetValue<Guid>() == transactionId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
            var viewerProfile = await db.UserProfiles.SingleAsync(profile => profile.AuthSubject == viewer.UserId);
            var membership = await db.HouseholdMembers.SingleAsync(member =>
                member.HouseholdId == householdId && member.UserProfileId == viewerProfile.Id);
            membership.Role = HouseholdRole.Member;
            await db.SaveChangesAsync();
        }

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/api/privacy/account")
        {
            Content = JsonContent.Create(new { password = Password, confirmation = "DELETE" })
        };
        Assert.Equal(HttpStatusCode.NoContent, (await ownerClient.SendAsync(deleteRequest)).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
            var anonymized = await db.Transactions.SingleAsync(transaction => transaction.Id == transactionId);
            Assert.Null(anonymized.UserProfileId);
            Assert.Equal(string.Empty, anonymized.SourceText);
            Assert.Null(anonymized.MerchantName);
            Assert.Null(anonymized.Description);
            Assert.DoesNotContain(
                await db.UserProfiles.Select(profile => profile.AuthSubject).ToArrayAsync(),
                subject => subject == owner.UserId);
        }
    }

    [Fact]
    public async Task Profile_timezone_drives_default_date_and_delete_restore_trash()
    {
        using var client = factory.CreateClient();
        var session = await SignupAsync(client, UniqueEmail("timezone"), "Timezone User");
        Authorize(client, session.AccessToken);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await client.PatchAsJsonAsync("/api/settings/me", new { plan = "Premium" })).StatusCode);

        var capture = await client.PostAsJsonAsync(
            "/api/assistant/messages",
            new { text = "petrol 250", inputMode = "Text" });
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<JsonObject>();
        var transaction = captured!["transaction"]!.AsObject();
        Assert.Equal("2026-07-02", transaction["transactionDate"]!.GetValue<string>());
        var transactionId = transaction["id"]!.GetValue<Guid>();

        var deleted = await client.DeleteAsync($"/api/transactions/{transactionId}");
        deleted.EnsureSuccessStatusCode();
        var trash = await client.GetFromJsonAsync<JsonObject>("/api/transactions/trash");
        Assert.Contains(trash!["items"]!.AsArray(), item => item!["id"]!.GetValue<Guid>() == transactionId);
        (await client.PostAsync($"/api/transactions/{transactionId}/restore", null)).EnsureSuccessStatusCode();
        trash = await client.GetFromJsonAsync<JsonObject>("/api/transactions/trash");
        Assert.DoesNotContain(trash!["items"]!.AsArray(), item => item!["id"]!.GetValue<Guid>() == transactionId);

        (await client.DeleteAsync($"/api/transactions/{transactionId}")).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
        var expiredTrash = await db.Transactions.SingleAsync(item => item.Id == transactionId);
        expiredTrash.PurgeAfter = factory.Clock.GetUtcNow().AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.Equal(
            1,
            await scope.ServiceProvider.GetRequiredService<ITransactionService>()
                .PurgeDeletedAsync(CancellationToken.None));
        Assert.False(await db.Transactions.AnyAsync(item => item.Id == transactionId));
    }

    [Fact]
    public async Task Refresh_replay_revokes_session_and_logout_invalidates_access_token()
    {
        using var client = factory.CreateClient();
        var signupResponse = await SignupResponseAsync(client, UniqueEmail("refresh"), "Refresh User");
        var oldCookie = ExtractRefreshCookie(signupResponse.Response);

        using var refreshRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshRequest.Headers.Add("Cookie", oldCookie);
        var refreshResponse = await client.SendAsync(refreshRequest);
        refreshResponse.EnsureSuccessStatusCode();
        var refreshed = await ReadSessionAsync(refreshResponse);

        using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false
        });
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        replayRequest.Headers.Add("Cookie", oldCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replayClient.SendAsync(replayRequest)).StatusCode);

        Authorize(client, refreshed.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);

        var logoutSignup = await SignupResponseAsync(client, UniqueEmail("logout"), "Logout User");
        Authorize(client, logoutSignup.Session.AccessToken);
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logoutRequest.Headers.Add("Cookie", ExtractRefreshCookie(logoutSignup.Response));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(logoutRequest)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Existing_user_is_consent_gated_and_lockout_is_generic()
    {
        using var client = factory.CreateClient();
        var email = UniqueEmail("consent");
        await factory.SeedIdentityUserAsync(email, Password, "Consent User");
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        var session = await ReadSessionAsync(login);
        Assert.True(session.RequiresPrivacyConsent);
        Authorize(client, session.AccessToken);
        Assert.Equal((HttpStatusCode)428, (await client.GetAsync("/api/settings/me")).StatusCode);
        (await client.PostAsJsonAsync(
            "/api/privacy/consents",
            new { policyVersion = "2026-07-26-ai-planning.1", accepted = true }))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/settings/me")).StatusCode);

        var lockoutEmail = UniqueEmail("lockout");
        await factory.SeedIdentityUserAsync(lockoutEmail, Password, "Lockout User");
        string? firstError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failed = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { email = lockoutEmail, password = "WrongPassword1" });
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
            var error = await failed.Content.ReadAsStringAsync();
            firstError ??= error;
            Assert.Equal(firstError, error);
        }
        var locked = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { email = lockoutEmail, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(firstError, await locked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Premium_changes_require_the_audited_operator_command()
    {
        using var client = factory.CreateClient();
        var email = UniqueEmail("entitlement");
        await SignupAsync(client, email, "Entitlement User");

        var exitCode = await OperationsCommand.RunAsync(
            [
                "entitlement",
                "grant",
                "--email", email,
                "--operator", "beta-operator@moneymentor.test",
                "--reason", "Integration test grant"
            ],
            factory.ConnectionString);
        Assert.Equal(0, exitCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneyMentorDbContext>();
        var profile = await db.UserProfiles.SingleAsync(item => item.Email == email);
        Assert.Equal(UserPlan.Premium, profile.Plan);
        var change = await db.EntitlementChanges.SingleAsync(item => item.UserProfileId == profile.Id);
        Assert.Equal(UserPlan.Free, change.PreviousPlan);
        Assert.Equal(UserPlan.Premium, change.NewPlan);
        Assert.Equal("beta-operator@moneymentor.test", change.Operator);
        Assert.Equal("Integration test grant", change.Reason);
    }

    private static async Task<TestSession> SignupAsync(HttpClient client, string email, string displayName) =>
        (await SignupResponseAsync(client, email, displayName)).Session;

    private static async Task<(HttpResponseMessage Response, TestSession Session)> SignupResponseAsync(
        HttpClient client,
        string email,
        string displayName)
    {
        var response = await client.PostAsJsonAsync("/api/auth/users", new
        {
            email,
            password = Password,
            displayName,
            privacyPolicyVersion = "2026-07-26-ai-planning.1",
            acceptPrivacyPolicy = true
        });
        response.EnsureSuccessStatusCode();
        return (response, await ReadSessionAsync(response));
    }

    private static async Task<TestSession> ReadSessionAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonObject>();
        return new TestSession(
            json!["accessToken"]!.GetValue<string>(),
            json["user"]!["id"]!.GetValue<string>(),
            json["requiresPrivacyConsent"]!.GetValue<bool>());
    }

    private static void Authorize(HttpClient client, string accessToken) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

    private static string ExtractRefreshCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("mm_refresh=", StringComparison.Ordinal))
            .Split(';')[0];

    private static string UniqueEmail(string prefix) =>
        $"{prefix}-{Guid.NewGuid():N}@moneymentor.test";

    private async Task WaitForEmailAsync(string email)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!factory.EmailSender.Messages.Any(message => message.To == email))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private sealed record TestSession(
        string AccessToken,
        string UserId,
        bool RequiresPrivacyConsent);
}
