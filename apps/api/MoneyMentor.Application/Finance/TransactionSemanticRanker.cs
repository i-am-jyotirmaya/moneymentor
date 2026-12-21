using System.Text;
using System.Text.RegularExpressions;

namespace MoneyMentor.Application.Finance;

public sealed record SemanticRankDocument(Guid Id, string? Description, string? Merchant,
    string? Category = null, string? ParentCategory = null);

public sealed record SemanticVectorScore(Guid Id, double Similarity);

// Hybrid ranking only works within the caller's already authorized, current documents.
// A full lexical match can recover unindexed rows; partial matches never admit rows.
public static partial class TransactionSemanticRanker
{
    public const double MinimumSimilarity = 0.45;
    public const double PartialMatchMinimumSimilarity = 0.60;
    public const double LexicalBoost = 0.20;
    public const int ResultLimit = 10;
    public const int DenseCandidateLimit = 50;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "for", "to", "on", "of", "my", "at", "in", "and", "with",
        "find", "show", "related", "expenses", "expense", "spending", "transactions", "transaction",
        "spent", "spend", "payments", "payment", "purchases", "purchase",
        "ka", "ki", "ke", "pe", "par", "mera", "meri", "kharcha", "kharch",
        "का", "की", "के", "पर", "खर्च", "मेरे", "मेरी"
    };

    public static bool HasMeaningfulTerms(string topic) => Tokens(topic).Count > 0;

    public static IReadOnlyList<Guid> Rank(IEnumerable<SemanticRankDocument> documents,
        IEnumerable<SemanticVectorScore> denseScores, string topic,
        double minimumSimilarity = MinimumSimilarity, double lexicalBoost = LexicalBoost,
        double partialMatchMinimumSimilarity = PartialMatchMinimumSimilarity)
    {
        var terms = Tokens(topic);
        if (terms.Count == 0) return [];
        var scores = denseScores.Where(x => double.IsFinite(x.Similarity) && x.Similarity >= minimumSimilarity)
            .GroupBy(x => x.Id).ToDictionary(group => group.Key, group => group.Max(x => x.Similarity));
        return documents.Select(document =>
            {
                // A parent category may support a leaf category, but not complete an
                // unrelated description: "Food" + "delivery groceries" != food delivery.
                var textTerms = Tokens(string.Join(" ", document.Description, document.Merchant, document.Category));
                var categoryTerms = Tokens(string.Join(" ", document.Category, document.ParentCategory));
                var coverage = (double)Math.Max(terms.Count(textTerms.Contains), terms.Count(categoryTerms.Contains)) / terms.Count;
                var hasDense = scores.TryGetValue(document.Id, out var similarity);
                var complete = terms.Count > 0 && coverage == 1d;
                // Partial overlap is a warning that a qualifier might be wrong, e.g.
                // "Apollo dental cleaning" matching a different clinic. A purely
                // semantic paraphrase with no overlap keeps the existing dense floor.
                var partial = coverage > 0d && !complete;
                var eligible = complete || (hasDense && (!partial || similarity >= Math.Max(minimumSimilarity, partialMatchMinimumSimilarity)));
                // Keep dense-only admission unchanged. Exact lexical evidence gets a
                // conservative score floor; it cannot imply that all expenses were found.
                var score = Math.Max(hasDense ? similarity : 0d, complete ? minimumSimilarity : 0d)
                    + lexicalBoost * coverage;
                return new { document.Id, Eligible = eligible, Score = score, Coverage = coverage,
                    Dense = hasDense ? similarity : 0d };
            })
            .Where(row => row.Eligible)
            .OrderByDescending(row => row.Score)
            .ThenByDescending(row => row.Coverage)
            .ThenByDescending(row => row.Dense)
            .ThenBy(row => row.Id)
            .Select(row => row.Id).Distinct().Take(ResultLimit).ToArray();
    }

    private static HashSet<string> Tokens(string value) => TokenRegex()
        .Matches(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        .Select(match => match.Value)
        .Where(token => token.Length > 0 && !StopWords.Contains(token))
        .Select(NormalizeToken)
        .ToHashSet(StringComparer.Ordinal);

    private static string NormalizeToken(string token)
    {
        // Narrow English plural normalization only; leave Hindi and short
        // merchant acronyms intact. This is not a language stemmer.
        if (token.Length <= 4 || token.Any(c => c is < 'a' or > 'z') || token is "news" or "series" or "species")
            return token;
        if (token.EndsWith("ies", StringComparison.Ordinal)) return token[..^3] + "y";
        return token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal)
            && !token.EndsWith("us", StringComparison.Ordinal) && !token.EndsWith("is", StringComparison.Ordinal)
            ? token[..^1] : token;
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
