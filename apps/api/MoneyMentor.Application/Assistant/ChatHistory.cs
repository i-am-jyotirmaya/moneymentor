using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Transactions;

namespace MoneyMentor.Application.Assistant;

public sealed record ChatSyncRequest(Guid HouseholdId, DateTimeOffset? After, IReadOnlyList<ChatEntry> Messages);
public sealed record ChatEntry(Guid Id, string Role, string Text, long SentAt, Guid? ContextId = null,
    Guid? TransactionId = null, bool Undone = false, DateTimeOffset? TransactionUpdatedAt = null);
public sealed record ChatHistoryPage(IReadOnlyList<ChatEntry> Messages, DateTimeOffset? Cursor,
    bool HasMore, IReadOnlyCollection<TransactionModel> Transactions);
public sealed class ChatMessageConflictException : Exception;

public interface IChatHistoryService
{
    Task<ChatHistoryPage> SyncAsync(AppUserContext user, ChatSyncRequest request, CancellationToken ct);
}
