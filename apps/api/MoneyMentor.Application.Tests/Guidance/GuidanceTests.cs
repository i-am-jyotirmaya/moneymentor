using MoneyMentor.Application.Guidance;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using Xunit;

namespace MoneyMentor.Application.Tests.Guidance;

public sealed class GuidanceTests
{
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    private static ReminderState Adaptive() => new() { Options = new("Adaptive", [1, 2, 3, 4, 5]), Enrolled = Now.AddDays(-40) };
    private static Signal[] Lunch() => [.. new[] { 3, 4, 7, 10 }.Select(d => new Signal(Monday.AddDays(-d), 25, true))];

    [Fact]
    public void Learning_requires_distinct_days_across_weeks_and_never_borrows_weekdays()
    {
        Assert.Empty(ReminderPolicy.Rank(Monday, Enumerable.Repeat(Lunch()[0], 12), [], null));
        Assert.Empty(ReminderPolicy.Rank(Monday, Lunch()[..3], [], null));
        Assert.Empty(ReminderPolicy.Rank(Monday.AddDays(5), Lunch(), [], null));
        var lunch = Assert.Single(ReminderPolicy.Rank(Monday, Lunch(), [], null));
        Assert.Equal(785, lunch.Minute);
        var batch = Assert.Single(ReminderPolicy.Rank(Monday, Lunch().Select(x => x with { Slot = 40, Purchase = false }), [], null));
        Assert.Equal(1200, batch.Minute);
        Assert.Equal("logging", batch.Reason);
    }

    [Fact]
    public void Late_log_drops_lunch_without_using_fallback()
    {
        var state = Adaptive();
        state.Options = state.Options with { Minute = 1200 };
        Assert.Equal(785, ReminderPolicy.Next(state, Lunch(), Now, Zone, null)!.Choice.Minute);
        var next = ReminderPolicy.Next(state, Lunch(), Now.AddMinutes(65), Zone, Now.AddMinutes(55));
        Assert.True(next == null || next.At.Date > Now.Date);
        Assert.Null(ReminderPolicy.Next(state, [], Now, Zone, null));
    }

