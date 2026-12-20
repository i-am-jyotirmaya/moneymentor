using System.Security.Cryptography;
using System.Text;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Domain.Finance;

namespace MoneyMentor.Application.Guidance;

public record InsightOptions(bool Enabled = false, string Style = "numbers", bool Learn = false,
    int ReviewDay = 0, bool Goals = true, bool Judgments = true, bool Weekly = true, bool Paused = false)
{
    public bool Valid => Style is "numbers" or "tips" or "quotes" && ReviewDay is >= 0 and <= 6;
}
public record Question(Guid Id, Guid CategoryId, DateOnly Start, string Zone, string Currency, bool Repeated = false)
{
    public DateOnly Due => Start.AddDays(14);
    public string? LastResult { get; set; }
    public bool Revised { get; set; }
    public string? Missing { get; set; }
    public string? Feedback { get; set; }
}
public record Evidence(Guid Id, DateOnly Date, string Kind, decimal Amount, DateTimeOffset UpdatedAt);
public record Period(DateOnly From, DateOnly Through, decimal Net, int Count, int Days, decimal? Average, Evidence[] Entries);
public record Comparison(Question Question, string Category, Period Before, Period After, string Version,
    bool Ready, bool Supported, decimal? Difference);

public static class SpendingComparison
{
    public static Period Week(IEnumerable<Transaction> records, DateOnly from, ISet<Guid> reversed)
    {
        var entries = records.Where(x => x.DeletedAt == null && x.TransactionDate >= from && x.TransactionDate < from.AddDays(7))
            .DistinctBy(x => x.Id)
            .Select(x => new Evidence(x.Id, x.TransactionDate,
                TransactionFinancialImpactCalculator.ResolveKind(x.Type, x.Kind).ToString(),
                TransactionFinancialImpactCalculator.Calculate(x).Spending, x.UpdatedAt))
            .Where(e => e.Amount != 0).OrderBy(e => e.Date).ThenBy(e => e.Id).ToArray();
        var purchases = entries.Where(e => e.Kind == "Purchase" && !reversed.Contains(e.Id)).ToArray();
        var net = entries.Sum(e => e.Amount);
        return new(from, from.AddDays(6), net, purchases.Length, purchases.Select(e => e.Date).Distinct().Count(),
            purchases.Length > 0 && entries.Length == purchases.Length ? Math.Round(net / purchases.Length, 2) : null, entries);
    }

    public static string Version(IEnumerable<Evidence> entries) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('|', entries.Select(e => FormattableString.Invariant(
            $"{e.Id}:{e.UpdatedAt.UtcTicks}:{e.Date.DayNumber}:{e.Kind}:{e.Amount}"))))));

    public static Comparison Build(Question q, string name, DateOnly today, Transaction[] records, ISet<Guid> reversed)
    {
        var matching = records.Where(x => x.CategoryId == q.CategoryId);
        var before = Week(matching, q.Start, reversed);
        var after = Week(matching, q.Start.AddDays(7), reversed);
        var version = Version(before.Entries.Concat(after.Entries)) + $"-{before.Count}-{after.Count}";
        var ready = today >= q.Due;
        var supported = ready && q.Missing != version && before.Days >= 3 && after.Days >= 3;
        if (ready && q.LastResult != null && version != q.LastResult) q.Revised = true;
        if (ready) q.LastResult = version;
        return new(q, name, before, after, version, ready, supported, supported ? after.Average - before.Average : null);
    }
}

public sealed record Suggestion(string Id, string Topic, string Format, int Priority, DateTimeOffset Freshness,
    string Title, string Fact, string Why, string Version, string? Tip = null, string? Quote = null,
    Period? Before = null, Period? After = null, Guid? Goal = null, int? Threshold = null);

public sealed class Exposure(string id, string topic, string format, DateOnly day, DateTimeOffset reserved)
{
    public string Id { get; init; } = id;
    public string Topic { get; init; } = topic;
    public string Format { get; init; } = format;
    public DateOnly Day { get; init; } = day;
    public DateTimeOffset Reserved { get; init; } = reserved;
    public DateTimeOffset? Shown { get; set; }
    public DateTimeOffset? MutedUntil { get; set; }
    public bool Hidden { get; set; }
    public bool Answered { get; set; }
    public bool? Useful { get; set; }
    public DateTimeOffset? Rated { get; set; }
    public string? QuoteId { get; set; }
}

public sealed class FollowingState
{
    public InsightOptions Options { get; set; } = new();
    public DateTimeOffset? Since { get; set; }
    public int Revision { get; set; }
    public Question? Question { get; set; }
    public DateTimeOffset? LastActive { get; set; }
    public bool SessionUsed { get; set; }
    public DateTimeOffset? Resumed { get; set; }
    public List<Exposure> History { get; set; } = [];
    public Dictionary<Guid, int> Milestones { get; set; } = [];

    public void ResetLearning()
    {
        foreach (var e in History) { e.Useful = null; e.Rated = null; }
        if (Question != null) Question.Feedback = null;
    }
}

public static class SuggestionPolicy
{
    // Original Spndrr English copy v1. No generic or sensitive-context fallback.
    private static readonly DateOnly CopyExpiry = new(2027, 12, 31);
    public static double Usefulness(IEnumerable<Exposure> outcomes, DateTimeOffset now)
    {
        double positive = 1, total = 2;
        foreach (var e in outcomes.Where(e => e.Rated != null && e.Useful != null))
        {
            var weight = Math.Pow(2, -(now - e.Rated!.Value).TotalDays / 28);
            if (e.Useful == true) positive += weight;
            total += weight;
        }
        return positive / total;
    }

