using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.InputParsing;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;
using Xunit;

namespace MoneyMentor.Application.Tests.Finance;

public sealed class FinanceQuestionServiceTests
{
    private static readonly Guid HouseholdId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherHouseholdId = Guid.Parse("11111111-1111-1111-1111-222222222222");
    private static readonly Guid UserProfileId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherUserProfileId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public async Task AnswerAsync_ReturnsTopCategoryAnswer()
    {
        var service = CreateService([
            CreateTransaction(TransactionType.Expense, 500m, "Groceries", UserProfileId, HouseholdId),
            CreateTransaction(TransactionType.Expense, 300m, "Food Delivery", UserProfileId, HouseholdId)
        ]);

        var answer = await service.AnswerAsync(
            CreateContext(),
            CreateRequest("where did I spend most this month?"),
            CancellationToken.None);

        Assert.Equal(FinanceQuestionKind.TopSpendingCategory, answer.Kind);
        Assert.Equal("Groceries", answer.CategoryName);
        Assert.Equal(500m, answer.Amount);
        Assert.Contains("USD 500", answer.Answer);
    }

    [Fact]
    public async Task AnswerAsync_ReturnsCategoryTotalAnswer()
    {
        var service = CreateService([
            CreateTransaction(TransactionType.Expense, 250m, "Food Delivery", UserProfileId, HouseholdId),
            CreateTransaction(TransactionType.Expense, 125m, "Food Delivery", UserProfileId, HouseholdId)
        ]);

        var answer = await service.AnswerAsync(
            CreateContext(),
            CreateRequest("how much did I spend on food delivery this month?"),
            CancellationToken.None);

        Assert.Equal(FinanceQuestionKind.CategorySpendTotal, answer.Kind);
        Assert.Equal("Food Delivery", answer.CategoryName);
        Assert.Equal(375m, answer.Amount);
        Assert.Contains("USD 375", answer.Answer);
    }

    [Fact]
    public async Task AnswerAsync_ReturnsNoDataAnswer_WhenMonthHasNoExpenses()
    {
        var service = CreateService([]);

        var answer = await service.AnswerAsync(
            CreateContext(),
            CreateRequest("where did I spend most this month?"),
            CancellationToken.None);

        Assert.Equal(FinanceQuestionKind.TopSpendingCategory, answer.Kind);
        Assert.Null(answer.Amount);
        Assert.Contains("do not see any tracked expenses", answer.Answer);
    }

    [Fact]
    public async Task AnswerAsync_ReturnsUnknownAnswer_ForUnsupportedFinanceQuestion()
    {
        var service = CreateService([]);

        var answer = await service.AnswerAsync(
            CreateContext(),
            CreateRequest("can I buy a car?"),
            CancellationToken.None);

        Assert.Equal(FinanceQuestionKind.Unknown, answer.Kind);
        Assert.Contains("where you spent most", answer.Answer);
    }

    [Fact]
    public async Task AnswerAsync_UsesOnlyVisibleTransactionsForRequestedHousehold()
    {
        var service = CreateService([
            CreateTransaction(TransactionType.Expense, 500m, "Groceries", UserProfileId, HouseholdId),
            CreateTransaction(
                TransactionType.Expense,
                900m,
                "Private Other",
                OtherUserProfileId,
                HouseholdId,
                TransactionVisibility.Private),
            CreateTransaction(TransactionType.Expense, 700m, "Other Household", UserProfileId, OtherHouseholdId)
        ]);

        var answer = await service.AnswerAsync(
            CreateContext(),
            CreateRequest("where did I spend most this month?", HouseholdId),
            CancellationToken.None);

        Assert.Equal("Groceries", answer.CategoryName);
        Assert.Equal(500m, answer.Amount);
    }

    private static FinanceQuestionService CreateService(
        IReadOnlyCollection<TransactionModel> transactions)
        => new(new FakeFinanceTransactionReader(transactions), new FinanceQuestionParser());

