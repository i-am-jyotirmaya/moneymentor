using Microsoft.EntityFrameworkCore;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;

namespace MoneyMentor.Infrastructure.Guidance;

internal sealed partial class PersonalGuidanceService
{
    private async Task<(Comparison?, Suggestion?)> FollowingAsync(AppUserContext user, FollowingState f,
        GuidanceRequest req, DateTimeOffset now, DateOnly today, string zone, CancellationToken ct)
    {
        var profile = user.UserProfileId;
        var home = user.PersonalHouseholdId;
        var currency = user.CurrencyCode;
        var action = req.Action;
        if (f.Question != null && today >= f.Question.Due.AddDays(30)) f.Question = null;
        var question = f.Question;
        if (action == "stop" && question != null && req.QuestionId == question.Id)
        {
            f.Question = null;
            return (null, null);
        }
        if (action is "preview" or "follow" && (question != null || req.CategoryId == null)) throw Stale();
        if (question != null && (question.Currency != currency || question.Zone != zone))
            throw new GuidanceException("Your currency or time zone changed. Stop this comparison and choose a new one.");

        var start = question?.Start < today.AddDays(-14) ? question.Start : today.AddDays(-14);
        var rows = await db.Transactions.AsNoTracking().Where(t => t.UserProfileId == profile && t.HouseholdId == home
            && t.TransactionDate >= start && t.TransactionDate < today && t.DeletedAt == null)
            .Select(t => new Transaction { Id = t.Id, Type = t.Type, Kind = t.Kind, ReversedKind = t.ReversedKind,
                TransactionDate = t.TransactionDate, CategoryId = t.CategoryId, Amount = t.Amount, UpdatedAt = t.UpdatedAt })
            .ToArrayAsync(ct);
        var ids = rows.Select(x => x.Id).ToArray();
        var reversed = (await db.TransactionRelations.AsNoTracking().Where(l => ids.Contains(l.RelatedTransactionId)
            && l.RelationType == TransactionRelationType.ReversalOf && db.Transactions.Any(t => t.Id == l.TransactionId
                && t.DeletedAt == null && t.HouseholdId == home && t.UserProfileId == profile))
            .Select(l => l.RelatedTransactionId).ToListAsync(ct)).ToHashSet();
        Comparison? comparison = null;
        if (question != null || action is "preview" or "follow")
        {
            var categoryId = question?.CategoryId ?? req.CategoryId;
            var name = await db.Categories.AsNoTracking().Where(c => c.Id == categoryId && c.Type == CategoryType.Expense
                && !c.IsHidden && (c.HouseholdId == null || c.HouseholdId == home))
                .Select(c => c.Name).SingleOrDefaultAsync(ct);
            if (name == null) throw new GuidanceException("This category is unavailable. Choose another category.");
            if (question == null)
            {
                var baseline = today.AddDays(-7);
                if (!rows.Any(t => t.TransactionDate >= baseline && t.CategoryId == categoryId
                    && Domain.Finance.TransactionFinancialImpactCalculator.ResolveKind(t.Type, t.Kind) == TransactionKind.Purchase))
                    baseline = today;
                question = new(Guid.NewGuid(), categoryId!.Value, baseline, zone, currency);
            }
            comparison = SpendingComparison.Build(question, name, today, rows, reversed);
            var version = $"{question.CategoryId}:{question.Start.DayNumber}:{currency}:{zone}:{comparison.Version}";
            comparison = comparison with { Version = version };
            if (action == "preview") return (comparison, null);
            if (action == "follow")
            {
                if (req.Version != version) throw Stale();
                f.Question = question;
                return (comparison, null);
            }
            if (req.QuestionId != null)
            {
                if (question.Id != req.QuestionId || version != req.Version || !comparison.Ready) throw Stale();
                switch (action)
                {
                    case "done": f.Question = null; return (null, null);
                    case "repeat" when !question.Repeated && comparison.Supported:
                        f.Question = new(Guid.NewGuid(), question.CategoryId, today.AddDays(-7), zone, currency, true);
                        return (SpendingComparison.Build(f.Question, name, today, rows, reversed), null);
                    case "missing":
                        question.Missing = question.LastResult;
                        return (comparison with { Supported = false, Difference = null }, null);
                    case "useful" or "negative":
                        if (f.Options.Learn && !f.Options.Paused) question.Feedback = action;
                        return (comparison, null);
                    default: throw Stale();
                }
            }
        }
        if (req.QuestionId != null || action is not ("dashboard" or "shown" or "hide" or "less" or "planned"
            or "done" or "useful" or "negative" or "missing" or "verify")) throw Stale();
        if (comparison != null || f.Options.Paused) return (comparison, null);

        var candidates = new List<Suggestion>();
        if (f.Options.Weekly && (int)today.DayOfWeek == f.Options.ReviewDay)
            candidates.Add(SuggestionPolicy.Weekly(today, rows, reversed, currency, now));
        if (f.Options.Goals)
        {
            var goals = await db.FinancialGoals.AsNoTracking().Where(g => g.HouseholdId == home
                && g.UserProfileId == profile && (g.GoalType == FinancialGoalType.Saving || g.GoalType == FinancialGoalType.EmergencyFund)
                && g.UpdatedAt > now.AddDays(-7) && g.UpdatedAt >= f.Since).ToListAsync(ct);
            var goalIds = goals.Select(g => g.Id).ToArray();
            var changes = await db.GoalContributions.AsNoTracking().Where(c => goalIds.Contains(c.GoalId)
                && c.UserProfileId == profile && c.CreatedAt >= f.Since && c.CreatedAt > now.AddDays(-7))
                .OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
            foreach (var goal in goals)
            {
                var seen = f.Milestones.GetValueOrDefault(goal.Id);
                if (changes.FirstOrDefault(c => c.GoalId == goal.Id) is { } change && change.CreatedAt == goal.UpdatedAt
                    && SuggestionPolicy.Milestone(goal, change, currency, 0) is { } candidate
                    && (candidate.Threshold > seen || f.History.Any(e => e.Id == candidate.Id && e.Day == today)))
                    candidates.Add(candidate);
            }
        }
        if (f.Options.Judgments)
        {
            var judgments = await db.Judgements.AsNoTracking().Where(j => j.UserProfileId == profile && j.HouseholdId == home
                && j.Scope == JudgementReportScope.Personal && j.Status == JudgementLifecycleStatus.Active
                && (j.DecisionAction == JudgmentDecisionAction.Ask || j.DecisionAction == JudgmentDecisionAction.Nudge)
                && j.CreatedAt > now.AddDays(-7) && j.ExpiresAt > now && j.DismissedAt == null && j.SupersededAt == null
                && !db.JudgementUserStates.Any(s => s.JudgementId == j.Id && s.UserProfileId == profile
                    && (s.DismissedAt != null || s.SnoozedUntil > now)))
                .OrderByDescending(j => j.CreatedAt).Take(20).ToArrayAsync(ct);
            foreach (var j in judgments)
            {
                bool ask = j.DecisionAction == JudgmentDecisionAction.Ask;
                candidates.Add(new($"judgment:{j.Id}", "judgments", ask ? "ask" : "nudge", 3, j.CreatedAt,
                    ask ? "One detail to clarify" : "A pattern to review", ask ? j.FollowUpQuestion ?? j.Title : j.Title,
                    $"An active personal judgment for {j.Period:MMM yyyy}. Open Judgments to check the evidence.",
                    j.Id.ToString()));
            }
        }
        if (currency != "INR") candidates = candidates.Select(c => c with { Quote = null }).ToList();
        var card = SuggestionPolicy.Select(f, today, now, candidates, action == "dashboard");
        if (action != "dashboard")
        {
            if (card == null || card.Id != req.CardId || card.Version != req.Version) throw Stale();
            if (action != "verify") SuggestionPolicy.Respond(f, card, action, now);
            if (action is "hide" or "less" or "planned" or "done" or "missing") card = null;
        }
        return (null, card);
    }
}
