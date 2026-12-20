namespace MoneyMentor.Application.Guidance;

public sealed record ReminderOptions(string Mode = "Off", int[]? Days = null, int? Minute = null,
    int QuietStart = 1290, int QuietEnd = 480, int WeeklyLimit = 4)
{
    public bool Valid => Mode == "Off" || (Mode is "Fixed" or "Adaptive"
        && Days is { Length: > 0 and <= 7 } && Days.All(d => d is >= 0 and <= 6)
        && (Minute is >= 0 and < 1440 || Mode == "Adaptive" && Minute is null)
        && QuietStart is >= 0 and < 1440 && QuietEnd is >= 0 and < 1440 && QuietStart != QuietEnd
        && WeeklyLimit >= 1 && WeeklyLimit <= (Mode == "Fixed" ? 7 : 4));

    public bool Allows(DateOnly day, int minute) => Days?.Contains((int)day.DayOfWeek) == true
        && minute is >= 0 and < 1440 && (QuietStart > QuietEnd
            ? minute >= QuietEnd && minute < QuietStart : minute < QuietStart || minute >= QuietEnd);
}

public record Signal(DateOnly Day, int Slot, bool Purchase);
public record ConfirmedTime(Guid TransactionId, DateOnly Day, int Slot, string Zone, string Source);
public record Candidate(int Minute, string Reason, double Score, int Window);
public record CheckIn(DateTimeOffset At, Candidate Choice, bool Requested = false);
public record SendCounter(DateTimeOffset At, bool Requested);
public sealed class Invitation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public int Policy { get; init; } = 1;
    public required int Revision { get; init; }
    public required CheckIn Plan { get; init; }
    public required DateOnly Day { get; init; }
    public required int Slot { get; init; }
    public DateTimeOffset? Sent { get; set; }
    public string? Action { get; set; }
    public DateTimeOffset? Opened { get; set; }
    public Guid? Saved { get; set; }
    public bool? Success { get; set; }
    public string? Receipt { get; set; }
    public int Retries { get; set; }
    public DateTimeOffset? RetryAt { get; set; }
}

public sealed class ReminderState
{
    public ReminderOptions Options { get; set; } = new();
    public int Revision { get; set; }
    public DateTimeOffset? Enrolled { get; set; }
    public string? Zone { get; set; }
    public string? DeviceZone { get; set; }
    public string? Device { get; set; }
    public DateTimeOffset? Registered { get; set; }
    public DateTimeOffset? Active { get; set; }
    public DateTimeOffset? PausedUntil { get; set; }
    public DateTimeOffset? LastBreak { get; set; }
    public string? Blocked { get; set; }
    public bool Learned { get; set; }
    public List<SendCounter> Counters { get; set; } = [];
    public List<Invitation> History { get; set; } = [];
    public Dictionary<int, DateTimeOffset> MutedUntil { get; set; } = [];
    public List<ConfirmedTime> Times { get; set; } = [];
    public Invitation? Pending { get; set; }
    public DateOnly? Finished { get; set; }

    public void Reset(DateTimeOffset now)
    {
        Pending = null;
        History.Clear();
        Times.Clear();
        Learned = false;
        LastBreak = null;
        Enrolled = now;
        Revision++;
    }

    public void Reconcile(DateTimeOffset now, HashSet<Guid> valid)
    {
        Counters.RemoveAll(c => c.At <= now.AddDays(-7));
        History.RemoveAll(h => h.Sent <= now.AddDays(Options.Mode == "Adaptive" ? -56 : -1));
        foreach (var h in History)
        {
            if (h.Saved is Guid id && !valid.Contains(id)) h.Saved = null;
            h.Success = h.Saved != null ? true : h.Action is "nothing" or "bad" or "later"
                || h.Opened != null && now >= h.Sent?.AddHours(1) ? false : null;
        }
        if (Blocked != null || PausedUntil > now) return;
        if (Options.Mode != "Adaptive") return;
        var recent = History.Where(h => LastBreak == null || h.Sent > LastBreak).Reverse().ToArray();
        if (recent.TakeWhile(h => h.Action == null && now >= h.Sent?.AddHours(1)).Count() >= 4)
            Blocked = "Check notification delivery and confirm this device.";
        else if (Options.Mode == "Adaptive" && recent.Where(h => !h.Plan.Requested && h.Success != null)
                     .TakeWhile(h => h.Success == false).Count() >= 3)
        {
            if (LastBreak != null) Blocked = "Choose Resume to restart reminders.";
            else PausedUntil = now.AddDays(7);
            LastBreak = now;
        }
    }
}

public static class ReminderPolicy
{
    public static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
    public static int Minute(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.Hour * 60 + local.Minute;
    }

    public static DateTimeOffset? Instant(DateOnly day, int minute, TimeZoneInfo zone)
    {
        if (minute is < 0 or >= 1440) return null;
        var time = day.ToDateTime(TimeOnly.MinValue).AddMinutes(minute);
        if (zone.IsInvalidTime(time)) return null;
        var offset = zone.IsAmbiguousTime(time) ? zone.GetAmbiguousTimeOffsets(time).Max() : zone.GetUtcOffset(time);
        return new DateTimeOffset(time, offset).ToUniversalTime();
    }

    private static bool Weekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    private static double Weight(DateOnly day, DateOnly today) => Math.Pow(2, (day.DayNumber - today.DayNumber) / 14d);

