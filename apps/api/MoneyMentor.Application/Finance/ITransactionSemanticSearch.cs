using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Transactions;

namespace MoneyMentor.Application.Finance;

public enum SemanticRetrievalMode { Hybrid, LexicalOnly, Empty }

public sealed record TransactionSemanticSearchResult(IReadOnlyList<Guid> MatchIds,
    SemanticRetrievalMode Mode, int EligibleCount, int IndexedCount);

public interface ITransactionSemanticSearch
{
    // Null means unavailable, not an empty search result.
    Task<TransactionSemanticSearchResult?> SearchAsync(AppUserContext user,
        IReadOnlyCollection<TransactionModel> authorizedTransactions, string topic, CancellationToken ct);
}
