using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Transactions;

namespace MoneyMentor.Application.Finance;

public interface ITransactionSemanticSearch
{
    // Null means unavailable, not an empty search result.
    Task<IReadOnlyList<Guid>?> SearchAsync(AppUserContext user,
        IReadOnlyCollection<TransactionModel> authorizedTransactions, string topic, CancellationToken ct);
}