    public static Suggestion? Select(FollowingState state, DateOnly today, DateTimeOffset now,
        IEnumerable<Suggestion> candidates, bool reserve)
    {
        var o = state.Options;
        if (!o.Enabled || o.Paused || state.Question?.Due <= today) return null;
        var history = state.History;
        var shown = history.Where(h => h.Shown != null).OrderByDescending(h => h.Shown).ToArray();
        if (state.LastActive <= now.AddMinutes(-30)) state.SessionUsed = false;
        state.LastActive = now;
        var todayCard = history.FirstOrDefault(h => h.Day == today);
        if (todayCard?.Hidden == true) return null;
        var unanswered = shown.Where(h => h.Shown <= now.AddDays(-7) && (state.Resumed == null || h.Shown > state.Resumed))
            .TakeWhile(h => !h.Answered).Count();
        if (unanswered >= 6) { state.Options = o with { Paused = true }; state.Revision++; return null; }
        if (todayCard == null && (state.SessionUsed || shown.Count(h => h.Shown > now.AddDays(-7)) >= (unanswered >= 3 ? 1 : 3)))
            return null;
        bool Allowed(Suggestion c)
        {
            if (todayCard != null) return todayCard.Id == c.Id;
            if (!reserve || history.Any(h => h.Id == c.Id || h.Topic == c.Topic
                && (h.MutedUntil > now || h.Shown > now.AddDays(-7)))) return false;
            var negatives = history.Where(h => h.Format == c.Format && h.Useful == false)
                .OrderByDescending(h => h.Rated).ToArray();
            return !o.Learn || !negatives.Zip(negatives.Skip(1)).Any(pair =>
                pair.First.Rated > now.AddDays(-30) && pair.Second.Rated >= pair.First.Rated?.AddDays(-28));
        }
        var winner = candidates.Where(Allowed).OrderBy(c => c.Priority)
            .ThenByDescending(c => o.Learn ? Usefulness(history.Where(h => h.Topic == c.Topic && h.Format == c.Format), now) : .5)
            .ThenByDescending(c => c.Freshness).ThenBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
        if (winner == null) return null;
        if (todayCard == null)
        {
            todayCard = new(winner.Id, winner.Topic, winner.Format, today, now);
            history.Add(todayCard);
            if (o.Style == "quotes" && today <= CopyExpiry && winner.Quote != null && winner.Tip != null
                && !shown.Any(h => h.QuoteId != null && (h.Shown > now.AddDays(-7) || h.QuoteId == winner.Format)))
                todayCard.QuoteId = winner.Format;
        }
        return winner with { Quote = o.Style == "quotes" && todayCard.QuoteId != null && today <= CopyExpiry ? winner.Quote : null,
            Tip = o.Style == "numbers" ? null : winner.Tip };
    }

    public static void Respond(FollowingState state, Suggestion card, string action, DateTimeOffset now)
    {
        var row = state.History.Single(h => h.Id == card.Id);
        row.Shown ??= now;
        state.SessionUsed = true;
        if (card.Goal is Guid goal && card.Threshold is int level)
            state.Milestones[goal] = Math.Max(state.Milestones.GetValueOrDefault(goal), level);
        if (action == "shown" || action == "done" && card.Topic != "weekly") return;
        row.Answered = true;
        if (action is "hide" or "less" or "done" or "planned" or "missing") row.Hidden = true;
        if (action == "less") row.MutedUntil = now.AddDays(30);
        if (state.Options.Learn && (action is "useful" or "negative" || action == "done" && row.Useful == null))
        {
            row.Useful = action != "negative";
            row.Rated = now;
        }
    }

    public static Suggestion? Milestone(FinancialGoal goal, GoalContribution change, string currency, int seen)
    {
        if (goal.TargetAmount <= 0 || change.Amount <= 0 || goal.Status is not (FinancialGoalStatus.Active or FinancialGoalStatus.Completed))
            return null;
        var level = new[] { 100, 75, 50, 25 }.FirstOrDefault(n => goal.CurrentAmount >= goal.TargetAmount * n / 100);
        if (level <= seen || goal.CurrentAmount - change.Amount >= goal.TargetAmount * level / 100) return null;
        return new($"goal:{goal.Id}:{level}", "goals", "milestone", 2, change.CreatedAt,
            $"{goal.Name} reached {level}%", $"{currency} {goal.CurrentAmount:N2} of {goal.TargetAmount:N2}",
            "Your latest contribution crossed this milestone. Progress uses the recorded balance and target.",
            $"{goal.UpdatedAt.UtcTicks}-{change.Id}", "Review your contributions in Planning.",
            level == 50 ? "Halfway is a good place to look back." : null, Goal: goal.Id, Threshold: level);
    }

    public static Suggestion Weekly(DateOnly today, Transaction[] rows, HashSet<Guid> reversed, string currency, DateTimeOffset now)
    {
        var before = SpendingComparison.Week(rows, today.AddDays(-14), reversed);
        var after = SpendingComparison.Week(rows, today.AddDays(-7), reversed);
        var supported = before.Days >= 3 && after.Days >= 3;
        var simple = supported && before.Average != null && after.Average != null && after.Net > 0;
        return new($"week:{today:yyyy-MM-dd}", "weekly", "review", 2, now.AddDays(-1),
            "Your weekly review", supported ? $"Logged spending went from {currency} {before.Net:N2} to {currency} {after.Net:N2}."
                : "Check what’s included. There aren’t enough recorded days for a comparison.",
            "You chose this review day. These two complete weeks include only your personal entries, net of adjustments.",
            SpendingComparison.Version(before.Entries.Concat(after.Entries)),
            simple ? "Compare purchase counts and averages to see what changed." : null,
            simple ? "Count the occasions as well as the rupees." : null, before, after);
    }
}
