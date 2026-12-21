using System.Text.Json;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.FinancialAccounts;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Jev;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Domain.Finance;
using Xunit;

namespace MoneyMentor.Application.Tests.Assistant;

public sealed class VoiceAssistantServiceTests
{
    private readonly AppUserContext user = new(Guid.NewGuid(), Guid.NewGuid(), "user@example.test", "Test", "INR", "UTC", UserPlan.Premium, false, TransactionVisibility.Private)
        { CurrentDate = new(2026, 11, 30), HasCurrentPrivacyConsent = true };

    [Theory]
    [InlineData("I got my full and final settlement from my previous company.", "income", 10000)]
    [InlineData("I received ₹1,000 from my employer.", "income", 10000)]
    [InlineData("I got my bonus on 21 December.", "income", 21)]
    [InlineData("I got my salary on 2026-11-30.", "income", 2026)]
    [InlineData("My salary was credited to account ending in 1234.", "income", 1234)]
    [InlineData("I bought 2 coffees.", "expense", 2)]
    [InlineData("I spent six ₹50 on groceries", "expense", 50)]
    [InlineData("I received 10k as salary", "income", 10)]
    [InlineData("I received my salary in 2026", "income", 2026)]
    [InlineData("I received a refund", "refund", 500)]
    public async Task Unverified_voice_amount_never_reaches_a_write(string text, string type, int amount)
    {
        var events = new Events(user);
        var jev = new Jev();
        var result = await Service(new([new("LOG_TRANSACTION", new(Type: type, Amount: amount,
            Description: "Full and final settlement"))]), new Accounts(user), events, jev)
            .ProcessAsync(Command() with { Text = text }, TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Contains("amount", result.AssistantMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.Transaction);
        Assert.Empty(result.Transactions);
        Assert.Empty(events.Saved);
        Assert.Empty(jev.Calls);
    }

    [Fact]
    public async Task A_provider_clarification_preserves_only_the_unpriced_income()
    {
        var events = new Events(user);
        var result = await Service(new([new("CLARIFY", new())]), new Accounts(user), events, new Jev())
            .ProcessAsync(Command() with { Text = "I got my full and final settlement from my previous company." },
                TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Equal("Full and final settlement", result.ParsedIncomeDebug?.Reason);
        Assert.Null(result.ParsedIncomeDebug?.Amount);
        Assert.Null(result.ParsedIncomeDebug?.SenderName);
        Assert.Empty(events.Saved);
    }

    [Theory]
    [InlineData("I got my full and final settlement of ₹10,000 from my previous company.", 10000)]
    [InlineData("I received ten thousand rupees as salary.", 10000)]
    [InlineData("I received 1.25 lakh in my account ending in 1234.", 125000)]
    [InlineData("Salary 1,24,500", 124500)]
    [InlineData("Got 10k as bonus.", 10000)]
    public async Task Explicit_voice_amount_is_preserved(string text, int amount)
    {
        var events = new Events(user);
        var result = await Service(new([new("LOG_TRANSACTION", new(Type: "income", Amount: amount,
            Description: "Income"))]), new Accounts(user), events, new Jev())
            .ProcessAsync(Command() with { Text = text }, TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        Assert.Equal(amount, Assert.Single(events.Saved).Amount);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(10000)]
    public async Task One_amount_cannot_fund_two_actions_or_allow_a_partial_write(int second)
    {
        var events = new Events(user);
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 120, Description: "eggs")),
            new("LOG_TRANSACTION", new(Type: "expense", Amount: second, Description: "milk"))
        ]), new Accounts(user), events, new Jev()).ProcessAsync(
            Command() with { Text = "Bought eggs for 120 and also bought milk." }, TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Empty(events.Saved);
    }

    [Fact]
    public async Task Multiple_transactions_use_structured_amounts_and_Jev_account_and_channel()
    {
        var events = new Events(user);
        var accounts = new Accounts(user);
        var jev = new Jev();
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 120, Description: "eggs")),
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 35, Description: "milk", Account: "Kotak UPI"))
        ]), accounts, events, jev).ProcessAsync(Command(), TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        Assert.Equal(2, result.Transactions.Count);
        Assert.Equal(new decimal[] { 120, 35 }, events.Saved.Select(e => e.Amount));
        Assert.Equal(accounts.Card, events.Saved[1].AccountId);
        Assert.Equal(PaymentChannel.UPI, events.Saved[1].PaymentChannel);
        Assert.Equal(InputMode.Voice, events.Saved[1].InputMode);
        Assert.Equal(Command().Text, events.Saved[1].SourceText);
        var resolution = Assert.Single(jev.Calls);
        Assert.Equal("Kotak UPI", resolution.State.GetProperty("account").GetString());
        Assert.Equal(JsonValueKind.Null, resolution.State.GetProperty("payment_method").ValueKind);
    }

    [Fact]
    public async Task Payment_method_only_preserves_the_spoken_phrase_without_searching_accounts()
    {
        var events = new Events(user);
        var accounts = new Accounts(user);
        var jev = new Jev("""{"payment_channel":{"type":"choice","choice":"Cash","confidence":0.9}}""");
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 90, Description: "sabzi", PaymentMethod: "cash"))
        ]), accounts, events, jev).ProcessAsync(Command() with { Text = "Cash se 90 rupaye ki sabzi li." }, TestContext.Current.CancellationToken);

        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        var saved = Assert.Single(events.Saved);
        Assert.Null(saved.AccountId);
        Assert.Equal(PaymentChannel.Cash, saved.PaymentChannel);
        Assert.Equal(0, accounts.ListCalls);
        var resolution = Assert.Single(jev.Calls);
        Assert.Equal("Cash", resolution.State.GetProperty("payment_method").GetString());
        Assert.Equal(JsonValueKind.Null, resolution.State.GetProperty("account").ValueKind);
        Assert.Equal("payment_channel", Assert.Single(resolution.Questions.Keys));
    }

    [Fact]
    public async Task Repayment_resolves_each_account_and_takes_the_method_from_the_funding_side()
    {
        var events = new Events(user);
        var accounts = new Accounts(user);
        var jev = new Jev(
            """{"account":{"type":"choice","choice":"account_2","confidence":0.9},"payment_channel":{"type":"choice","choice":"BankTransfer","confidence":0.9}}""",
            """{"account":{"type":"choice","choice":"account_1","confidence":0.9}}""");
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "creditCardPayment", Amount: 5000, Description: "repayment",
                Account: "SBI", CounterpartyAccount: "Kotak UPI", PaymentMethod: "NEFT"))
        ]), accounts, events, jev).ProcessAsync(Command() with
        {
            Text = "Paid 5000 towards my Kotak UPI from SBI by NEFT."
        }, TestContext.Current.CancellationToken);

        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        var saved = Assert.Single(events.Saved);
        Assert.Equal(accounts.Sbi, saved.AccountId);
        Assert.Equal(accounts.Card, saved.CounterpartyAccountId);
        Assert.Equal(PaymentChannel.BankTransfer, saved.PaymentChannel);
        Assert.Equal(2, jev.Calls.Count);
        Assert.Equal("SBI", jev.Calls[0].State.GetProperty("account").GetString());
        Assert.Equal("NEFT", jev.Calls[0].State.GetProperty("payment_method").GetString());
        Assert.Equal("Kotak UPI", jev.Calls[1].State.GetProperty("account").GetString());
        Assert.Equal("account", Assert.Single(jev.Calls[1].Questions.Keys));
    }

    [Fact]
    public async Task A_payment_method_inside_another_word_is_rejected()
    {
        var events = new Events(user);
        var jev = new Jev();
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "cashback", Amount: 90, Description: "cashback", PaymentMethod: "cash"))
        ]), new Accounts(user), events, jev).ProcessAsync(Command() with { Text = "I received 90 cashback." }, TestContext.Current.CancellationToken);

        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Empty(jev.Calls);
        Assert.Empty(events.Saved);
    }

    [Fact]
    public async Task A_rewritten_account_phrase_prevents_saving_the_whole_batch()
    {
        var events = new Events(user);
        var jev = new Jev();
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 120, Description: "eggs")),
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 35, Description: "milk", Account: "Kotak Mahindra Bank"))
        ]), new Accounts(user), events, jev).ProcessAsync(Command(), TestContext.Current.CancellationToken);

        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Empty(jev.Calls);
        Assert.Empty(events.Saved);
    }

    [Fact]
    public async Task Invalid_second_item_prevents_any_writes()
    {
        var events = new Events(user);
        var result = await Service(new([
            new("LOG_TRANSACTION", new(Type: "expense", Amount: 120, Description: "eggs")),
            new("LOG_TRANSACTION", new(Type: "expense", Description: "milk"))
        ]), new Accounts(user), events, new Jev()).ProcessAsync(Command(), TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.NeedsClarification, result.Status);
        Assert.Empty(events.Saved);
    }

    [Fact]
    public async Task Unknown_action_never_falls_through_to_expense_capture()
    {
        var events = new Events(user);
        var result = await Service(new([new("DELETE_ALL", new())]), new Accounts(user), events, new Jev())
            .ProcessAsync(Command(), TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.Unsupported, result.Status);
        Assert.Empty(events.Saved);
    }

    private VoiceAssistantService Service(VoiceActions actions, Accounts accounts, Events events, Jev jev) =>
        new(new Parser(actions), new Profiles(user), new Access(user), accounts, jev, events, null!, null!);

    [Fact]
    public async Task QueryTransactions_PassesPlanWithoutSavingAnyTransaction()
    {
        var events = new Events(user);
        var questions = new Questions();
        var plan = new FinanceQueryPlan("spending_total", "2026-11-01", "2026-11-30", Merchant: "Swiggy");
        var service = new VoiceAssistantService(new Parser(new([new("QUERY_TRANSACTIONS",
            new(Question: "How much did I spend at Swiggy?", Query: plan))])), new Profiles(user), new Access(user),
            new Accounts(user), new Jev(), events, questions, null!);
        var result = await service.ProcessAsync(Command(), TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        Assert.Equal(plan, questions.Request?.Query);
        Assert.Equal(user.PersonalHouseholdId, questions.Request?.HouseholdId);
        Assert.Empty(events.Saved);
        Assert.Equal(250m, result.FinanceAnswer?.Amount);
    }

    private sealed class Questions : IFinanceQuestionService
    {
        public FinanceQuestionRequest? Request { get; private set; }
        public Task<FinanceQuestionAnswerModel> AnswerAsync(AppUserContext context, FinanceQuestionRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new FinanceQuestionAnswerModel(FinanceQuestionKind.SpendingTotal, request.Text,
                "You spent ₹250.", "2026-11", new(2026, 11, 1), new(2026, 11, 30), "INR", 250m, null, []));
        }
    }
    [Theory]
    [InlineData("What about last month?")]
    [InlineData("when did I track the travel that is 8500")]
    [InlineData("When did I track that?")]
    public async Task FollowUp_DoesNotSendAnAmbiguousUtteranceToProviderOrCapture(string text)
    {
        var events = new Events(user);
        var questions = new Questions();
        var id = Guid.NewGuid();
        var service = new VoiceAssistantService(null!, new Profiles(user), new Access(user), new Accounts(user),
            new Jev(), events, questions, null!);
        var result = await service.ProcessAsync(Command() with { Text = text, FinanceContextId = id },
            TestContext.Current.CancellationToken);
        Assert.Equal(AssistantMessageStatus.Responded, result.Status);
        Assert.Equal(id, questions.Request?.ContextId);
        Assert.Empty(events.Saved);
    }
    private AssistantMessageCommand Command() => new("Bought eggs for 120 and milk for 35 using Kotak UPI", "test", "subject", user.PersonalHouseholdId, InputMode.Voice, null, "INR", "en-IN", null, null);
    private sealed class Parser(VoiceActions actions) : IVoiceActionParser
    {
        public Task<VoiceActions> ParseAsync(string text, DateOnly today, string currency, CancellationToken ct) => Task.FromResult(actions);
    }
    private sealed class Profiles(AppUserContext user) : IAppUserProfileService
    {
        public Task<AppUserContext> ResolveAsync(AppUserIdentity id, CancellationToken ct) => Task.FromResult(user);
        public Task<UserSettingsModel> GetSettingsAsync(AppUserIdentity id, CancellationToken ct) => throw new NotSupportedException();
        public Task<UserSettingsModel> UpdateSettingsAsync(AppUserIdentity id, UpdateUserSettingsCommand command, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Access(AppUserContext user) : IHouseholdAccessService
    {
        public Task<HouseholdAccessContext> ResolveAsync(AppUserContext context, Guid? id, bool write, CancellationToken ct) =>
            Task.FromResult(new HouseholdAccessContext(user.PersonalHouseholdId, HouseholdKind.Personal, HouseholdRole.Owner, true, "INR", "UTC"));
    }
    private sealed class Accounts(AppUserContext user) : IFinancialAccountService
    {
        public Guid Card { get; } = Guid.NewGuid();
        public Guid Sbi { get; } = Guid.NewGuid();
        public int ListCalls { get; private set; }
        public Task<IReadOnlyCollection<FinancialAccountModel>> ListAsync(AppUserContext context, Guid? householdId, CancellationToken ct)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyCollection<FinancialAccountModel>>([
                new(Guid.NewGuid(), user.PersonalHouseholdId, user.UserProfileId, "Kotak", FinancialAccountType.BankAccount, null, null, "INR", true, []),
                new(Card, user.PersonalHouseholdId, user.UserProfileId, "Kotak UPI", FinancialAccountType.CreditCard, null, null, "INR", true, []),
                new(Sbi, user.PersonalHouseholdId, user.UserProfileId, "SBI", FinancialAccountType.BankAccount, null, null, "INR", true, [])]);
        }
        public Task<FinancialAccountModel> SaveAsync(AppUserContext context, Guid? id, SaveFinancialAccountCommand command, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Jev(params string[] answers) : IJevClient
    {
        public bool IsConfigured => true;
        public List<(JsonElement State, IReadOnlyDictionary<string, JevQuestion> Questions)> Calls { get; } = [];
        public Task<JevDecision> DecideAsync(object state, IReadOnlyDictionary<string, JevQuestion> questions, CancellationToken ct, string operation = "categorization")
        {
            Assert.Equal("account_resolution", operation);
            var answer = answers.Length == 0
                ? """{"account":{"type":"choice","choice":"account_1","confidence":0.9},"payment_channel":{"type":"choice","choice":"UPI","confidence":0.9}}"""
                : answers[Calls.Count];
            Calls.Add((JsonSerializer.SerializeToElement(state), questions));
            using var document = JsonDocument.Parse(answer);
            return Task.FromResult(new JevDecision(document.RootElement));
        }
    }
    private sealed class Events(AppUserContext user) : IFinancialEventService
    {
        public List<TransactionIntent> Saved { get; } = [];
        public Task<TransactionModel> SaveAsync(AppUserContext context, TransactionIntent intent, CancellationToken ct)
        {
            Saved.Add(intent);
            return Task.FromResult(new TransactionModel(Guid.NewGuid(), user.PersonalHouseholdId, user.UserProfileId, intent.Amount, "INR",
                TransactionFinancialImpactCalculator.TypeFor(intent.EventKind), null, intent.Merchant, intent.Description, intent.SourceText,
                intent.Date!.Value, InputMode.Voice, 1, TransactionVisibility.Private, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Test") { Kind = intent.EventKind });
        }
    }
}
