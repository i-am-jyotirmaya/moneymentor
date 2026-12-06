using System.Globalization;
using System.Text.RegularExpressions;

namespace MoneyMentor.Application.Finance;

public sealed partial class FinanceQuestionParser
{
    public FinanceQuestionParseResult Parse(string text, DateOnly? referenceDate, FinanceQueryPlan? plan = null)
    {
        var reference = referenceDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);
        if (reference.Year is < 2 or >= 9999) return Unknown(reference);
        var start = new DateOnly(reference.Year, reference.Month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        if (plan is not null)
        {
            // Explicit but invalid provider plans must not silently widen a query.
            var kind = plan.Operation switch
            {
                "spending_total" => string.IsNullOrWhiteSpace(plan.Category)
                    ? FinanceQuestionKind.SpendingTotal : FinanceQuestionKind.CategorySpendTotal,
                "spending_breakdown" => FinanceQuestionKind.SpendingBreakdown,
                "top_spending_category" => FinanceQuestionKind.TopSpendingCategory,
                "income_total" => FinanceQuestionKind.IncomeTotal,
                "semantic_search" when !string.IsNullOrWhiteSpace(plan.Topic) => FinanceQuestionKind.SemanticSearch,
                _ => FinanceQuestionKind.Unknown
            };
            if (!DateOnly.TryParseExact(plan.PeriodStart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
                || !DateOnly.TryParseExact(plan.PeriodEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end)
                || !ValidPeriod(start, end, reference)
                || !ValidFilter(plan.Category) || !ValidFilter(plan.Merchant) || !ValidFilter(plan.Account) || !ValidFilter(plan.Topic)
                || (plan.Topic is not null && kind != FinanceQuestionKind.SemanticSearch))
                return Unknown(reference);
            return new(kind, start, end, Clean(plan.Category), Clean(plan.Merchant), Clean(plan.Account), Clean(plan.Topic));
        }

        var normalized = text.Trim().ToLowerInvariant();
        var dates = DateRangeRegex().Match(normalized);
        var days = LastDaysRegex().Match(normalized);
        var namedMonth = NamedMonthRegex().Match(normalized);
        if (dates.Success)
        {
            if (!DateOnly.TryParseExact(dates.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
                || !DateOnly.TryParseExact(dates.Groups[2].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
                return Unknown(reference);
        }
        else if (days.Success)
        {
            if (!int.TryParse(days.Groups[1].Value, out var count) || count is < 1 or > 366)
                return Unknown(reference);
            start = reference.AddDays(1 - count);
            end = reference;
        }
        else if (normalized.Contains("yesterday"))
            start = end = reference.AddDays(-1);
        else if (normalized.Contains("today"))
            start = end = reference;
        else if (normalized.Contains("last week") || normalized.Contains("this week"))
        {
            start = reference.AddDays(-(((int)reference.DayOfWeek + 6) % 7));
            if (normalized.Contains("last week")) start = start.AddDays(-7);
            end = start.AddDays(6);
        }
        else if (normalized.Contains("last month"))
        {
            end = start.AddDays(-1);
            start = start.AddMonths(-1);
        }
        else if (normalized.Contains("this year") || normalized.Contains("last year"))
        {
            var year = normalized.Contains("last year") ? reference.Year - 1 : reference.Year;
            start = new(year, 1, 1);
            end = new(year, 12, 31);
        }
        else if (namedMonth.Success)
        {
            if (!DateTime.TryParseExact(namedMonth.Groups["month"].Value, "MMMM", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var month))
                return Unknown(reference);
            var year = namedMonth.Groups["year"].Success && int.TryParse(namedMonth.Groups["year"].Value, out var explicitYear)
                ? explicitYear : month.Month > reference.Month ? reference.Year - 1 : reference.Year;
            if (year is < 1 or >= 9999) return Unknown(reference);
            start = new(year, month.Month, 1);
            end = start.AddMonths(1).AddDays(-1);
        }
        if (!ValidPeriod(start, end, reference)) return Unknown(reference);

        var question = PeriodRegex().Replace(normalized, " ").Trim(' ', '?', '.');
        if (UnsupportedRegex().IsMatch(question)) return Unknown(reference);
        var accountMatch = AccountRegex().Match(question);
        var account = accountMatch.Success ? Clean(accountMatch.Groups[1].Value) : null;
        if (accountMatch.Success) question = question[..accountMatch.Index].Trim();
        var merchantMatch = MerchantRegex().Match(question);
        var merchant = merchantMatch.Success ? Clean(merchantMatch.Groups[1].Value) : null;
        if (merchantMatch.Success) question = question[..merchantMatch.Index].Trim();
        var categoryMatch = CategoryRegex().Match(question);
        var category = categoryMatch.Success ? Clean(categoryMatch.Groups[1].Value) : null;
        var kindFallback = TopRegex().IsMatch(question) ? FinanceQuestionKind.TopSpendingCategory
            : BreakdownRegex().IsMatch(question) ? FinanceQuestionKind.SpendingBreakdown
            : IncomeRegex().IsMatch(question) ? FinanceQuestionKind.IncomeTotal
            : category is not null ? FinanceQuestionKind.CategorySpendTotal
            : SpendRegex().IsMatch(question) ? FinanceQuestionKind.SpendingTotal
            : FinanceQuestionKind.Unknown;
        return new(kindFallback, start, end, category, merchant, account);
    }

    private static bool ValidPeriod(DateOnly start, DateOnly end, DateOnly reference) =>
        start <= end && start <= reference && end.DayNumber - start.DayNumber <= 365;

    private static bool ValidFilter(string? value) => value is null || value.Trim().Length is > 0 and <= 128;
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim(' ', '?', '.');
    private static FinanceQuestionParseResult Unknown(DateOnly reference) =>
        new(FinanceQuestionKind.Unknown, reference, reference);

    [GeneratedRegex(@"\b(\d{4}-\d{2}-\d{2})\s+(?:to|through|and)\s+(\d{4}-\d{2}-\d{2})\b")]
    private static partial Regex DateRangeRegex();
    [GeneratedRegex(@"\b(?:last|past)\s+(\d+)\s+days\b")]
    private static partial Regex LastDaysRegex();
    [GeneratedRegex(@"\b(?:from\s+|between\s+)?\d{4}-\d{2}-\d{2}\s+(?:to|through|and)\s+\d{4}-\d{2}-\d{2}\b|\b(?:last|past)\s+\d+\s+days\b|\b(?:this|current|last)\s+(?:week|month|year)\b|\b(?:today|yesterday)\b|\b(?:in|during)\s+(?:january|february|march|april|may|june|july|august|september|october|november|december)(?:\s+\d{4})?\b")]
    private static partial Regex PeriodRegex();
    [GeneratedRegex(@"\b(?:in|during)\s+(?<month>january|february|march|april|may|june|july|august|september|october|november|december)(?:\s+(?<year>\d{4}))?\b")]
    private static partial Regex NamedMonthRegex();
    [GeneratedRegex(@"\b(?:should|could|can)\s+i\s+(?:spend|afford|buy)\b|\b(?:last|past|previous)\s+\d+\s+(?:weeks|months|years)\b|\b(?:compared|versus|vs)\b|\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex UnsupportedRegex();
    [GeneratedRegex(@"\b(?:using|via|with)\s+(.+)$")]
    private static partial Regex AccountRegex();
    [GeneratedRegex(@"\b(?:at|from)\s+(.+)$")]
    private static partial Regex MerchantRegex();
    [GeneratedRegex(@"\bhow\s+much\b.*?\bon\s+(.+)$")]
    private static partial Regex CategoryRegex();
    [GeneratedRegex(@"\b(?:spend|spent|spending)\b.*\b(?:most|highest|largest)\b")]
    private static partial Regex TopRegex();
    [GeneratedRegex(@"\bwhere\b.*\b(?:spend|spent|money)\b|\b(?:spending|expense)\s+breakdown\b")]
    private static partial Regex BreakdownRegex();
    [GeneratedRegex(@"\b(?:how much|total|what)\b.*\b(?:income|earn|earned|receive|received)\b|\btotal income\b")]
    private static partial Regex IncomeRegex();
    [GeneratedRegex(@"\b(?:how much|total)\b.*\b(?:spend|spent|spending|expenses)\b|\btotal\s+(?:spending|expenses)\b")]
    private static partial Regex SpendRegex();
}

public sealed record FinanceQuestionParseResult(FinanceQuestionKind Kind, DateOnly PeriodStart, DateOnly PeriodEnd,
    string? CategoryName = null, string? Merchant = null, string? Account = null, string? Topic = null);
