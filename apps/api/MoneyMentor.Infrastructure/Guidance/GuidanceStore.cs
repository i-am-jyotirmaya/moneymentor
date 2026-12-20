using Microsoft.EntityFrameworkCore;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Infrastructure.Persistence;
using System.Text.Json;

namespace MoneyMentor.Infrastructure.Guidance;

// One row is the synchronization boundary for a profile, including its single
// pending outbox slot. No pending work or credentials are shared by households.
internal sealed class GuidanceRow
{
    public Guid Profile { get; set; }
    public string Reminders { get; set; } = "{}";
    public string Following { get; set; } = "{}";
    public Guid? Installation { get; set; }
    public string? ProtectedToken { get; set; }
    public string? TokenHash { get; set; }
    public DateTimeOffset? Due { get; set; }
    public void ClearDevice() { Installation = null; ProtectedToken = TokenHash = null; }
}

internal sealed record Observation(Guid Entry, DateTimeOffset Logged, string Zone);
internal sealed class GuidanceStore(MoneyMentorDbContext db)
{
    public async Task<GuidanceRow?> Lock(Guid id, CancellationToken ct, bool create = false)
    {
        if (create)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO app.personal_guidance(profile) VALUES ({id}) ON CONFLICT DO NOTHING", ct);
        return (await db.Database.SqlQuery<GuidanceRow>($"""
            SELECT profile AS "Profile", reminders::text AS "Reminders", following::text AS "Following",
              installation AS "Installation", protected_token AS "ProtectedToken", token_hash AS "TokenHash", due AS "Due"
            FROM app.personal_guidance WHERE profile = {id} FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
    }

    public Task<List<Observation>> Observations(Guid id, CancellationToken ct) =>
        db.Database.SqlQuery<Observation>($"""
            SELECT entry AS "Entry", logged AS "Logged", zone AS "Zone" FROM app.log_observations
            WHERE profile = {id}
            """).ToListAsync(ct);

    public Task ClearObservations(Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM app.log_observations WHERE profile = {id}", ct);

    public async Task Save(GuidanceRow row, ReminderState r, FollowingState f, DateTimeOffset now, bool enabled, CancellationToken ct)
    {
        var id = row.Profile;
        f.History.RemoveAll(h => h.Reserved <= now.AddDays(-90));
        if (f.Question is { } q && ReminderPolicy.Day(now, TimeZoneInfo.FindSystemTimeZoneById(q.Zone)) >= q.Due.AddDays(30))
            f.Question = null;
        r.Counters.RemoveAll(c => c.At <= now.AddDays(-7));
        r.History.RemoveAll(h => h.Sent <= now.AddDays(r.Options.Mode == "Adaptive" ? -56 : -1));
        r.Times.RemoveAll(t => t.Day < DateOnly.FromDateTime(now.UtcDateTime).AddDays(-56));
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM app.log_observations WHERE profile = {id} AND logged <= {now.AddDays(-56)}", ct);
        foreach (var slot in r.MutedUntil.Where(m => m.Value <= now).Select(m => m.Key).ToArray()) r.MutedUntil.Remove(slot);
        var learn = enabled && r.Options.Mode == "Adaptive" && r.Blocked == null && r.Zone == r.DeviceZone
            ? r.PausedUntil ?? r.Enrolled : null;
        var due = r.Pending?.Plan.At ?? now.AddDays(1);
        if (r.Pending?.RetryAt is { } retry) due = retry;
        if (r.Options.Mode != "Off" && r.Zone != null)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(r.Zone);
            var midnight = ReminderPolicy.Instant(ReminderPolicy.Day(now, zone).AddDays(1), 0, zone);
            if (midnight < due) due = midnight.Value;
            if (r.PausedUntil > now && r.PausedUntil < due) due = r.PausedUntil.Value;
            foreach (var h in r.History)
            {
                if (h.Receipt != null && h.Sent?.AddMinutes(15) < due) due = h.Sent.Value.AddMinutes(15);
                if (h.Success == null && h.Sent?.AddHours(1) > now && h.Sent.Value.AddHours(1) < due) due = h.Sent.Value.AddHours(1);
            }
        }
        if (!f.Options.Enabled && r.Options.Mode == "Off" && r.Counters.Count == 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM app.personal_guidance WHERE profile = {id}", ct);
            // With no remaining state the next opt-in starts at revision zero.
            r.Revision = f.Revision = 0;
            return;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE app.personal_guidance SET reminders = CAST({JsonSerializer.Serialize(r)} AS jsonb),
            following = CAST({JsonSerializer.Serialize(f)} AS jsonb), installation = {row.Installation},
            protected_token = {row.ProtectedToken}, token_hash = {row.TokenHash}, zone = {r.Zone},
            learn_from = {learn}, due = {due} WHERE profile = {id}
            """, ct);
    }

    public static async Task<object?> Export(MoneyMentorDbContext db, Guid id, CancellationToken ct)
    {
        var data = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object('reminders', reminders, 'following', following)::text AS "Value"
            FROM app.personal_guidance WHERE profile = {id}
            """).SingleOrDefaultAsync(ct);
        if (data == null) return null;
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(data)!;
        var reminders = state["reminders"].Deserialize<ReminderState>()!;
        foreach (var h in reminders.History) h.Receipt = null;
        return new { reminders, following = state["following"], observations = await new GuidanceStore(db).Observations(id, ct) };
    }
}
