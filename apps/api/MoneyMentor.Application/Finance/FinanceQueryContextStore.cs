namespace MoneyMentor.Application.Finance;

public interface IFinanceQueryContextStore
{
    Guid Save(Guid userId, Guid householdId, FinanceQuestionParseResult plan);
    FinanceQuestionParseResult? Get(Guid contextId, Guid userId, Guid householdId);
}

// Stores only a validated plan, never amounts, transaction rows or a conversation transcript.
// A server-generated opaque ID is bound to the authenticated user and household.
public sealed class InMemoryFinanceQueryContextStore(TimeProvider clock) : IFinanceQueryContextStore
{
    private sealed record Entry(Guid UserId, Guid HouseholdId, FinanceQuestionParseResult Plan, DateTimeOffset ExpiresAt);
    private readonly Dictionary<Guid, Entry> entries = new();
    private readonly object gate = new();
    private const int Capacity = 4096;

    public Guid Save(Guid userId, Guid householdId, FinanceQuestionParseResult plan)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                entries.Remove(key);
            if (entries.Count >= Capacity)
                entries.Remove(entries.MinBy(pair => pair.Value.ExpiresAt).Key);
            var id = Guid.NewGuid();
            entries.Add(id, new(userId, householdId, plan, now.AddMinutes(15)));
            return id;
        }
    }

    public FinanceQuestionParseResult? Get(Guid contextId, Guid userId, Guid householdId)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(contextId, out var entry)) return null;
            if (entry.ExpiresAt <= clock.GetUtcNow())
            {
                entries.Remove(contextId);
                return null;
            }
            return entry.UserId == userId && entry.HouseholdId == householdId ? entry.Plan : null;
        }
    }
}
