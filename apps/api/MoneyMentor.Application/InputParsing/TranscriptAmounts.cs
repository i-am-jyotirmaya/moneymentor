using System.Globalization;
using System.Text.RegularExpressions;

namespace MoneyMentor.Application.InputParsing;

// A provider's proposed amount is never evidence of what the user said.
internal static class TranscriptAmounts
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Months = @"jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sept?(?:ember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?";

    internal static readonly Regex AmountRegex = new(
        @"(?<![\p{L}\p{N}])(?:(?<prefix>\u20b9|rs\.?|inr|rupees?|rupaye)\s*)?(?<number>\d+(?:[,\s]\d{2,3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)(?:\s*(?<unit>k|thousand|thousands|lakh|lakhs|lac|lacs|crore|crores|cr))?(?:\s*(?<suffix>\u20b9|rs\.?|inr|rupees?|rupaye|bucks))?(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static decimal GetAmountMultiplier(string unit)
    {
        return unit.ToLowerInvariant() switch
        {
            "k" or "thousand" or "thousands" => 1_000m,
            "lakh" or "lakhs" or "lac" or "lacs" => 100_000m,
            "crore" or "crores" or "cr" => 10_000_000m,
            _ => 1m
        };
    }

    public static IEnumerable<(decimal Amount, int Start, int Length)> Find(string text)
    {
        if (SpokenAmountParser.FindConflictingCurrencyTranscript(text) is not null) yield break;
        foreach (Match match in AmountRegex.Matches(text))
        {
            var number = ExpenseInputTextNormalizer.RemoveWhitespace(match.Groups["number"].Value.Replace(",", ""));
            if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                || value is <= 0 or > 999999999999m) continue;
            if (!match.Groups["prefix"].Success && !match.Groups["suffix"].Success && !match.Groups["unit"].Success
                && IsNonMonetary(text, match.Index, match.Length)) continue;
            yield return (value * GetAmountMultiplier(match.Groups["unit"].Value),
                match.Index, match.Length);
        }
        foreach (var amount in SpokenAmountParser.FindAll(text))
            if (!IsNonMonetary(text, amount.Start, amount.Length)) yield return amount;
    }

    public static bool IsAmountOnly(string text)
    {
        var reply = text.Trim().TrimEnd('.', '!');
        return Find(reply).Any(a => a.Start == 0 && a.Length == reply.Length);
    }

    private static bool IsNonMonetary(string text, int start, int length)
    {
        var before = text[Math.Max(0, start - 60)..start];
        var end = start + length;
        var after = text[end..Math.Min(end + 36, text.Length)];
        if (length == 4 && Regex.IsMatch(before, @"\b(?:in|on|since|during)\s+$", Options)
            && int.TryParse(text.AsSpan(start, length), out var year) && year is >= 1900 and <= 2100)
            return true;
        return Regex.IsMatch(before, $@"(?:[/#:\-]|\d[.,]|\b(?:{Months}|account|card|ending(?: in| with)?|reference|order|ref|otp|pin|account number|card number|transaction id|bought|ordered|purchased)\s*)$", Options)
            || Regex.IsMatch(after, $@"^(?:[/:%\-]|[.,]\d|\s*(?:{Months}|days?|weeks?|months?|years?|hours?|minutes?|items?|pieces?|kg|litres?|units?)\b)", Options);
    }
}
