using System.Globalization;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.FinancialAccounts;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;

namespace MoneyMentor.Application.Finance;

public sealed class FinanceQuestionService(
    IFinanceTransactionReader transactionReader,
    FinanceQuestionParser questionParser,
    IFinancialAccountService? accounts = null,
    ITransactionSemanticSearch? semanticSearch = null) : IFinanceQuestionService
{
    public async Task<FinanceQuestionAnswerModel> AnswerAsync(
        AppUserContext userContext,
        FinanceQuestionRequest request,
        CancellationToken cancellationToken)
    {
        var parsed = questionParser.Parse(request.Text, request.ReferenceDate ?? userContext.CurrentDate, request.Query);
        if (parsed.Kind == FinanceQuestionKind.Unknown)
            return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, userContext.CurrencyCode,
                "I can answer questions like where you spent most this month, how much you spent on a category, or your income over a date range. Please specify a supported question and period.");

        // The reader resolves household access and excludes deleted and inaccessible rows.
        var period = await transactionReader.ListPeriodTransactionsAsync(userContext, request.HouseholdId,
            parsed.PeriodStart, parsed.PeriodEnd, cancellationToken);
        var rows = period.Transactions.AsEnumerable();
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
                rows = rows.Where(row => row.AccountId == matches[0].Id);
            }
            else
                rows = rows.Where(row => Equal(row.AccountName, parsed.Account));
        }
        if (parsed.Merchant is not null)
            rows = rows.Where(row => Equal(row.MerchantName, parsed.Merchant) || Equal(row.SenderName, parsed.Merchant));
        if (parsed.CategoryName is not null)
            rows = rows.Where(row => Equal(row.CategoryName, parsed.CategoryName)
                || Equal(row.ParentCategoryName, parsed.CategoryName));

        var selected = rows.ToArray();
        if (parsed.Kind == FinanceQuestionKind.SemanticSearch)
        {
            var ownExpenses = selected.Where(row => row.UserProfileId == userContext.UserProfileId
                && row.FinancialImpact.Spending > 0m).ToArray();
            var ids = semanticSearch is null || parsed.Topic is null ? null
                : await semanticSearch.SearchAsync(userContext, ownExpenses, parsed.Topic, cancellationToken);
            if (ids is null)
                return CreateAnswer(FinanceQuestionKind.Unknown, request, parsed, period.CurrencyCode,
                    "Semantic search is currently unavailable. Try specifying a category or merchant.");
            var byId = ownExpenses.ToDictionary(row => row.Id);
            var matches = ids.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).Take(10).ToArray();
            var details = string.Join("; ", matches.Select(row =>
                $"{row.TransactionDate:yyyy-MM-dd}: {row.Description ?? row.MerchantName ?? row.CategoryName ?? "Expense"} ({FormatAmount(row.Amount, period.CurrencyCode)})"));
            return CreateAnswer(parsed.Kind, request, parsed, period.CurrencyCode,
                matches.Length == 0 ? "No indexed personal expenses matched that topic. Indexing may still be in progress."
                : $"Possible matches from your indexed personal expenses: {details}. This is not a complete list or a spending total.");
        }
        var categoryName = parsed.CategoryName is null ? null : selected
            .SelectMany(row => new[] { row.CategoryName, row.ParentCategoryName })
            .FirstOrDefault(name => Equal(name, parsed.CategoryName)) ?? parsed.CategoryName;
        var expenses = selected.Where(row => row.FinancialImpact.Spending != 0m).ToArray();
        var spends = expenses.Sum(row => row.FinancialImpact.Spending);
        var categories = expenses.GroupBy(row => row.ParentCategoryName ?? row.CategoryName ?? "Uncategorized",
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

    private static bool Equal(string? left, string? right) =>
        left is not null && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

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
