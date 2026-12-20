using System.Globalization;
using System.Diagnostics;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.FinancialAccounts;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Application.Telemetry;
using MoneyMentor.Domain.Enums;

namespace MoneyMentor.Application.Finance;

public sealed class FinanceQuestionService(
    IFinanceTransactionReader transactionReader,
    FinanceQuestionParser questionParser,
    IFinancialAccountService? accounts = null,
    ITransactionSemanticSearch? semanticSearch = null,
    IFinanceQueryContextStore? contexts = null) : IFinanceQuestionService
{
    public async Task<FinanceQuestionAnswerModel> AnswerAsync(
        AppUserContext userContext,
        FinanceQuestionRequest request,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var operation = FinanceQuestionKind.Unknown;
        var outcome = "failed";
        try
        {
            var reference = request.ReferenceDate ?? userContext.CurrentDate;
            var householdId = request.HouseholdId ?? userContext.PersonalHouseholdId;
            FinanceQuestionParseResult parsed;
            if (request.Query is null && FinanceQuestionParser.IsFollowUp(request.Text))
            {
                var previous = request.ContextId is Guid id ? contexts?.Get(id, userContext.UserProfileId, householdId) : null;
                if (previous is null)
                {
                    outcome = "clarification";
                    return CreateAnswer(FinanceQuestionKind.Unknown, request, new(FinanceQuestionKind.Unknown, reference, reference),
                        userContext.CurrencyCode, "I don't have the previous finance question anymore. Please repeat it with the period or filter you want.");
                }
                parsed = questionParser.ResolveFollowUp(request.Text, reference, previous);
            }
            else
                parsed = questionParser.Parse(request.Text, reference, request.Query);
            operation = parsed.Kind;
            var answer = await AnswerCoreAsync(userContext, request, parsed, cancellationToken);
            outcome = answer.Kind == FinanceQuestionKind.Unknown ? "clarification" : "succeeded";
            if (answer.Kind != FinanceQuestionKind.Unknown && contexts is not null)
            {
                var context = parsed with { ResultCategory = answer.CategoryName };
                answer = answer with { ContextId = contexts.Save(userContext.UserProfileId, householdId, context) };
            }
            return answer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            var tags = new TagList { { "operation", operation.ToString() }, { "outcome", outcome } };
            MoneyMentorTelemetry.FinanceQueries.Add(1, tags);
            MoneyMentorTelemetry.FinanceQueryDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
        }
    }

    private async Task<FinanceQuestionAnswerModel> AnswerCoreAsync(AppUserContext userContext, FinanceQuestionRequest request,
        FinanceQuestionParseResult parsed, CancellationToken cancellationToken)
    {
        if (parsed.Kind == FinanceQuestionKind.Unknown)
            return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, userContext.CurrencyCode,
                "I can answer questions like where you spent most this month, how much you spent on a category, or your income over a date range. Please specify a supported question and period.");

        // The reader resolves household access and excludes deleted and inaccessible rows.
        var period = await transactionReader.ListPeriodTransactionsAsync(userContext, request.HouseholdId,
            parsed.PeriodStart, parsed.PeriodEnd, cancellationToken);
        Guid? accountId = null;
        if (parsed.Account is not null)
        {
            if (accounts is not null)
            {
                var visible = await accounts.ListAsync(userContext, request.HouseholdId, cancellationToken);
                var matches = visible.Where(account => Equal(account.Name, parsed.Account)).ToArray();
                if (matches.Length == 0)
                    matches = visible.Where(account => account.Aliases.Any(alias => Equal(alias, parsed.Account))).ToArray();
                if (matches.Length != 1)
                    return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, period.CurrencyCode,
                        "Please specify one account by its configured name.");
                accountId = matches[0].Id;
            }
        }
        IEnumerable<TransactionModel> Filter(IEnumerable<TransactionModel> rows) => rows.Where(row =>
            (parsed.Account is null || (accountId is Guid id ? row.AccountId == id : Equal(row.AccountName, parsed.Account)))
            && (parsed.Merchant is null || Equal(row.MerchantName, parsed.Merchant) || Equal(row.SenderName, parsed.Merchant))
            && (parsed.CategoryName is null || Equal(row.CategoryName, parsed.CategoryName) || Equal(row.ParentCategoryName, parsed.CategoryName)));

        var selected = Filter(period.Transactions).ToArray();
        if (parsed.Kind == FinanceQuestionKind.TrackingDates)
            return TrackingDates(request, parsed, period.CurrencyCode, selected, userContext.TimeZone);
        if (parsed.Kind == FinanceQuestionKind.SemanticSearch)
        {
            var ownExpenses = selected.Where(row => row.UserProfileId == userContext.UserProfileId
                && row.FinancialImpact.Spending > 0m).ToArray();
            var result = semanticSearch is null || parsed.Topic is null ? null
                : await semanticSearch.SearchAsync(userContext, ownExpenses, parsed.Topic, cancellationToken);
            if (result is null)
                return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, period.CurrencyCode,
                    "Semantic search is currently unavailable. Try specifying a category or merchant.");
            var byId = ownExpenses.ToDictionary(row => row.Id);
            var matches = result.MatchIds.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).Take(10).ToArray();
            var details = string.Join("; ", matches.Select(row =>
                $"{row.TransactionDate:yyyy-MM-dd}: {row.Description ?? row.MerchantName ?? row.CategoryName ?? "Expense"} ({FormatAmount(row.Amount, period.CurrencyCode)})"));
            var coverage = result.Mode == SemanticRetrievalMode.LexicalOnly
                ? "Only exact keyword matches are available right now."
                : result.IndexedCount < result.EligibleCount
                    ? $"Semantic indexing covers {result.IndexedCount} of {result.EligibleCount} eligible expenses; keyword matches may include unindexed expenses."
                    : "";
            return CreateAnswer(parsed.Kind, request, parsed, period.CurrencyCode,
                (matches.Length == 0 ? "No personal expenses matched that topic."
                : $"Possible matches from your personal expenses: {details}. This is not a complete list or a spending total.") +
                (coverage.Length > 0 ? " " + coverage : ""))
                with { Matches = matches.Select(ToMatch).ToArray() };
        }
        var categoryName = parsed.CategoryName is null ? null : selected
            .SelectMany(row => new[] { row.CategoryName, row.ParentCategoryName })
            .FirstOrDefault(name => Equal(name, parsed.CategoryName)) ?? parsed.CategoryName;
        var expenses = selected.Where(row => row.FinancialImpact.Spending != 0m).ToArray();
        var spends = expenses.Sum(row => row.FinancialImpact.Spending);
        var categories = expenses.GroupBy(SpendingCategory,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new CategorySpendSummaryModel(group.Key, group.Sum(row => row.FinancialImpact.Spending),
                null, SpendingJudgment.Healthy, "Net tracked spending."))
            .OrderByDescending(category => category.Amount).ThenBy(category => category.Name).ToArray();
        var label = PeriodLabel(parsed.PeriodStart, parsed.PeriodEnd);
        var filters = string.Join(", ", new[] { parsed.CategoryName, parsed.Merchant, parsed.Account }.OfType<string>());
        var scope = filters.Length == 0 ? label : $"{label} ({filters})";
        var currency = period.CurrencyCode;
        var total = FormatAmount(spends, currency);

        switch (parsed.Kind)
        {
            case FinanceQuestionKind.SpendingComparison:
                var baselineStart = parsed.ComparisonPeriodStart!.Value;
                var baselineEnd = parsed.ComparisonPeriodEnd!.Value;
                var baseline = await transactionReader.ListPeriodTransactionsAsync(userContext, request.HouseholdId,
                    baselineStart, baselineEnd, cancellationToken);
                if (!Equal(baseline.CurrencyCode, currency))
                    return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, currency,
                        "The periods could not be compared in the same currency.");
                var baselineAmount = Filter(baseline.Transactions).Sum(row => row.FinancialImpact.Spending);
                var difference = spends - baselineAmount;
                decimal? percentage = baselineAmount > 0m ? decimal.Round(difference / baselineAmount * 100m, 1) : null;
                var direction = difference > 0m ? "more" : "less";
                var change = difference == 0m ? "the same amount" : $"{FormatAmount(Math.Abs(difference), currency)} {direction}";
                return CreateAnswer(parsed.Kind, request, parsed, currency,
                    $"Your net tracked spending in {scope} was {total}, compared with {FormatAmount(baselineAmount, currency)} in {PeriodLabel(baselineStart, baselineEnd)}: {change}.",
                    spends, categoryName, categories) with
                { Comparison = new(baselineStart, baselineEnd, baselineAmount, difference, percentage) };
            case FinanceQuestionKind.LargestExpense:
                var largest = expenses.Where(row => row.FinancialImpact.Spending > 0m)
                    .OrderByDescending(row => row.FinancialImpact.Spending).ThenByDescending(row => row.TransactionDate)
                    .ThenBy(row => row.Id).FirstOrDefault();
                return largest is null
                    ? CreateAnswer(parsed.Kind, request, parsed, currency, $"I do not see any tracked expenses for {scope}.")
                    : CreateAnswer(parsed.Kind, request, parsed, currency,
                        $"Your largest positive spending entry in {scope} was {ToMatch(largest).Description}: {FormatAmount(largest.FinancialImpact.Spending, currency)} on {largest.TransactionDate:yyyy-MM-dd}.",
                        largest.FinancialImpact.Spending, largest.CategoryName) with { Matches = [ToMatch(largest)] };
            case FinanceQuestionKind.TopSpendingCategory:
                var top = categories.FirstOrDefault();
                return top is null
                    ? CreateAnswer(parsed.Kind, request, parsed, currency, $"I do not see any tracked expenses for {scope}.")
                    : CreateAnswer(parsed.Kind, request, parsed, currency,
                        $"You spent the most on {top.Name}: {FormatAmount(top.Amount, currency)} in {scope}.",
                        top.Amount, top.Name, categories);
            case FinanceQuestionKind.SpendingBreakdown:
                var details = string.Join("; ", categories.Take(5).Select(item => $"{item.Name}: {FormatAmount(item.Amount, currency)}"));
                return CreateAnswer(parsed.Kind, request, parsed, currency,
                    categories.Length == 0 ? $"I do not see any tracked expenses for {scope}."
                    : $"Your net tracked spending in {scope} was {total}. {(categories.Length > 5 ? "Top categories" : "Categories")}: {details}.",
                    spends, categories: categories);
            case FinanceQuestionKind.IncomeTotal:
                var income = selected.Sum(row => row.FinancialImpact.Income);
                return CreateAnswer(parsed.Kind, request, parsed, currency,
                    $"Your tracked income in {scope} was {FormatAmount(income, currency)}.", income);
            default:
                return CreateAnswer(parsed.Kind, request, parsed, currency,
                    $"You spent {total} in {scope} (net of refunds and reversals).",
                    spends, categoryName, categories);
        }
    }

    private static string SpendingCategory(TransactionModel row) =>
        row.ParentCategoryName ?? row.CategoryName ?? "Uncategorized";

    private static FinanceQuestionAnswerModel TrackingDates(FinanceQuestionRequest request,
        FinanceQuestionParseResult parsed, string currency, TransactionModel[] selected, string timeZone)
    {
        var category = parsed.ResultCategory!;
        // A category total may include several purchases and refunds. Always re-read
        // visible entries instead of treating the user's quoted total as one expense.
        var rows = selected.Where(row => row.FinancialImpact.Spending != 0m
                && (Equal(parsed.CategoryName, category) || Equal(SpendingCategory(row), category)))
            .OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Id).ToArray();
        var total = rows.Sum(row => row.FinancialImpact.Spending);
        if (rows.Length == 0 || !FinanceQuestionParser.ReferencesAnswer(request.Text, category, total))
            return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, currency,
                $"I couldn’t match that to the {category} spending for {PeriodLabel(parsed.PeriodStart, parsed.PeriodEnd)}. Which category and period did you mean?");

        var zone = TimeZoneInfo.FindSystemTimeZoneById(
            UserTimeZone.TryNormalize(timeZone, out var id) ? id : UserTimeZone.DefaultId);
        static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        string Entry(TransactionModel row)
        {
            var logged = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.CreatedAt, zone).DateTime);
            var purchase = logged == row.TransactionDate ? "" : $" (transaction date {Date(row.TransactionDate)})";
            return $"{FormatAmount(row.FinancialImpact.Spending, currency)} logged on {Date(logged)}{purchase}";
        }

        const int limit = 5;
        var message = rows.Length == 1
            ? $"{category} · {Entry(rows[0])}."
            : $"{category} totaled {FormatAmount(total, currency)} across {rows.Length} entries.\n"
                + string.Join("\n", rows.Take(limit).Select(Entry));
        if (rows.Length > limit) message += $"\nShowing the {limit} most recently logged entries.";
        return CreateAnswer(parsed.Kind, request, parsed, currency, message, total, category);
    }

    private static bool Equal(string? left, string? right) =>
        left is not null && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static FinanceTransactionMatchModel ToMatch(TransactionModel row) =>
        new(row.Id, row.TransactionDate, row.Description ?? row.MerchantName ?? row.CategoryName ?? "Expense",
            row.CategoryName, row.MerchantName, row.FinancialImpact.Spending);

    private static string PeriodLabel(DateOnly start, DateOnly end) =>
        start.Day == 1 && end == start.AddMonths(1).AddDays(-1)
            ? start.ToString("MMMM yyyy", CultureInfo.InvariantCulture)
            : $"{start:yyyy-MM-dd} to {end:yyyy-MM-dd}";

    private static FinanceQuestionAnswerModel CreateAnswer(FinanceQuestionKind kind, FinanceQuestionRequest request,
        FinanceQuestionParseResult parsed, string currency, string answer, decimal? amount = null,
        string? categoryName = null, IReadOnlyCollection<CategorySpendSummaryModel>? categories = null) =>
        new(kind, request.Text, answer, $"{parsed.PeriodStart:yyyy-MM}", parsed.PeriodStart, parsed.PeriodEnd,
            currency, amount, categoryName, categories ?? []);

    private static string FormatAmount(decimal amount, string currencyCode)
    {
        var formattedAmount = amount.ToString("0.##", CultureInfo.InvariantCulture);
        return string.Equals(currencyCode, "INR", StringComparison.OrdinalIgnoreCase)
            ? $"₹{formattedAmount}"
            : $"{currencyCode.ToUpperInvariant()} {formattedAmount}";
    }
}
