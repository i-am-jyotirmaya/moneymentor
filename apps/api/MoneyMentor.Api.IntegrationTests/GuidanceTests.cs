using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.Guidance;
using MoneyMentor.Infrastructure.Households;
using MoneyMentor.Infrastructure.Persistence;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class ReminderTransportTests
{
    [Theory]
    [InlineData("""{"status":"error","details":{"error":"DeviceNotRegistered"}}""", "invalid")]
    [InlineData("""{"status":"error","details":{"error":"MessageRateExceeded"}}""", "retry")]
    [InlineData("""{"status":"ok","id":"ticket"}""", "accepted")]
    [InlineData("""{"status":"error"}""", "rejected")]
    public void Provider_status_is_not_a_user_outcome(string body, string expected) =>
        Assert.Equal(expected, ExpoPush.Parse(JsonSerializer.Deserialize<JsonElement>(body)).Status);

    [Fact]
    public void Migration_is_in_the_application_boundary()
    {
        using var db = new MoneyMentorDbContext(new DbContextOptionsBuilder<MoneyMentorDbContext>()
            .UseNpgsql("Host=localhost;Database=translation_only;Username=unused").Options);
        var sql = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
            .GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db)
            .GenerateScript("20261206200000_AddTransactionSemanticIndex", "20261220160000_AddPersonalGuidance");
        Assert.Contains("REFERENCES app.user_profiles", sql);
        Assert.Contains("AFTER INSERT OR UPDATE ON app.transactions", sql);
        Assert.DoesNotContain("AspNetUsers", sql);
    }
}

[Collection(PostgreSqlApiCollection.Name)]
public sealed class GuidanceStorageTests(MoneyMentorApiFactory factory)
{
    private readonly EphemeralDataProtectionProvider keys = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DeviceRegistration Device = new(Guid.NewGuid(), "Asia/Kolkata", "ios", "ExpoPushToken[private_test_value]");
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 6, 30, 0, TimeSpan.Zero);

    private MoneyMentorDbContext Context() => new(new DbContextOptionsBuilder<MoneyMentorDbContext>()
        .UseNpgsql(factory.ConnectionString).Options);

    private PersonalGuidanceService Service(MoneyMentorDbContext db, DateTimeOffset at) => new(db,
        new PostgresHouseholdAccessService(db), keys, new FrozenTimeProvider(at),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Guidance:Reminders"] = "true", ["Guidance:Following"] = "true" }).Build(), new GuidanceStore(db));

    private static async Task<AppUserContext> Seed(MoneyMentorDbContext db)
    {
        var profile = new UserProfile { AuthProvider = "test", AuthSubject = Guid.NewGuid().ToString(),
            DisplayName = "Tester", Email = "test@example.test", CurrencyCode = "INR", TimeZone = "Asia/Kolkata" };
        var home = new Household { Kind = HouseholdKind.Personal, CreatedByUserProfileId = profile.Id, Name = "Personal" };
        db.UserProfiles.Add(profile);
        db.Households.Add(home);
        db.HouseholdMembers.Add(new() { HouseholdId = home.Id, UserProfileId = profile.Id, Role = HouseholdRole.Owner,
            Status = HouseholdMemberStatus.Active });
        await db.SaveChangesAsync(Ct);
        return new(profile.Id, home.Id, profile.Email, profile.DisplayName, profile.CurrencyCode, profile.TimeZone,
            UserPlan.Free, false, TransactionVisibility.Private);
    }

    [Fact]
    public async Task Two_workers_consume_one_slot_even_when_provider_acceptance_is_unknown()
    {
        await using var db = Context();
        var user = await Seed(db);
        var result = await Service(db, Start).HandleAsync(user, new("reminders", Revision: 0,
            Reminder: new("Fixed", [1], 730), Device: Device), Ct);
        Assert.Equal(Start.AddMinutes(10), result.Reminder.Next?.At);
        var provider = new FakeProvider();
        async Task Tick()
        {
            await using var other = Context();
            await Service(other, Start.AddMinutes(10)).ProcessOne(provider, NullLogger.Instance, Ct);
        }
        await Task.WhenAll(Tick(), Tick());
        await Tick();
        Assert.Equal(1, provider.Count);
        var export = JsonSerializer.Serialize(await GuidanceStore.Export(db, user.UserProfileId, Ct));
        Assert.DoesNotContain(Device.Token!, export);
        var stranger = await Seed(db);
        await Assert.ThrowsAsync<GuidanceException>(() => Service(db, Start.AddMinutes(11)).HandleAsync(stranger,
            new("log", Device: Device, InvitationId: provider.Id), Ct));
        await Service(db, Start.AddMinutes(12)).HandleAsync(user,
            new("reminders", Revision: result.Reminder.Revision, Reminder: new()), Ct);
    }

    [Fact]
    public async Task Off_removes_observations_but_not_a_requested_comparison()
    {
        await using var db = Context();
        var user = await Seed(db);
        var service = Service(db, Start);
        var category = new Category { HouseholdId = user.PersonalHouseholdId, Name = "Lunch", Type = CategoryType.Expense, KeywordsJson = "[]" };
        db.Categories.Add(category);
        await db.SaveChangesAsync(Ct);
        await service.HandleAsync(user, new("insights", Revision: 0, Insights: new(true)), Ct);
        var preview = await service.HandleAsync(user, new("preview", user.PersonalHouseholdId, CategoryId: category.Id), Ct);
        var question = await service.HandleAsync(user, new("follow", user.PersonalHouseholdId,
            CategoryId: category.Id, Version: preview.Following!.Version), Ct);
        var registration = await service.HandleAsync(user, new("reminders", Revision: 0, Reminder: new("Adaptive", [1]),
            Device: Device with { Installation = Guid.NewGuid(), Token = "ExpoPushToken[private_test_other]" }), Ct);
        db.Transactions.Add(new() { HouseholdId = user.PersonalHouseholdId, UserProfileId = user.UserProfileId,
            CategoryId = category.Id, Amount = 25, SourceText = "test", Type = TransactionType.Expense,
            UpdatedByUserProfileId = user.UserProfileId, TransactionDate = new(2026, 12, 14), InputMode = InputMode.Text,
            CreatedAt = Start, UpdatedAt = Start });
        await db.SaveChangesAsync(Ct);
        var store = new GuidanceStore(db);
        Assert.Single(await store.Observations(user.UserProfileId, Ct));
        await service.HandleAsync(user, new("reminders", Revision: registration.Reminder.Revision, Reminder: new()), Ct);
        Assert.Empty(await store.Observations(user.UserProfileId, Ct));
        var view = await service.HandleAsync(user, new("dashboard", user.PersonalHouseholdId), Ct);
        Assert.Equal(question.Following!.Question.Id, view.Following!.Question.Id);
        await Assert.ThrowsAsync<GuidanceException>(() => service.HandleAsync(user, new("dashboard", Guid.NewGuid()), Ct));
        await service.HandleAsync(user, new("insights", Revision: view.Revision, Insights: new()), Ct);
    }

    private sealed class FakeProvider : IReminderPush
    {
        public int Count;
        public Guid Id;
        public Task<PushResult> Send(string token, Guid id, DateTimeOffset expires, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            Id = id;
            throw new TimeoutException();
        }
        public Task<PushResult> Receipt(string reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