    public static IReadOnlyList<Candidate> Rank(DateOnly today, IEnumerable<Signal> signals,
        IEnumerable<Invitation> history, int? preferred)
    {
        var candidates = new List<Candidate>();
        foreach (var group in signals.Where(s => s.Day <= today && s.Day > today.AddDays(-56)
                     && Weekend(s.Day) == Weekend(today)).Distinct().GroupBy(s => s.Purchase))
        {
            double Sum(IEnumerable<DateOnly> days) => days.Sum(d => Weight(d, today));
            var observed = group.Select(s => s.Day).Distinct().ToArray();
            foreach (var window in group.GroupBy(s => s.Slot))
            {
                var hits = window.Select(s => s.Day).ToArray();
                if (hits.Length < 3 || hits.Select(d => d.DayNumber / 7).Distinct().Count() < 2) continue;
                var recurrence = Sum(hits) / (2 + Sum(observed));
                var same = hits.Where(d => d.DayOfWeek == today.DayOfWeek).ToArray();
                if (same.Length >= 4)
                    recurrence = (recurrence + Sum(same) / (2 + Sum(observed.Where(d => d.DayOfWeek == today.DayOfWeek)))) / 2;
                if (recurrence < .30) continue;
                var start = 30 * window.Key;
                candidates.Add(new(start + (group.Key ? 35 : 0), group.Key ? "purchase" : "logging", recurrence, start));
            }
        }
        // Defer logging candidates that coincide with the purchase itself.
        var purchases = candidates.Where(c => c.Reason == "purchase").ToArray();
        for (var i = 0; i < candidates.Count; i++)
        {
            var logging = candidates[i];
            if (logging.Reason == "logging" && purchases.Any(p => p.Window == logging.Window))
                candidates[i] = logging with { Minute = logging.Window + 30 };
        }
        var merged = new List<Candidate>();
        foreach (var item in candidates.OrderBy(c => c.Minute))
        {
            var current = item;
            if (merged.LastOrDefault() is { } last && (item.Minute - last.Minute <= 30 || last.Window == item.Window))
            {
                merged.RemoveAt(merged.Count - 1);
                current = (last.Score > item.Score ? last : item) with { Minute = item.Minute, Window = Math.Min(last.Window, item.Window) };
            }
            merged.Add(current);
        }
        return merged.Select(c =>
        {
            var trials = history.Where(h => h.Slot == c.Minute / 30 && Weekend(h.Day) == Weekend(today) && h.Success != null).ToArray();
            var usefulness = (1 + trials.Where(h => h.Success == true).Sum(h => Weight(h.Day, today))) /
                (2 + trials.Sum(h => Weight(h.Day, today)));
            return c with { Score = c.Score * usefulness };
        }).OrderByDescending(c => c.Score).ThenBy(c => Math.Abs(c.Minute - (preferred ?? 0))).ThenBy(c => c.Minute).ToArray();
    }

    public static bool Eligible(ReminderState state, CheckIn plan, DateTimeOffset now, TimeZoneInfo zone,
        DateTimeOffset? latestLog)
    {
        var at = plan.At;
        var day = Day(at, zone);
        var o = state.Options;
        var minute = Minute(at, zone);
        var actual = now > at ? now : at;
        if (o.Mode == "Off" || !o.Valid || state.Blocked != null || state.PausedUntil > actual
            || at.AddMinutes(15) < now || Day(actual, zone) != day || !o.Allows(day, minute)
            || !o.Allows(day, Minute(actual, zone)) || state.Finished == day
            || state.Active > actual.AddMinutes(-5) || latestLog >= at.AddMinutes(-90)
            || state.MutedUntil.GetValueOrDefault(minute / 30) > at) return false;
        if (!plan.Requested && latestLog != null && Day(latestLog.Value, zone) == day
            && Minute(latestLog.Value, zone) / 30 == plan.Choice.Window / 30) return false;
        var daily = state.Counters.Where(c => Day(c.At, zone) == day).ToArray();
        if (daily.Length >= 2) return false;
        if (plan.Requested) return daily.Length == 1 && !daily[0].Requested && !(latestLog > daily[0].At);
        return daily.Length == 0 && state.Counters.Count(c => !c.Requested && c.At > at.AddDays(-7)) < o.WeeklyLimit
            && (o.Mode != "Adaptive" || !state.Counters.Any(c => c.At > at.AddHours(-16)));
    }

    public static CheckIn? Next(ReminderState state, IReadOnlyList<Signal> signals, DateTimeOffset now,
        TimeZoneInfo zone, DateTimeOffset? latestLog)
    {
        var today = Day(now, zone);
        var o = state.Options;
        if (o.Mode == "Off" || state.Blocked != null || state.PausedUntil > now) return null;
        if (state.Pending?.Plan is { Requested: true } later && Eligible(state, later, now, zone, latestLog)) return later;
        for (int offset = 0; offset <= 7; offset++)
        {
            var day = today.AddDays(offset);
            if (o.Days?.Contains((int)day.DayOfWeek) != true) continue;
            IReadOnlyList<Candidate> choices = o.Mode == "Fixed" ? [] : Rank(day, signals, state.History, o.Minute);
            if (choices.Count != 0 && offset == 0) state.Learned = true;
            if (choices.Count == 0 && !state.Learned && o.Minute is int fixedTime)
                choices = [new(fixedTime, o.Mode == "Fixed" ? "fixed" : "fallback", 1, fixedTime)];
            foreach (var c in choices.Where(c => c.Score >= .15))
            {
                if (Instant(day, c.Minute, zone) is not { } at || at < state.Enrolled) continue;
                var plan = new CheckIn(at, c);
                if (Eligible(state, plan, now, zone, latestLog)) return plan;
            }
        }
        return null;
    }
}
