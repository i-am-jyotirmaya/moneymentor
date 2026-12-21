using MoneyMentor.Application.Finance;
using Xunit;

namespace MoneyMentor.Application.Tests.Finance;

public sealed class TransactionSemanticRankerTests
{
    [Fact]
    public void ExactKeywordFallbackRecoversUnindexedRowsAndNormalizesPlurals()
    {
        var flight = new SemanticRankDocument(Guid.NewGuid(), "flight ticket", "IndiGo");
        var other = new SemanticRankDocument(Guid.NewGuid(), "train tickets", "IRCTC");
        var result = TransactionSemanticRanker.Rank([flight, other], [], "flight tickets");
        Assert.Equal(flight.Id, Assert.Single(result));
    }

    [Fact]
    public void PartialQualifiersNeedStrongerEvidenceAndParentDoesNotCompleteDescription()
    {
        var meal = new SemanticRankDocument(Guid.NewGuid(), "pizza dinner", "Restaurant", "Food Delivery", "Food");
        var grocery = new SemanticRankDocument(Guid.NewGuid(), "fast delivery groceries", "Instamart", "Groceries", "Food");
        var result = TransactionSemanticRanker.Rank([meal, grocery], [new(grocery.Id, 0.52)], "food delivery");
        Assert.Equal(meal.Id, Assert.Single(result));
        // Stronger vector evidence can still recover a genuine paraphrase.
        Assert.Contains(grocery.Id, TransactionSemanticRanker.Rank([meal, grocery], [new(grocery.Id, 0.80)], "food delivery"));
    }

    [Fact]
    public void PureSemanticParaphraseRetainsOriginalVectorCutoff()
    {
        var doc = new SemanticRankDocument(Guid.NewGuid(), "bridal makeup trial", "Glow Studio");
        var unknown = Guid.NewGuid();
        var result = TransactionSemanticRanker.Rank([doc], [new(doc.Id, 0.46), new(unknown, 0.99)], "wedding preparation");
        Assert.Equal(doc.Id, Assert.Single(result));
        Assert.Empty(TransactionSemanticRanker.Rank([doc], [new(doc.Id, 0.44)], "wedding preparation"));
    }

    [Fact]
    public void MultilingualTokensRetainMarksAndGenericTopicIsRejected()
    {
        var milk = new SemanticRankDocument(Guid.NewGuid(), "दूध और दही", "Local dairy");
        Assert.Equal(milk.Id, Assert.Single(TransactionSemanticRanker.Rank([milk], [], "दूध का खर्च")));
        Assert.False(TransactionSemanticRanker.HasMeaningfulTerms("show my expenses"));
        Assert.Empty(TransactionSemanticRanker.Rank([milk], [new(milk.Id, 0.99)], "show my expenses"));
    }

    [Fact]
    public void RankingIsBoundedAndDeterministicWhenScoresTie()
    {
        var docs = Enumerable.Range(1, 15).Select(i => new SemanticRankDocument(
            new Guid(i, 0, 0, new byte[8]), "wedding flowers", "Florist")).ToArray();
        var ranked = TransactionSemanticRanker.Rank(docs.Reverse(), [], "wedding");
        Assert.Equal(TransactionSemanticRanker.ResultLimit, ranked.Count);
        Assert.Equal(docs.Take(10).Select(x => x.Id), ranked);
    }
}