    [Theory]
    [InlineData("What about last month?")]
    [InlineData("And May?")]
    [InlineData("Aur pichle mahine?")]
    [InlineData("और पिछले महीने?")]
    public async Task FollowUp_RetainsCategoryAndAccountAndUsesNewPeriod(string followUpText)
    {
        var current = CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId)
            with { AccountName = "Kotak UPI" };
        var previous = current with { Id = Guid.NewGuid(), Amount = 200m, TransactionDate = new(2026, 5, 10) };
        var other = previous with { Id = Guid.NewGuid(), Amount = 900m, AccountName = "Kotak" };
        var store = new InMemoryFinanceQueryContextStore(TimeProvider.System);
        var service = new FinanceQuestionService(new FakeFinanceTransactionReader([current, previous, other]),
            new FinanceQuestionParser(), contexts: store);
        var first = await service.AnswerAsync(CreateContext(), CreateRequest("How much did I spend on dining this month using Kotak UPI?"), CancellationToken.None);
        Assert.Equal(500m, first.Amount);
        Assert.NotNull(first.ContextId);
        var followUp = await service.AnswerAsync(CreateContext(), CreateRequest(followUpText)
            with { ContextId = first.ContextId }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.CategorySpendTotal, followUp.Kind);
        Assert.Equal(200m, followUp.Amount);
        Assert.Equal(new DateOnly(2026, 5, 1), followUp.PeriodStart);
        Assert.NotEqual(first.ContextId, followUp.ContextId);
    }

    [Theory]
    [InlineData("When did I track the travel? That is 8,500.")]
    [InlineData("when did i track travel 8500")]
    [InlineData("when did I track that")]
    [InlineData("When was it logged?")]
    [InlineData("Can you tell me when I tracked it?")]
    [InlineData("When did I log eight thousand five hundred rupees?")]
    [InlineData("On what date did I record ₹8,500 for Travel?")]
    public async Task TrackingDates_UsesThePreviousAnswerAndLocalLoggingDate(string text)
    {
        var flight = CreateTransaction(TransactionType.Expense, 8500m, "Flights", UserProfileId, HouseholdId)
            with { ParentCategoryName = "Travel", CreatedAt = new(2026, 6, 19, 19, 30, 0, TimeSpan.Zero) };
        var rows = new List<TransactionModel> { flight,
            flight with { Id = Guid.NewGuid(), UserProfileId = OtherUserProfileId },
            flight with { Id = Guid.NewGuid(), HouseholdId = OtherHouseholdId },
            flight with { Id = Guid.NewGuid(), DeletedAt = flight.CreatedAt },
            flight with { Id = Guid.NewGuid(), Type = TransactionType.Income },
            flight with { Id = Guid.NewGuid(), CategoryName = "Food", ParentCategoryName = null, TransactionDate = new(2026, 5, 8) }
        };
        var service = new FinanceQuestionService(new FakeFinanceTransactionReader(rows), new FinanceQuestionParser(),
            contexts: new InMemoryFinanceQueryContextStore(TimeProvider.System));
        var first = await service.AnswerAsync(CreateContext(), CreateRequest("Where did I spend most of my money this month?"), CancellationToken.None);
        Assert.Equal("Travel", first.CategoryName);
        Assert.Equal(8500m, first.Amount);
        var may = await service.AnswerAsync(CreateContext(), CreateRequest("And last month?") with { ContextId = first.ContextId }, CancellationToken.None);
        Assert.Equal("Food", may.CategoryName);

        // The answer refers to Travel even if another category has since overtaken it.
        rows.Add(CreateTransaction(TransactionType.Expense, 12000m, "Rent", UserProfileId, HouseholdId));
        rows.Add(flight with { Id = Guid.NewGuid(), CategoryName = "Travel", ParentCategoryName = "Work" });
        var reply = await service.AnswerAsync(CreateContext(), CreateRequest(text) with
        {
            ContextId = first.ContextId, ReferenceDate = new(2026, 7, 1)
        }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.TrackingDates, reply.Kind);
        Assert.Equal("Travel", reply.CategoryName);
        Assert.Equal(8500m, reply.Amount);
        Assert.Contains("logged on 20 Jun 2026", reply.Answer);
        Assert.Contains("transaction date 10 Jun 2026", reply.Answer);
        Assert.NotNull(reply.ContextId);
        Assert.NotEqual(first.ContextId, reply.ContextId);

        rows.Remove(flight);
        var deleted = await service.AnswerAsync(CreateContext(), CreateRequest("When did I track that?")
            with { ContextId = reply.ContextId }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.Unknown, deleted.Kind);
        Assert.Null(deleted.Amount);
    }

    [Fact]
    public async Task TrackingDates_ExplainsNetTotalAndPreservesAccountAndMerchant()
    {
        var row = CreateTransaction(TransactionType.Expense, 6000m, "Travel", UserProfileId, HouseholdId)
            with { MerchantName = "Jet", AccountName = "Kotak", CreatedAt = new(2026, 6, 10, 6, 0, 0, TimeSpan.Zero) };
        var service = new FinanceQuestionService(new FakeFinanceTransactionReader([
            row, row with { Id = Guid.NewGuid(), Amount = 3000m },
            row with { Id = Guid.NewGuid(), Amount = 500m, Kind = TransactionKind.Refund },
            row with { Id = Guid.NewGuid(), AccountName = "Other" },
            row with { Id = Guid.NewGuid(), MerchantName = "Other" }
        ]), new FinanceQuestionParser(), contexts: new InMemoryFinanceQueryContextStore(TimeProvider.System));
        var first = await service.AnswerAsync(CreateContext(),
            CreateRequest("How much did I spend on Travel at Jet using Kotak this month?"), CancellationToken.None);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("When did I track that 8500?")
            with { ContextId = first.ContextId }, CancellationToken.None);
        Assert.Equal(8500m, answer.Amount);
        Assert.Contains("3 entries", answer.Answer);
        Assert.Contains("USD -500", answer.Answer);

        foreach (var text in new[] { "When did I track Food?", "When did I track Travel 7000?" })
        {
            var mismatch = await service.AnswerAsync(CreateContext(), CreateRequest(text)
                with { ContextId = first.ContextId }, CancellationToken.None);
            Assert.Equal(FinanceQuestionKind.Unknown, mismatch.Kind);
            Assert.Null(mismatch.Amount);
        }
    }

    [Theory]
    [InlineData("And last month?")]
    [InlineData("When did I track that?")]
    public async Task FollowUp_WithForeignOrExpiredContext_RequestsClarification(string text)
    {
        var clock = new TestClock();
        var store = new InMemoryFinanceQueryContextStore(clock);
        var service = new FinanceQuestionService(new FakeFinanceTransactionReader([]), new FinanceQuestionParser(), contexts: store);
        var first = await service.AnswerAsync(CreateContext(), CreateRequest("How much did I spend on Travel this month?"), CancellationToken.None);
        var request = CreateRequest(text) with { ContextId = first.ContextId };
        var foreignUser = await service.AnswerAsync(CreateContext() with { UserProfileId = OtherUserProfileId }, request, CancellationToken.None);
        var foreignHousehold = await service.AnswerAsync(CreateContext(), request with { HouseholdId = OtherHouseholdId }, CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(16);
        var expired = await service.AnswerAsync(CreateContext(), request, CancellationToken.None);
        Assert.All(new[] { foreignUser, foreignHousehold, expired }, answer =>
        {
            Assert.Equal(FinanceQuestionKind.Unknown, answer.Kind);
            Assert.Null(answer.Amount);
            Assert.Null(answer.ContextId);
        });
    }

    [Fact]
    public async Task Comparison_UsesSameFiltersAndNetAmountsAcrossPeriods()
    {
        var current = CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId);
        var previous = current with { Id = Guid.NewGuid(), Amount = 250m, TransactionDate = new DateOnly(2026, 5, 10) };
        var refund = current with { Id = Guid.NewGuid(), Amount = 100m, Kind = TransactionKind.Refund };
        var other = previous with { Id = Guid.NewGuid(), Amount = 1000m, CategoryName = "Travel" };
        var service = CreateService([current, previous, refund, other]);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("Compare spending on dining this month vs last month"), CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.SpendingComparison, answer.Kind);
        Assert.Equal(400m, answer.Amount);
        Assert.NotNull(answer.Comparison);
        Assert.Equal(250m, answer.Comparison.Amount);
        Assert.Equal(150m, answer.Comparison.Difference);
        Assert.Equal(60m, answer.Comparison.PercentageChange);
    }

    [Fact]
    public async Task Comparison_ZeroBaselineHasNoPercentageAndOverlapIsRejected()
    {
        var service = CreateService([CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId)]);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("Compare spending this month vs last month"), CancellationToken.None);
        Assert.NotNull(answer.Comparison);
        Assert.Equal(0m, answer.Comparison.Amount);
        Assert.Null(answer.Comparison.PercentageChange);
        var invalid = await service.AnswerAsync(CreateContext(), CreateRequest("Compare June")
            with { Query = new("spending_comparison", "2026-06-01", "2026-06-30",
                ComparisonPeriodStart: "2026-06-10", ComparisonPeriodEnd: "2026-06-20") }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.Unknown, invalid.Kind);
    }

    [Fact]
    public async Task LargestExpense_ExcludesTransfersAndRefundsAndReturnsReference()
    {
        var expense = CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId);
        var service = CreateService([expense,
            expense with { Id = Guid.NewGuid(), Kind = TransactionKind.Refund, Amount = 900m },
            expense with { Id = Guid.NewGuid(), Kind = TransactionKind.CreditCardPayment, Amount = 1500m }]);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("What was my largest expense this month?"), CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.LargestExpense, answer.Kind);
        Assert.Equal(500m, answer.Amount);
        Assert.Equal(expense.Id, Assert.Single(answer.Matches).Id);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 6, 20, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task SemanticSearch_ReturnsPossibleMatchesWithoutClaimingATotal()
    {
        var personal = CreateTransaction(TransactionType.Expense, 500m, "Wedding", UserProfileId, HouseholdId)
            with { Description = "Wedding flowers" };
        var other = CreateTransaction(TransactionType.Expense, 900m, "Wedding", OtherUserProfileId, HouseholdId);
        var search = new FakeSemanticSearch(personal.Id, other.Id);
        var service = new FinanceQuestionService(new FakeFinanceTransactionReader([personal, other]),
            new FinanceQuestionParser(), semanticSearch: search);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("Find wedding expenses")
            with { Query = new("semantic_search", "2026-06-01", "2026-06-30", Topic: "wedding") }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.SemanticSearch, answer.Kind);
        Assert.Null(answer.Amount);
        Assert.Contains("Wedding flowers", answer.Answer);
        Assert.DoesNotContain("900", answer.Answer);
        Assert.Equal(new[] { personal.Id }, search.Candidates);
    }

    private sealed class FakeSemanticSearch(params Guid[] ids) : ITransactionSemanticSearch
    {
        public Guid[] Candidates { get; private set; } = [];
        public Task<TransactionSemanticSearchResult?> SearchAsync(AppUserContext user,
            IReadOnlyCollection<TransactionModel> authorizedTransactions, string topic, CancellationToken ct)
        {
            Candidates = authorizedTransactions.Select(row => row.Id).ToArray();
            return Task.FromResult<TransactionSemanticSearchResult?>(new(ids, SemanticRetrievalMode.Hybrid,
                authorizedTransactions.Count, authorizedTransactions.Count));
        }
    }

    [Fact]
    public async Task StructuredQuery_UsesExactDateRangeAndNetSpending()
    {
        var purchase = CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId);
        var service = CreateService([
            purchase with { MerchantName = "Swiggy", AccountName = "Kotak UPI" },
            purchase with { Amount = 100m, Kind = TransactionKind.Refund, MerchantName = "Swiggy", AccountName = "Kotak UPI" },
            purchase with { Amount = 200m, Kind = TransactionKind.CreditCardPayment, MerchantName = "Swiggy", AccountName = "Kotak UPI" },
            purchase with { Amount = 5000m, MerchantName = "Swiggy", AccountName = "Kotak UPI", TransactionDate = new(2026, 6, 9) },
            purchase with { Amount = 800m, MerchantName = "Swiggy", AccountName = "Kotak" },
            purchase with { Amount = 700m, MerchantName = "Zomato", AccountName = "Kotak UPI" }
        ]);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("Swiggy pe kitna kharcha?")
            with { Query = new("spending_total", "2026-06-10", "2026-06-12", Merchant: "Swiggy", Account: "Kotak UPI") },
            CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.SpendingTotal, answer.Kind);
        Assert.Equal(400m, answer.Amount);
        Assert.Equal(new DateOnly(2026, 6, 10), answer.PeriodStart);
        Assert.Equal(new DateOnly(2026, 6, 12), answer.PeriodEnd);
    }

    [Fact]
    public async Task AnswerAsync_BreakdownAndIncomeAreSeparated()
    {
        var service = CreateService([
            CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId),
            CreateTransaction(TransactionType.Expense, 100m, "Groceries", UserProfileId, HouseholdId),
            CreateTransaction(TransactionType.Income, 700m, "Salary", UserProfileId, HouseholdId),
            CreateTransaction(TransactionType.Income, 50m, "Cashback", UserProfileId, HouseholdId) with { Kind = TransactionKind.Cashback }
        ]);
        var spending = await service.AnswerAsync(CreateContext(), CreateRequest("Where did my money go this month?"), CancellationToken.None);
        var income = await service.AnswerAsync(CreateContext(), CreateRequest("How much did I earn this month?"), CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.SpendingBreakdown, spending.Kind);
        Assert.Equal(600m, spending.Amount);
        Assert.Equal(2, spending.Categories.Count);
        Assert.Equal(FinanceQuestionKind.IncomeTotal, income.Kind);
        Assert.Equal(700m, income.Amount);
        Assert.Empty(income.Categories);
    }

    [Fact]
    public async Task InvalidStructuredPlan_DoesNotFallBackToBroadTotal()
    {
        var service = CreateService([CreateTransaction(TransactionType.Expense, 500m, "Dining", UserProfileId, HouseholdId)]);
        var answer = await service.AnswerAsync(CreateContext(), CreateRequest("How much did I spend?")
            with { Query = new("spending_total", "2026-06-12", "2026-06-01") }, CancellationToken.None);
        Assert.Equal(FinanceQuestionKind.Unknown, answer.Kind);
        Assert.Null(answer.Amount);
        Assert.Empty(answer.Categories);
    }

    [Theory]
    [InlineData("How much did I spend last 7 days?", "2026-06-14", "2026-06-20")]
    [InlineData("How much did I spend last week?", "2026-06-08", "2026-06-14")]
    [InlineData("How much did I spend from 2026-06-02 to 2026-06-11?", "2026-06-02", "2026-06-11")]
    [InlineData("How much did I spend yesterday?", "2026-06-19", "2026-06-19")]
    [InlineData("How much did I spend in May?", "2026-05-01", "2026-05-31")]
    [InlineData("How much did I spend last year?", "2025-01-01", "2025-12-31")]
    public void PeriodsResolveAgainstReferenceDate(string text, string start, string end)
    {
        var parsed = new FinanceQuestionParser().Parse(text, new DateOnly(2026, 6, 20));
        Assert.Equal(DateOnly.Parse(start), parsed.PeriodStart);
        Assert.Equal(DateOnly.Parse(end), parsed.PeriodEnd);
        Assert.Equal(FinanceQuestionKind.SpendingTotal, parsed.Kind);
    }

    private static FinanceQuestionRequest CreateRequest(
        string text,
        Guid? householdId = null) =>
        new(
            text,
            householdId,
            new DateOnly(2026, 6, 20),
            "en-IN");

    private static AppUserContext CreateContext() =>
        new(
            UserProfileId,
            HouseholdId,
            "test@example.com",
            "Test User",
            "USD",
            "Asia/Calcutta",
            UserPlan.Premium,
            false,
            TransactionVisibility.Private);

    private static TransactionModel CreateTransaction(
        TransactionType type,
        decimal amount,
        string categoryName,
        Guid userProfileId,
        Guid householdId,
        TransactionVisibility? visibility = null) =>
        new(
            Guid.NewGuid(),
            householdId,
            userProfileId,
            amount,
            "USD",
            type,
            categoryName,
            null,
            categoryName,
            categoryName,
            new DateOnly(2026, 6, 10),
            InputMode.Text,
            0.9m,
            visibility ?? (userProfileId == UserProfileId
                ? TransactionVisibility.Private
                : TransactionVisibility.Household),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Test User");

    private sealed class FakeFinanceTransactionReader(
        IReadOnlyCollection<TransactionModel> transactions) : IFinanceTransactionReader
    {
        public async Task<IReadOnlyCollection<TransactionModel>> ListMonthlyTransactionsAsync(
            AppUserContext userContext,
            Guid? householdId,
            DateOnly month,
            CancellationToken cancellationToken)
        {
            var periodStart = new DateOnly(month.Year, month.Month, 1);
            return (await ListPeriodTransactionsAsync(userContext, householdId, periodStart, periodStart.AddMonths(1).AddDays(-1), cancellationToken)).Transactions;
        }

        public Task<FinanceTransactionPeriod> ListPeriodTransactionsAsync(AppUserContext userContext, Guid? householdId,
            DateOnly periodStart, DateOnly periodEnd, CancellationToken cancellationToken)
        {
            var visibleTransactions = transactions
                .Where(transaction => transaction.TransactionDate >= periodStart
                    && transaction.TransactionDate <= periodEnd && transaction.DeletedAt is null
                    && transaction.HouseholdId == (householdId ?? userContext.PersonalHouseholdId)
                    && (transaction.UserProfileId == userContext.UserProfileId
                        || transaction.Visibility == TransactionVisibility.Household))
                .ToArray();

            return Task.FromResult(new FinanceTransactionPeriod(userContext.CurrencyCode, visibleTransactions));
        }
    }
}