    [Fact]
    public void Dst_gap_is_skipped_and_fold_uses_first_instant()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.Null(ReminderPolicy.Instant(new(2026, 3, 8), 150, eastern));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), ReminderPolicy.Instant(new(2026, 11, 1), 90, eastern));
    }

    [Fact]
    public void Reset_keeps_limits_and_snooze_cannot_cross_midnight_or_bypass_quiet_hours()
    {
        var r = Adaptive();
        r.Counters.Add(new(Now, false));
        r.Reset(Now);
        var plan = new CheckIn(Now.AddMinutes(30), new(750, "later", 1, 750));
        Assert.False(ReminderPolicy.Eligible(r, plan, Now, Zone, null));
        Assert.True(ReminderPolicy.Eligible(r, plan with { Requested = true }, Now, Zone, null));
        Assert.False(ReminderPolicy.Eligible(r, plan with { Requested = true }, Now, Zone, Now.AddMinutes(2)));
        Assert.False(ReminderPolicy.Eligible(r, plan with { Requested = true, At = Now.AddHours(10) }, Now, Zone, null));
        Assert.False(ReminderPolicy.Eligible(r, plan with { Requested = true, At = Now.AddDays(1) }, Now, Zone, null));
        r.Counters.Add(new(Now.AddMinutes(30), true));
        Assert.False(ReminderPolicy.Eligible(r, plan with { Requested = true }, Now, Zone, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unknown_delivery_is_not_a_miss_and_undo_revokes_credit(bool exposed)
    {
        var r = Adaptive();
        for (var d = 4; d > 0; d--)
            r.History.Add(new() { Revision = 1, Plan = new(Now.AddDays(-d), new(720, "logging", 1, 720)), Day = Monday.AddDays(-d),
                Sent = Now.AddDays(-d), Slot = 24, Action = exposed ? "log" : null, Opened = exposed ? Now.AddDays(-d) : null });
        var saved = Guid.NewGuid();
        if (exposed) r.History.Last().Saved = saved;
        r.Reconcile(Now, [saved]);
        if (exposed)
        {
            Assert.True(r.History.Last().Success);
            r.Reconcile(Now, []);
            Assert.False(r.History.Last().Success);
            Assert.Equal(Now.AddDays(7), r.PausedUntil);
        }
        else
        {
            Assert.All(r.History, h => Assert.Null(h.Success));
            Assert.NotNull(r.Blocked);
            Assert.Null(r.PausedUntil);
        }
    }

    [Fact]
    public void Comparison_recomputes_net_without_turning_adjustments_into_orders()
    {
        var q = new Question(Guid.NewGuid(), Guid.NewGuid(), Monday.AddDays(-14), "Asia/Kolkata", "INR");
        var purchases = Enumerable.Range(0, 10).Select(i => new Transaction { CategoryId = q.CategoryId,
            Kind = TransactionKind.Purchase, TransactionDate = q.Start.AddDays(i < 5 ? i : i + 2), Amount = i < 5 ? 250 : 210 }).ToArray();
        Comparison Build(params Transaction[] extra) => SpendingComparison.Build(q, "Food", Monday, [.. purchases, .. extra], new HashSet<Guid>());
        var result = Build();
        Assert.Equal(250m, result.Before.Average);
        Assert.Equal(210m, result.After.Average);
        Assert.Equal(-40m, result.Difference);
        Assert.False(SpendingComparison.Build(q, "Food", Monday.AddDays(-1), purchases, new HashSet<Guid>()).Supported);
        var refund = new Transaction { CategoryId = q.CategoryId, TransactionDate = Monday.AddDays(-1), Kind = TransactionKind.Refund, Amount = 50 };
        var revised = Build(refund, new Transaction { CategoryId = q.CategoryId, TransactionDate = refund.TransactionDate, Kind = TransactionKind.CreditCardPayment, Amount = 900 });
        Assert.True(q.Revised);
        Assert.Equal(1000m, revised.After.Net);
        Assert.Equal(5, revised.After.Count);
        Assert.Null(revised.Difference);
        foreach (var t in purchases.Take(3)) t.DeletedAt = Now;
        Assert.False(Build().Supported);
    }

    [Fact]
    public void Reservations_are_stable_and_explicit_feedback_replaces_inferred_outcomes()
    {
        var f = new FollowingState { Options = new(true, "quotes", true) };
        var a = SuggestionPolicy.Weekly(Monday, [], [], "INR", Now);
        var b = a with { Id = "second", Topic = "goals", Priority = 1 };
        Assert.Equal(a, SuggestionPolicy.Select(f, Monday, Now, [a], true));
        Assert.Null(f.History.Single().Shown);
        Assert.Equal(a, SuggestionPolicy.Select(f, Monday, Now, [a, b], true));
        SuggestionPolicy.Respond(f, a, "shown", Now);
        SuggestionPolicy.Respond(f, a, "negative", Now);
        SuggestionPolicy.Respond(f, a, "done", Now);
        Assert.Equal(1d / 3, SuggestionPolicy.Usefulness(f.History, Now), 5);
        Assert.Null(SuggestionPolicy.Select(f, Monday.AddDays(1), Now.AddMinutes(1), [b], true));
        f.ResetLearning();
        Assert.True(f.History.Single().Hidden);
        Assert.Equal(.5, SuggestionPolicy.Usefulness(f.History, Now));
    }

    [Fact]
    public void Goal_crossing_is_highest_only_and_correction_cannot_award_it_twice()
    {
        var goal = new FinancialGoal { TargetAmount = 30000, CurrentAmount = 15000, Name = "Trip" };
        var change = new GoalContribution { Amount = 10000 };
        Assert.Equal(50, SuggestionPolicy.Milestone(goal, change, "INR", 0)!.Threshold);
        Assert.Null(SuggestionPolicy.Milestone(goal, change, "INR", 50));
    }

    [Fact]
    public void Recent_rejections_lower_score_below_threshold_and_prevent_fallback()
    {
        var r = Adaptive();
        r.Options = r.Options with { Minute = 1190 };
        foreach (var age in new[] { 3, 4, 5 })
        {
            r.History.Add(new() { Revision = 1, Plan = new(Now.AddDays(-age), new(785, "purchase", .2, 750)),
                Day = Monday.AddDays(-age), Slot = 26, Sent = Now.AddDays(-age), Success = false });
        }
        var candidate = Assert.Single(ReminderPolicy.Rank(Monday, Lunch(), r.History, null));
        Assert.True(candidate.Score < .15);
        Assert.Null(ReminderPolicy.Next(r, Lunch(), Now, Zone, null));
    }

    [Fact]
    public void A_suppressed_candidate_never_spills_into_quiet_hours_or_a_muted_slot()
    {
        var r = Adaptive();
        var plan = new CheckIn(Now, new(720, "logging", .3, 720));
        Assert.True(ReminderPolicy.Eligible(r, plan, Now, Zone, null));
        r.MutedUntil[24] = Now.AddDays(14);
        Assert.False(ReminderPolicy.Eligible(r, plan, Now, Zone, null));
        r.MutedUntil.Clear();
        r.Active = Now.AddMinutes(-4);
        Assert.False(ReminderPolicy.Eligible(r, plan, Now, Zone, null));
        r.Active = null;
        Assert.False(ReminderPolicy.Eligible(r, plan, Now.AddMinutes(16), Zone, null));
        r.Options = r.Options with { QuietStart = 725 };
        Assert.False(ReminderPolicy.Eligible(r, plan, Now.AddMinutes(6), Zone, null));
    }

    [Fact]
    public void Learning_does_not_override_a_topic_mute_or_requested_result()
    {
        var f = new FollowingState { Options = new(true, "tips", true) };
        var card = SuggestionPolicy.Weekly(Monday, [], [], "INR", Now);
        var first = SuggestionPolicy.Select(f, Monday, Now, [card], true)!;
        SuggestionPolicy.Respond(f, first, "less", Now);
        f.ResetLearning();
        var later = card with { Id = "later" };
        Assert.Null(SuggestionPolicy.Select(f, Monday.AddDays(8), Now.AddDays(8), [later], true));
        f.Question = new(Guid.NewGuid(), Guid.NewGuid(), Monday, "Asia/Kolkata", "INR");
        Assert.Null(SuggestionPolicy.Select(f, Monday.AddDays(31), Now.AddDays(31), [later], true));
        f.Question = null;
        Assert.Equal(later, SuggestionPolicy.Select(f, Monday.AddDays(31), Now.AddDays(31), [later], true));
    }

    [Fact]
    public void Fixed_time_respects_rolling_limit_and_survives_state_roundtrip()
    {
        var state = new ReminderState { Options = new("Fixed", [1, 2, 3, 4, 5], 760, WeeklyLimit: 1) };
        state.Counters.Add(new(Now.AddDays(-1), false));
        var restored = System.Text.Json.JsonSerializer.Deserialize<ReminderState>(System.Text.Json.JsonSerializer.Serialize(state))!;
        Assert.Equal(Now.AddDays(7).AddMinutes(40), ReminderPolicy.Next(restored, [], Now, Zone, null)?.At);
    }
}
