using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Privacy;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.Dashboard;
using MoneyMentor.Infrastructure.JudgementReports;
using MoneyMentor.Infrastructure.Persistence;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class TransactionSemanticSearchTests(MoneyMentorApiFactory factory) : IClassFixture<MoneyMentorApiFactory>
{
    [Fact]
    public async Task BackfillBatchesByOwnerAndSearchPreservesScopeFreshnessAndConsent()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<MoneyMentorDbContext>().UseNpgsql(factory.ConnectionString).Options;
        await using var db = new MoneyMentorDbContext(options);
        var owner = CreateUser();
        var other = CreateUser();
        var household = new Household { Name = "Semantic scope", CreatedByUserProfileId = owner.Id };
        db.UserProfiles.AddRange(owner, other);
        db.Households.Add(household);
        db.HouseholdMembers.AddRange(
            new HouseholdMember { HouseholdId = household.Id, UserProfileId = owner.Id, Role = HouseholdRole.Owner, Status = HouseholdMemberStatus.Active },
            new HouseholdMember { HouseholdId = household.Id, UserProfileId = other.Id, Role = HouseholdRole.Member, Status = HouseholdMemberStatus.Active });
        var consent = new PrivacyConsent { UserProfileId = owner.Id, PolicyVersion = PrivacyPolicy.CurrentVersion };
        db.PrivacyConsents.AddRange(consent, new PrivacyConsent { UserProfileId = other.Id, PolicyVersion = PrivacyPolicy.CurrentVersion });
        var photo = CreateTransaction(owner.Id, "wedding photographer booking");
        var venue = CreateTransaction(owner.Id, "wedding venue deposit");
        var privateOther = CreateTransaction(other.Id, "other wedding photographer");
        var deleted = CreateTransaction(owner.Id, "deleted wedding photographer");
        deleted.DeletedAt = factory.Clock.GetUtcNow();
        var income = CreateTransaction(owner.Id, "income wedding photographer");
        income.Type = TransactionType.Income;
        db.Transactions.AddRange(photo, venue, privateOther, deleted, income);
        await db.SaveChangesAsync(ct);

        var handler = new EmbeddingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.com/v1/") };
        var client = new MemoryEmbeddingClient(http, Options.Create(new MemoryEmbeddingOptions { ApiKey = "test-key" }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FinanceQueries:SemanticSearchEnabled"] = "true", ["FinanceQueries:BackfillBatchSize"] = "50"
        }).Build();
        var service = new TransactionSemanticSearch(db, client, config, NullLogger<TransactionSemanticSearch>.Instance);
        var user = new AppUserContext(owner.Id, household.Id, owner.Email, owner.DisplayName, "INR", "UTC",
            UserPlan.Premium, false, TransactionVisibility.Private) { HasCurrentPrivacyConsent = true };
        var all = new[] { photo, venue, privateOther, deleted, income }.Select(Model).ToArray();

        var before = await service.SearchAsync(user, all, "wedding photographer", ct);
        Assert.NotNull(before);
        Assert.Equal(SemanticRetrievalMode.LexicalOnly, before.Mode);
        Assert.Equal(photo.Id, Assert.Single(before.MatchIds));
        Assert.Empty(handler.Requests); // no current embeddings => no provider call

        Assert.Equal(3, await service.IndexBatchAsync(ct));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains(handler.Requests, batch => batch.Length == 2 && batch.All(text => !text.Contains("other")));
        Assert.Contains(handler.Requests, batch => batch.Length == 1 && batch[0].Contains("other"));
        Assert.Equal(0, await service.IndexBatchAsync(ct));
        Assert.Equal(2, handler.Requests.Count); // current rows never re-embedded

        var after = await service.SearchAsync(user, all, "wedding photographer", ct);
        Assert.NotNull(after);
        Assert.Equal(SemanticRetrievalMode.Hybrid, after.Mode);
        Assert.Equal(2, after.EligibleCount);
        Assert.Equal(2, after.IndexedCount);
        Assert.Equal(photo.Id, Assert.Single(after.MatchIds));

        var trialHandler = new EmbeddingHandler();
        using var trialHttp = new HttpClient(trialHandler) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var trialClient = new MemoryEmbeddingClient(trialHttp, Options.Create(new MemoryEmbeddingOptions
        {
            Provider = MemoryEmbeddingProvider.OpenRouterTrial, SyntheticDataOnly = true, ApiKey = "trial-key"
        }));
        var trialService = new TransactionSemanticSearch(db, trialClient, config, NullLogger<TransactionSemanticSearch>.Instance);
        var beforeReindex = await trialService.SearchAsync(user, all, "wedding photographer", ct);
        Assert.Equal(SemanticRetrievalMode.LexicalOnly, beforeReindex!.Mode);
        Assert.Empty(trialHandler.Requests);
        Assert.Equal(3, await trialService.IndexBatchAsync(ct));
        var afterReindex = await trialService.SearchAsync(user, all, "wedding photographer", ct);
        Assert.Equal(SemanticRetrievalMode.Hybrid, afterReindex!.Mode);
        Assert.Equal(photo.Id, Assert.Single(afterReindex.MatchIds));
        var afterRollback = await service.SearchAsync(user, all, "wedding photographer", ct);
        Assert.Equal(SemanticRetrievalMode.LexicalOnly, afterRollback!.Mode);
        Assert.Equal(3, await service.IndexBatchAsync(ct));

        handler.FailNext = true;
        var fallback = await service.SearchAsync(user, all, "wedding photographer", ct);
        Assert.NotNull(fallback);
        Assert.Equal(SemanticRetrievalMode.LexicalOnly, fallback.Mode);
        Assert.Equal(photo.Id, Assert.Single(fallback.MatchIds));

        photo.Description = "new description";
        photo.UpdatedAt = photo.UpdatedAt.AddMinutes(1);
        await db.SaveChangesAsync(ct);
        var stale = await service.SearchAsync(user, all, "wedding photographer", ct);
        Assert.NotNull(stale);
        Assert.DoesNotContain(photo.Id, stale.MatchIds); // old client snapshot and index both stale
        var edited = await service.SearchAsync(user, [Model(photo), Model(venue)], "new description", ct);
        Assert.NotNull(edited);
        Assert.Equal(1, edited.IndexedCount);
        Assert.Contains(photo.Id, edited.MatchIds); // local exact match does not wait for backfill

        db.PrivacyConsents.Remove(consent);
        await db.SaveChangesAsync(ct);
        var revoked = await service.SearchAsync(user, [Model(photo), Model(venue)], "wedding", ct);
        Assert.NotNull(revoked);
        Assert.Empty(revoked.MatchIds);
        await service.IndexBatchAsync(ct);
        Assert.False(await db.Database.SqlQuery<Guid>($"""
            SELECT "TransactionId" AS "Value" FROM app.transaction_semantic_index
            WHERE "TransactionId" = {photo.Id} OR "TransactionId" = {venue.Id}
            """).AnyAsync(ct));

        Transaction CreateTransaction(Guid userId, string description) => new()
        {
            HouseholdId = household.Id, UserProfileId = userId, Description = description, SourceText = description,
            Amount = 100m, Type = TransactionType.Expense, Visibility = TransactionVisibility.Private,
            CreatedAt = factory.Clock.GetUtcNow(), UpdatedAt = factory.Clock.GetUtcNow(),
            TransactionDate = DateOnly.FromDateTime(factory.Clock.GetUtcNow().UtcDateTime)
        };
    }

    private static UserProfile CreateUser() => new()
    {
        AuthProvider = "test", AuthSubject = Guid.NewGuid().ToString(),
        Email = Guid.NewGuid().ToString("N") + "@example.test", DisplayName = "Semantic tester",
        CurrencyCode = "INR", TimeZone = "UTC"
    };

    private static TransactionModel Model(Transaction row) => new(row.Id, row.HouseholdId, row.UserProfileId,
        row.Amount, "INR", row.Type, null, row.MerchantName, row.Description, row.SourceText, row.TransactionDate,
        row.InputMode, row.Confidence, row.Visibility, row.CreatedAt, row.UpdatedAt, null)
        { Kind = row.Kind, ReversedKind = row.ReversedKind, DeletedAt = row.DeletedAt };

    private sealed class EmbeddingHandler : HttpMessageHandler
    {
        public List<string[]> Requests { get; } = [];
        public bool FailNext { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var input = json.RootElement.GetProperty("input");
            var texts = input.ValueKind == JsonValueKind.Array
                ? input.EnumerateArray().Select(x => x.GetString()!).ToArray() : [input.GetString()!];
            Requests.Add(texts);
            if (FailNext)
            {
                FailNext = false;
                return new(HttpStatusCode.ServiceUnavailable);
            }
            // Out-of-order response demonstrates why the embedding index must be honored.
            var data = texts.Select((text, index) =>
            {
                var vector = new float[MemoryEmbeddingClient.Dimensions];
                vector[text.Contains("photographer") ? 0 : 1] = 1;
                return new { index, embedding = vector };
            }).Reverse().ToArray();
            var response = JsonSerializer.Serialize(new { data, usage = new { total_tokens = 12, prompt_tokens = 12 } });
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
