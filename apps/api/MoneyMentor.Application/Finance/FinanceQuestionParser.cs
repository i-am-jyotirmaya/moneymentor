using System.Globalization;
using System.Text.RegularExpressions;
using MoneyMentor.Application.InputParsing;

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
                "spending_comparison" => FinanceQuestionKind.SpendingComparison,
                "largest_expense" => FinanceQuestionKind.LargestExpense,
                _ => FinanceQuestionKind.Unknown
            };
            if (!DateOnly.TryParseExact(plan.PeriodStart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
                || !DateOnly.TryParseExact(plan.PeriodEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end)
                || !ValidPeriod(start, end, reference)
                || !ValidFilter(plan.Category) || !ValidFilter(plan.Merchant) || !ValidFilter(plan.Account) || !ValidFilter(plan.Topic)
                || (plan.Topic is not null && kind != FinanceQuestionKind.SemanticSearch))
                return Unknown(reference);
            DateOnly? comparisonStart = null, comparisonEnd = null;
            if (kind == FinanceQuestionKind.SpendingComparison)
            {
                if (!DateOnly.TryParseExact(plan.ComparisonPeriodStart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                    || !DateOnly.TryParseExact(plan.ComparisonPeriodEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
                    || !ValidPeriod(from, to, reference) || !NonOverlapping(start, end, from, to))
                    return Unknown(reference);
                comparisonStart = from;
                comparisonEnd = to;
            }
            else if (plan.ComparisonPeriodStart is not null || plan.ComparisonPeriodEnd is not null)
                return Unknown(reference);
            return new(kind, start, end, Clean(plan.Category), Clean(plan.Merchant), Clean(plan.Account), Clean(plan.Topic),
                comparisonStart, comparisonEnd);
        }

        var normalized = text.Trim().ToLowerInvariant();
        var comparison = ComparisonRegex().Match(normalized);
        if (!comparison.Success) comparison = ComparePairRegex().Match(normalized);
        if (comparison.Success)
        {
            var left = comparison.Groups[1].Value.Trim();
            var right = NormalizePeriodPhrase(comparison.Groups[2].Value.Trim(' ', '?', '.'));
            if (!PeriodRegex().IsMatch(left) || !IsOnlyPeriod(right)) return Unknown(reference);
            left = ComparePrefixRegex().Replace(left, "how much did i spend");
            var primary = Parse(left, reference);
            var baseline = Parse("how much did i spend " + right, reference);
            if (primary.Kind is not (FinanceQuestionKind.SpendingTotal or FinanceQuestionKind.CategorySpendTotal)
                || baseline.Kind != FinanceQuestionKind.SpendingTotal
                || !NonOverlapping(primary.PeriodStart, primary.PeriodEnd, baseline.PeriodStart, baseline.PeriodEnd))
                return Unknown(reference);
            return primary with { Kind = FinanceQuestionKind.SpendingComparison,
                ComparisonPeriodStart = baseline.PeriodStart, ComparisonPeriodEnd = baseline.PeriodEnd };
        }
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
        var kindFallback = LargestRegex().IsMatch(question) ? FinanceQuestionKind.LargestExpense
            : TopRegex().IsMatch(question) ? FinanceQuestionKind.TopSpendingCategory
            : BreakdownRegex().IsMatch(question) ? FinanceQuestionKind.SpendingBreakdown
            : IncomeRegex().IsMatch(question) ? FinanceQuestionKind.IncomeTotal
            : category is not null ? FinanceQuestionKind.CategorySpendTotal
            : SpendRegex().IsMatch(question) ? FinanceQuestionKind.SpendingTotal
            : FinanceQuestionKind.Unknown;
        return new(kindFallback, start, end, category, merchant, account);
    }

    public static bool IsFollowUp(string text)
    {
        var trimmed = NormalizeFollowUpText(text);
        // Both text and voice check this before offering the turn to any write path.
        if (TrackingDateRegex().IsMatch(trimmed) || FollowUpCompareRegex().IsMatch(trimmed)) return true;
        var match = FollowUpRegex().Match(trimmed);
        if (!match.Success) return false;
        var remainder = NormalizePeriodPhrase(match.Groups[1].Value.Trim().ToLowerInvariant());
        return !trimmed.StartsWith("and ", StringComparison.OrdinalIgnoreCase)
            || IsOnlyPeriod(remainder) || FollowUpFilterRegex().IsMatch(remainder);
    }

    public static bool IsExplicitAdvancedQuestion(string text) =>
        IsFollowUp(text) || (QuestionPrefixRegex().IsMatch(text.Trim())
            && (ComparisonRegex().IsMatch(text.Trim().ToLowerInvariant()) || ComparePairRegex().IsMatch(text.Trim().ToLowerInvariant())
                || LargestRegex().IsMatch(text.Trim().ToLowerInvariant())));

    public FinanceQuestionParseResult ResolveFollowUp(string text, DateOnly reference, FinanceQuestionParseResult previous)
    {
        if (reference.Year is < 2 or >= 9999 || !IsFollowUp(text) || !ValidPeriod(previous.PeriodStart, previous.PeriodEnd, reference))
            return Unknown(reference);
        var normalized = NormalizeFollowUpText(text);
        if (TrackingDateRegex().IsMatch(normalized))
        {
            if (previous.Kind is not (FinanceQuestionKind.TopSpendingCategory or FinanceQuestionKind.CategorySpendTotal
                or FinanceQuestionKind.TrackingDates) || string.IsNullOrWhiteSpace(previous.ResultCategory))
                return Unknown(reference);

            // Keep the original account, merchant and category filters. A date question
            // refers to the category shown in the answer, even if the ranking has changed.
            var period = PeriodRegex().Match(normalized);
            if (!period.Success) return previous with { Kind = FinanceQuestionKind.TrackingDates };
            var range = Parse("how much did i spend " + period.Value, reference);
            return range.Kind == FinanceQuestionKind.SpendingTotal
                ? previous with { Kind = FinanceQuestionKind.TrackingDates, PeriodStart = range.PeriodStart, PeriodEnd = range.PeriodEnd }
                : Unknown(reference);
        }
        var compare = FollowUpCompareRegex().Match(normalized);
        var follow = FollowUpRegex().Match(normalized);
        var remainder = NormalizePeriodPhrase((compare.Success ? compare.Groups[1].Value : follow.Groups[1].Value).Trim().ToLowerInvariant());
        // A follow-up modifies exactly one explicit dimension. No unsupported phrase can silently erase filters.
        if (IsOnlyPeriod(remainder))
        {
            var period = Parse("how much did i spend " + remainder, reference);
            if (period.Kind != FinanceQuestionKind.SpendingTotal) return Unknown(reference);
            if (compare.Success)
            {
                if (previous.Kind is not (FinanceQuestionKind.SpendingTotal or FinanceQuestionKind.CategorySpendTotal
                    or FinanceQuestionKind.SpendingComparison) || !NonOverlapping(previous.PeriodStart, previous.PeriodEnd,
                        period.PeriodStart, period.PeriodEnd)) return Unknown(reference);
                return previous with { Kind = FinanceQuestionKind.SpendingComparison,
                    ComparisonPeriodStart = period.PeriodStart, ComparisonPeriodEnd = period.PeriodEnd };
            }
            return previous with { PeriodStart = period.PeriodStart, PeriodEnd = period.PeriodEnd,
                Kind = previous.Kind == FinanceQuestionKind.SpendingComparison
                    ? previous.CategoryName is null ? FinanceQuestionKind.SpendingTotal : FinanceQuestionKind.CategorySpendTotal
                    : previous.Kind, ComparisonPeriodStart = null, ComparisonPeriodEnd = null };
        }
        if (compare.Success || !follow.Success || previous.Kind == FinanceQuestionKind.SpendingComparison)
            return Unknown(reference);
        // Explicit filter prefixes disambiguate a category from an account or merchant.
        var filter = FollowUpFilterRegex().Match(remainder);
        if (!filter.Success || !ValidFilter(filter.Groups[2].Value) || PeriodRegex().IsMatch(filter.Groups[2].Value))
            return Unknown(reference);
        var value = Clean(filter.Groups[2].Value);
        return filter.Groups[1].Value switch
        {
            "on" => previous with { CategoryName = value,
                Kind = previous.Kind == FinanceQuestionKind.SpendingTotal ? FinanceQuestionKind.CategorySpendTotal : previous.Kind },
            "at" => previous with { Merchant = value },
            "using" or "via" => previous with { Account = value },
            _ => Unknown(reference)
        };
    }

    internal static bool ReferencesAnswer(string text, string category, decimal total)
    {
        var subject = PeriodRegex().Replace(NormalizeFollowUpText(text), " ");
        var (amount, remaining) = HeuristicExpenseInputParser.ExtractQuotedAmount(subject);
        if (amount is not null && amount != total) return false;

        // Don't substitute the previous subject for an explicitly different one.
        var words = ExpenseInputTextNormalizer.ToSearchText(remaining)
            .Replace(ExpenseInputTextNormalizer.ToSearchText(category), " ", StringComparison.Ordinal);
        return TrackingWordsRegex().Replace(words, "").Trim().Length == 0;
    }

    [GeneratedRegex(@"^when\b|\bwhen$|\bwhen\s+(?:did|was|were|is|have|exactly|(?:i|we|you)\s+(?:tracked|logged|recorded|added|entered))\b|\b(?:what|which)\s+(?:date|day)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TrackingDateRegex();

    [GeneratedRegex(@"\b(?:when|on|what|which|date|day|did|was|were|i|we|you|track|tracked|record|recorded|log|logged|add|added|enter|entered|spend|spent|pay|paid|the|a|an|my|this|that|it|these|those|them|is|of|for|expense|expenses|transaction|transactions|amount|total|please|tell|me|can|could|so|and|exactly|how|about)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TrackingWordsRegex();

    private static bool IsOnlyPeriod(string phrase)
    {
        var match = PeriodRegex().Match(phrase);
        return match.Success && match.Index == 0 && match.Length == phrase.Length;
    }

    // Only unambiguous, complete follow-up phrases are normalized here. General
    // multilingual query interpretation remains the responsibility of the voice preset.
    private static string NormalizeFollowUpText(string text)
    {
        var trimmed = text.Trim().TrimEnd('?', '.', '।').Trim().ToLowerInvariant();
        if (HindiLastMonthRegex().IsMatch(trimmed)) return "what about last month";
        if (HindiThisMonthRegex().IsMatch(trimmed)) return "what about this month";
        return trimmed;
    }

    private static string NormalizePeriodPhrase(string phrase) =>
        BareMonthRegex().IsMatch(phrase) ? "in " + phrase : phrase;

    private static bool NonOverlapping(DateOnly start, DateOnly end, DateOnly otherStart, DateOnly otherEnd) =>
        end < otherStart || otherEnd < start;

    private static bool ValidPeriod(DateOnly start, DateOnly end, DateOnly reference) =>
        start <= end && start <= reference && end.DayNumber - start.DayNumber <= 365;

    private static bool ValidFilter(string? value) => value is null || Clean(value) is { Length: > 0 and <= 128 };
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
    [GeneratedRegex(@"\b(?:how\s+much|(?:largest|biggest|highest)\s+(?:expense|purchase|transaction))\b.*?\bon\s+(.+)$")]
    private static partial Regex CategoryRegex();
    [GeneratedRegex(@"^(.+?)\s+(?:compared\s+(?:to|with)|versus|vs\.?)(?:\s+)(.+)$")]
    private static partial Regex ComparisonRegex();
    [GeneratedRegex(@"^(compare\s+.+)\s+(?:with|to|against|and)\s+(.+)$")]
    private static partial Regex ComparePairRegex();
    [GeneratedRegex(@"^compare\s+(?:my\s+)?(?:spending|expenses)\b")]
    private static partial Regex ComparePrefixRegex();
    [GeneratedRegex(@"\b(?:largest|biggest|highest)\s+(?:expense|purchase|transaction)\b")]
    private static partial Regex LargestRegex();
    [GeneratedRegex(@"^(?:what\s+about|how\s+about|and)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FollowUpRegex();
    [GeneratedRegex(@"^compare\s+(?:that|it)\s+(?:to|with|against)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FollowUpCompareRegex();
    [GeneratedRegex(@"^(on|at|using|via)\s+(.+)$")]
    private static partial Regex FollowUpFilterRegex();
    [GeneratedRegex(@"^(?:compare|how|what|which|show|find|largest|biggest|highest)\b", RegexOptions.IgnoreCase)]
    private static partial Regex QuestionPrefixRegex();
    [GeneratedRegex(@"^(?:january|february|march|april|may|june|july|august|september|october|november|december)(?:\s+\d{4})?$")]
    private static partial Regex BareMonthRegex();
    [GeneratedRegex(@"^(?:aur\s+(?:pichle|pichhle|pichlay|last)\s+(?:mahine|maheene|month)(?:\s+(?:ka\s+kya|mein|me))?|और\s+पिछले\s+महीने(?:\s+का\s+क्या)?|पिछले\s+महीने\s+का\s+क्या)$")]
    private static partial Regex HindiLastMonthRegex();
    [GeneratedRegex(@"^(?:aur\s+(?:is|iss|this)\s+(?:mahine|maheene|month)(?:\s+(?:ka\s+kya|mein|me))?|और\s+इस\s+महीने(?:\s+का\s+क्या)?|इस\s+महीने\s+का\s+क्या)$")]
    private static partial Regex HindiThisMonthRegex();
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
    string? CategoryName = null, string? Merchant = null, string? Account = null, string? Topic = null,
    DateOnly? ComparisonPeriodStart = null, DateOnly? ComparisonPeriodEnd = null)
{
    // This is separate from CategoryName so "And last month?" still ranks all categories.
    public string? ResultCategory { get; init; }
}
