using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.Persistence;
using MoneyMentor.Infrastructure.Transactions;

namespace MoneyMentor.Infrastructure.Assistant;

internal sealed class PostgresChatHistoryService(MoneyMentorDbContext db, IHouseholdAccessService access,
    TransactionModelMapper mapper, TimeProvider clock) : IChatHistoryService
{
    private const string HistoryIntent = "ChatHistoryV1";
    private const int PageSize = 40;

    // SentAt is the original display time. CreatedAt is the server ingestion watermark, so a
    // late offline upload cannot disappear behind another device's cursor.
    private sealed record Details(long SentAt, Guid? ContextId, Guid? TransactionId, bool Undone,
        DateTimeOffset? TransactionUpdatedAt);

    public async Task<ChatHistoryPage> SyncAsync(AppUserContext user, ChatSyncRequest request, CancellationToken ct)
    {
        var household = await access.ResolveAsync(user, request.HouseholdId, false, ct);
        var sessions = db.AssistantSessions.Where(s =>
            s.UserProfileId == user.UserProfileId && s.HouseholdId == household.HouseholdId);
        var history = db.AssistantMessages.Where(m => m.Intent == HistoryIntent &&
            sessions.Any(s => s.Id == m.SessionId));
        if (request.Messages.Count > 0)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var scope = $"chat:{user.UserProfileId}:{household.HouseholdId}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scope}, 0))", ct);
            var now = clock.GetUtcNow();
            var session = await sessions.OrderByDescending(s => s.LastMessageAt).FirstOrDefaultAsync(ct);
            if (session is null)
            {
                session = new AssistantSession { UserProfileId = user.UserProfileId, HouseholdId = household.HouseholdId,
                    CreatedAt = now, LastMessageAt = now };
                db.AssistantSessions.Add(session);
            }
            var ids = request.Messages.Select(m => m.Id).ToArray();
            var existing = await history.Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
            foreach (var item in request.Messages)
            {
                var role = item.Role == "user" ? MessageRole.User : MessageRole.Assistant;
                var details = new Details(item.SentAt, item.ContextId, item.TransactionId, item.Undone, item.TransactionUpdatedAt);
                if (existing.TryGetValue(item.Id, out var row))
                {
                    var old = JsonSerializer.Deserialize<Details>(row.ParsedDataJson!)!;
                    if (row.Role != role || row.Content != item.Text || old.TransactionId != details.TransactionId
                        || old.SentAt != item.SentAt || old.ContextId != item.ContextId)
                        throw new ChatMessageConflictException();
                    if (old.Undone || (!item.Undone && (item.TransactionUpdatedAt is null ||
                        item.TransactionUpdatedAt <= old.TransactionUpdatedAt))) continue;
                }
                else
                {
                    row = new AssistantMessage { Id = item.Id, SessionId = session.Id, Content = item.Text,
                        Role = role, Intent = HistoryIntent };
                    db.AssistantMessages.Add(row);
                }
                // PostgreSQL timestamps have microsecond precision. Serialize writers per private chat.
                session.LastMessageAt = (now > session.LastMessageAt ? now : session.LastMessageAt).AddTicks(10);
                row.CreatedAt = session.LastMessageAt;
                row.ParsedDataJson = JsonSerializer.Serialize(details);
            }
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            { throw new ChatMessageConflictException(); }
            await transaction.CommitAsync(ct);
        }

        var after = request.After?.ToUniversalTime() ?? DateTimeOffset.UnixEpoch;
        var page = await history.AsNoTracking().Where(m => m.CreatedAt > after)
            .OrderBy(m => m.CreatedAt).Take(PageSize + 1).ToListAsync(ct);
        var messages = page.Take(PageSize).Select(row =>
        {
            var details = JsonSerializer.Deserialize<Details>(row.ParsedDataJson!)!;
            return new ChatEntry(row.Id, row.Role == MessageRole.User ? "user" : "assistant", row.Content,
                details.SentAt, details.ContextId, details.TransactionId, details.Undone, details.TransactionUpdatedAt);
        }).ToArray();

        // The transcript is never executable. Only attach real, currently visible transaction cards.
        var linkedIds = messages.Select(m => m.TransactionId).OfType<Guid>().Distinct().ToArray();
        IReadOnlyCollection<TransactionModel> cards = [];
        if (linkedIds.Length > 0)
        {
            var rows = await db.Transactions.AsNoTracking().Where(t => linkedIds.Contains(t.Id) &&
                t.HouseholdId == household.HouseholdId && t.UserProfileId == user.UserProfileId && t.DeletedAt == null)
                .ToListAsync(ct);
            cards = await mapper.MapAsync(rows, household.CurrencyCode, user.UserProfileId, ct);
        }
        return new ChatHistoryPage(messages, messages.Length > 0 ? page[messages.Length - 1].CreatedAt : request.After,
            page.Count > PageSize, cards);
    }
}
