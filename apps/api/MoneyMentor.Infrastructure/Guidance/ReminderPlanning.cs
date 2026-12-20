using Microsoft.EntityFrameworkCore;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Domain.Enums;


namespace MoneyMentor.Infrastructure.Guidance;

internal sealed partial class PersonalGuidanceService
{
    private IQueryable<Domain.Entities.Transaction> Purchases(Guid id) =>
        db.Transactions.AsNoTracking().Where(t => t.UserProfileId == id && t.DeletedAt == null
            && (t.Kind == TransactionKind.Purchase || t.Kind == null && t.Type == TransactionType.Expense)
            && t.InputMode != InputMode.System && t.PaymentChannel != PaymentChannel.AutoDebit && t.ExternalReference == null
            && db.HouseholdMembers.Any(m => m.HouseholdId == t.HouseholdId && m.UserProfileId == id
                && m.Status == HouseholdMemberStatus.Active && m.Role != HouseholdRole.Viewer)
            && !db.TransactionRelations.Any(l => l.RelatedTransactionId == t.Id
                && (l.RelationType == TransactionRelationType.ReversalOf || l.RelationType == TransactionRelationType.CorrectionOf)
                && db.Transactions.Any(a => a.Id == l.TransactionId && a.DeletedAt == null)));

    private async Task<string?> RespondAsync(Guid id, ReminderState r, GuidanceRequest req, DateTimeOffset now, CancellationToken ct)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(r.Zone!);
        var day = ReminderPolicy.Day(now, zone);
        if (req.Action is "earlier" or "now")
        {
            var entry = await Purchases(id).Where(t => t.Id == req.TransactionId)
                .Select(t => new { t.Id, t.TransactionDate, t.CreatedAt }).SingleOrDefaultAsync(ct);
            if (r.Options.Mode != "Adaptive" || entry == null || entry.CreatedAt < r.Enrolled || entry.CreatedAt < now.AddHours(-1) ||
                !await db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM app.log_observations WHERE profile={id} AND entry={entry.Id}) AS \"Value\"").SingleAsync(ct))
                throw Stale();
            var minute = req.Action == "now" ? ReminderPolicy.Minute(now, zone) : req.Minute ?? -1;
            if (req.Action == "now" && (entry.TransactionDate != day || r.Counters.Any(c => c.At >= entry.CreatedAt.AddHours(-1))))
                throw new GuidanceException("Confirm an independent time for the purchase date instead.");
            var instant = req.Action == "now" ? now : ReminderPolicy.Instant(entry.TransactionDate, minute, zone);
            if (instant == null || instant > now || instant < r.Enrolled || instant < now.AddDays(-56))
                throw new GuidanceException("Choose a valid past time within the observation period.");
            r.Times.RemoveAll(t => t.TransactionId == entry.Id);
            r.Times.Add(new(entry.Id, entry.TransactionDate, minute / 30, zone.Id, req.Action));
            return "Time recorded.";
        }
        var h = r.History.SingleOrDefault(h => h.Id == req.InvitationId && h.Revision == r.Revision);
        if (h?.Sent is not { } sent || sent < now.AddHours(-1) || h.Day != day) throw Stale();
        if (req.Action == "saved")
        {
            if (h.Action != "log" || h.Opened == null) throw Stale();
            if (h.Saved == null && r.Options.Mode == "Adaptive" && await Purchases(id).AnyAsync(
                t => t.Id == req.TransactionId && t.CreatedAt >= h.Opened && t.CreatedAt <= sent.AddHours(1)
                    && t.UpdatedByUserProfileId == id, ct)) h.Saved = req.TransactionId;
            return null;
        }
        if (h.Action != null)
        {
            if (req.Action != h.Action) throw Stale();
            return "Already handled.";
        }
        h.Action = req.Action;
        h.Opened = now;
        r.Pending = null;
        if (req.Action == "nothing") r.Finished = day;
        if (req.Action == "bad")
        {
            r.MutedUntil[h.Slot] = now.AddDays(14);
            return "This time is muted for 14 days. You can change the time or limit in Settings.";
        }
        if (req.Action == "later")
        {
            var at = now.AddMinutes(30);
            var minute = ReminderPolicy.Minute(at, zone);
            var plan = new CheckIn(at, new(minute, "later", 1, minute), true);
            var latest = await Purchases(id).MaxAsync(t => (DateTimeOffset?)t.CreatedAt, ct);
            if (ReminderPolicy.Day(at, zone) != day || !ReminderPolicy.Eligible(r, plan, now, zone, latest))
                return "No follow-up today because of quiet hours, recent activity or your daily limit.";
            r.Pending = new() { Plan = plan, Day = day, Revision = r.Revision, Slot = minute / 30 };
            return "We’ll check again in 30 minutes if you haven’t logged.";
        }
        return null;
    }

    private async Task PlanAsync(Guid id, ReminderState r, DateTimeOffset now, CancellationToken ct)
    {
        var pending = r.Pending;
        if (r.PausedUntil <= now) r.PausedUntil = null;
        if (r.Registered < now.AddDays(-30)) r.Blocked = "Confirm this device to resume reminders.";
        var profile = await db.UserProfiles.AsNoTracking().Where(p => p.Id == id).Select(p => p.TimeZone).SingleOrDefaultAsync(ct);
        if (!PushEnabled || !UserTimeZone.TryNormalize(profile, out var normalized) || r.Zone != normalized
            || r.DeviceZone != normalized || r.Registered == null || r.Registered < now.AddDays(-30)
            || r.Blocked != null || r.PausedUntil > now || !await db.HouseholdMembers.AnyAsync(m => m.UserProfileId == id
                && m.Status == HouseholdMemberStatus.Active && m.Role != HouseholdRole.Viewer
                && db.Households.Any(h => h.Id == m.HouseholdId && h.Kind == HouseholdKind.Personal), ct))
        {
            r.Pending = null;
            return;
        }
        var zone = TimeZoneInfo.FindSystemTimeZoneById(normalized);
        var adaptive = r.Options.Mode == "Adaptive";
        var valid = await Purchases(id).Where(t => t.CreatedAt > now.AddDays(adaptive ? -56 : -1))
            .Select(t => new { t.Id, t.CreatedAt, t.TransactionDate }).ToDictionaryAsync(t => t.Id, ct);
        r.Reconcile(now, valid.Keys.ToHashSet());
        var signals = new List<Signal>();
        if (adaptive)
        {
            foreach (var o in await store.Observations(id, ct))
            {
                if (!valid.ContainsKey(o.Entry) || o.Logged < r.Enrolled || o.Logged > now ||
                    r.History.Any(h => h.Sent <= o.Logged && h.Sent >= o.Logged.AddHours(-1))
                    || r.Counters.Any(c => c.At <= o.Logged && c.At >= o.Logged.AddHours(-1))) continue;
                var original = TimeZoneInfo.FindSystemTimeZoneById(o.Zone);
                signals.Add(new(ReminderPolicy.Day(o.Logged, original), ReminderPolicy.Minute(o.Logged, original) / 30, false));
            }
            signals.AddRange(r.Times.Where(t => valid.TryGetValue(t.TransactionId, out var e) && e.TransactionDate == t.Day)
                .Select(t => new Signal(t.Day, t.Slot, true)));
        }
        var latest = valid.Values.Max(t => (DateTimeOffset?)t.CreatedAt);
        var next = ReminderPolicy.Next(r, signals, now, zone, latest);
        if (next == null) { r.Pending = null; return; }
        var day = ReminderPolicy.Day(next.At, zone);
        if (pending?.Plan != next || pending.Revision != r.Revision)
            r.Pending = new() { Plan = next, Revision = r.Revision, Day = day, Slot = next.Choice.Minute / 30 };
    }
}
