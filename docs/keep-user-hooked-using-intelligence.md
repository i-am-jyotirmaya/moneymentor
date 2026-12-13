# Keep users coming back with useful financial insights

**Feature** `keep-user-hooked-using-intelligence` · **Status** Design proposal for native Spndrr · **Scope** Documentation only

The promise to the user is simple. **“Tell Spndrr what you want to keep an eye on. Come back to see what changed.”** Each visit should answer a question, help someone make a choice or give them credit for progress. Once that is done, let them leave.

Start with a single card called **For you** and one question a person can choose to follow. Put it below the quick actions on the current month's [Dashboard](../apps/native/app/(tabs)/dashboard.tsx). Keep logging, corrections, balances and existing reports available with suggestions turned off. The feature works with notifications disabled.

## What makes a second visit worthwhile?

### A week in the app

| Moment | What Spndrr shows | What the person can do |
| --- | --- | --- |
| Friday, after lunch | “Lunch logged. You recorded ₹1,250 for weekday lunches this week.” The confirmation and Undo remain visible. | Choose **Compare next Friday**. Check the five matching entries and confirm the category, dates and review day. |
| Monday, back on the dashboard | “Tracking weekday lunches · Review on Friday.” | Inspect the included transactions, fix a category or stop tracking. No daily task is due. |
| Friday, after logging the last lunch | “You logged ₹1,050 for five lunches this week. Last week it was ₹1,250 for five. That’s ₹40 less per lunch.” | Choose **See the difference** to inspect both weeks. Answer **Useful**, **Something’s missing** or **Done**. |
| At the end of the review | “Want to compare another week, or was this enough?” | **Repeat once** advances the dates. **Done** closes the question. No automatic renewal. |

The hook is a question the user chose. The reward is a specific answer. The next visit becomes more useful because the person selected the comparison, corrected its inputs or told Spndrr what matters. The example assumes one confirmed lunch on each weekday in both weeks. A ₹200 difference in logged spending does not establish that ₹200 reached savings.

### Different users should see different things

| Situation | Suggested copy and action | Reason to return |
| --- | --- | --- |
| First visit, little data | “What would you like to understand first?” Offer **Food**, **Getting around**, **A goal** or **Skip**. | A first summary after a full chosen period. Never present an invented baseline. |
| Someone who logs in batches | “You added six entries. Two still need a category.” **Review two** opens only those entries. | Next review uses the corrected categories. Six entries count as one session. |
| A recurring charge candidate | “You logged ₹299 at the same merchant in three consecutive months. Is this a subscription?” **Check the entries**. | If confirmed, offer to check for a matching entry next month. An absent log cannot prove a cancellation or a missed payment. |
| An active savings goal | “Your trip fund reached ₹15,000 of ₹30,000. You’re halfway there.” **See progress** opens Planning. | Show the highest newly crossed milestone once at 25%, 50%, 75% or 100%, after a verified change in the goal balance. |
| A planned exception | “You marked the birthday dinner as planned. Compare dining with and without it?” **Compare**. | Future reviews respect that context. Both views show their scope. Official totals stay unchanged. |
| A return after a gap | “Welcome back. Start with today, or review your last entry.” **Start today**. | Resume in one step. Never backfill expenses automatically or demand a catch-up session. |
| Nothing reliable changed | Show the normal dashboard. Keep any user-pinned question available. | No urgency, fabricated insight or repeated generic tip. |

These are proposed experiences. Eligibility depends on the evidence and available actions below. No account should receive every example.

## Where the hooks appear

- **After a successful log.** The [Assistant](../apps/native/app/(tabs)/assistant.tsx) can add one optional line below the confirmation when a supported category or milestone changes. Keep Undo and Edit first. Never interrupt dictation, a clarification, an error or an unsent draft. Wait for the final result of a batch.
- **On a voluntary return.** The dashboard shows a short headline, one supporting fact, the time period and one primary action. **Why this?** reveals the matching records, calculation and reason for selection. **Hide** works in one tap. Use the existing native theme, large-text layout and screen-reader labels. Do not rely on red or green to convey progress.
- **During a weekly review.** Let the person pick a review day. Show one meaningful change, a win if supported and one optional next step. End with **Done for this week**. A skipped week creates no backlog. An optional history can say “Reviewed 3 of the last 4 weeks.” Give credit for reviewing a quiet week without requiring a purchase or a transaction.
- **In context.** Open [Judgments](../apps/native/app/(tabs)/reports.tsx) for an explanation, [Transactions](../apps/native/app/(tabs)/transactions.tsx) for evidence, and [Planning](../apps/native/app/(tabs)/planning.tsx) for goals. Preserve the current household, return position and draft. If a destination is unavailable, omit the action.

**Attention limit.** Allow one new unsolicited suggestion across Assistant and Dashboard per profile per local day, up to three in a rolling seven days. A session ends after 30 minutes of inactivity. After an unsolicited card appears, suppress any other unsolicited suggestion for the rest of that session, even across midnight. Reopening, refreshing or switching devices must not reveal a new card. A user-requested result takes the card's place and remains accessible under **Following** even after the unsolicited limit is reached. Never stack a quote, an achievement and advice after one log. No infinite feed, expiring streaks, points for spending or comparisons with other users.

## Quotes and practical financial guidance

Quotes are an optional style of coaching. Ask whether the person prefers **Just numbers**, **Practical tips** or **Tips with quotes**. Default to numbers. A quote can introduce a relevant fact or action. Never use one to fill an empty dashboard or push a lock-screen message.

These original lines are proposed Spndrr copy. They need no borrowed attribution.

| When it fits | Quote | Advice or action paired with it |
| --- | --- | --- |
| Choosing a focus | “Start with one question you’d like your money to answer.” | “Pick one category to follow for a week.” |
| A recurring expense | “A small charge gets a fresh vote every month.” | “Check the last three charges. Are you still using this subscription?” |
| A planning milestone | “Halfway is a good place to look back.” | “Your trip fund is at 50%. See which contributions got you here.” Only offer the breakdown if a contribution history exists. |
| Different spending patterns | “Count the occasions as well as the rupees.” | “Was the change from more orders or larger orders?” Show counts and average order values. |
| Returning after a break | “Today is a perfectly good place to begin.” | “Log one thing you remember, or start fresh.” |

Use a reviewed library with a stable ID, language, approved contexts, excluded contexts, source, version and expiry. Localize for the chosen language and currency. Review translations before release. For an external quotation, verify the wording, source and usage rights before admitting it. No invented authors or live generation of quotations. Show at most one quote per seven days and never repeat the same line within 90 days. Suppress cheerful copy around a reported hardship, a disputed charge or a shortfall. Never infer distress from merchant names.

### A useful tip has evidence, a choice and a limit

| Evidence | Example guidance | Limit |
| --- | --- | --- |
| Two comparable periods | “You logged four orders at ₹300 each last week and six at ₹300 this week. The extra ₹600 came from two more orders. Would you like to track order count next week?” | Show both counts. If the person says the week was unusual, skip the habit suggestion. |
| A user-set category limit | “You set ₹2,000 for eating out. You’ve logged ₹1,400. That leaves ₹600 against this limit. Want to check what’s included?” | Require an explicit limit and period. This is not a bank balance or a safe spending allowance. |
| An optional planning exercise | “Your goal has ₹3,000 left and three planned contributions. Equal contributions would be ₹1,000 each. Would you like to review the plan?” | Use the actual schedule, show assumptions and require confirmation in Planning. Never infer affordability or move funds. |
| A spending choice the person valued | “You said weekend dinners matter to you. Would you rather review recurring charges?” | Offer only if the preference was explicitly saved. Never label a valued purchase as wasteful. |

Keep guidance educational and reversible. Do not suggest specific investments, credit products, tax moves, borrowing or cutting essentials. Never promise savings. Users can decline a suggestion without changing their plan. When a case requires individualized professional judgment, show the underlying records and stop there.

## How the app decides

### 1. Establish what can be trusted

Use the current profile and workspace authorization before reading or ranking candidates. Start with personal data only. Keep household-derived advice out of the pilot. Compare records in the same currency, local date boundaries and category scope. Use [financial impact rules](../apps/api/MoneyMentor.Domain/Finance/TransactionFinancialImpactCalculator.cs) for net spending, including refunds and reversals. A card repayment cannot become a second purchase. Calculate order counts from distinct qualifying purchases, with reversals and refunds explained separately. Suppress per-order claims when adjustments make the unit price ambiguous.

A saved comparison stores its filter, both date ranges, timezone, review date, evidence version and status. Preview the included entries and dates before **Follow**. If the person has no baseline, collect one closed period first and show the date the second will finish. Once due, the result stays in **Following** until completed, canceled or 30 days past due. An incomplete result can be corrected or closed without a score. **Repeat once** uses the latest closed period as the next baseline. A user can stop at any time. A weekday lunch comparison needs an explicit lunch filter or user-confirmed entries. Neither a food category nor a logging timestamp establishes that a purchase was lunch. Do not require a new free-text classifier for the first release.

Use two closed, equal-length periods for automatic category comparisons, with at least three qualifying entries on distinct days in each. These are pilot thresholds. For the Friday example, allow an early result only when the user confirms both sets are complete. Otherwise wait for the period to close. A missing day is unknown. For thin coverage offer **Check what’s included** without announcing a trend. If the baseline is zero, show counts and amounts without a percentage. Never compare a partial month with a full month.

### 2. Select one reason to return

Apply opt-in, visibility, freshness, topic mutes, timing and frequency checks first. Then use this order.

1. A due result the person requested, including an honest “I need one more detail” when the result is incomplete.
2. A fresh milestone on a chosen goal or an actionable question about a focus the person selected.
3. A supported change or recurring pattern from the existing [judgment engine](JUDGEMENT_ENGINE.md). Keep its decision intact. An ASK invites clarification, a NUDGE may offer a choice, and IGNORE or OBSERVE cannot be promoted to advice.
4. A relevant educational tip, only when enabled and linked to a current action.
5. No card.

Within a tier, prefer the user's chosen topic, then the most useful format for that person, then fresher evidence. Break remaining ties by stable candidate ID. An attached quote inherits the card's priority. A high click rate cannot promote a weaker fact. A user-requested follow-up stays accessible even when proactive suggestions are paused.

### 3. Learn what helped

When the person opts into learning, keep a small history per profile, workspace, topic and format. Re-evaluate after a completed action, explicit feedback or changed evidence. Use a 28-day half-life so older preferences gradually matter less. Explicit settings and mutes always win.

- **Useful**, finishing a chosen review or completing a suggested correction counts once as a positive outcome. **Not useful** counts once as negative. Explicit feedback supersedes any inferred result on the same card. Impressions, time spent, taps and silence are unscored.
- Estimate usefulness as `(1 + weighted positives) / (2 + weighted positives + weighted negatives)`. Start at 0.5. For example, three recent positive outcomes with combined weight 2.5 and no negatives give 0.78. Two negative outcomes with combined weight 1.8 and no positives give 0.26. Given equally relevant candidates, show the former format. Do not increase frequency.
- **Something’s missing** invalidates the comparison and opens the underlying records. **Planned** suppresses the same interpretation for that event. Neither response trains a dislike of the topic. **Hide** removes the current card. **Less like this** mutes the topic for 30 days. **Never show quotes** takes effect immediately across devices.
- Use a stable identity based on source, period and topic. A wording change cannot revive a dismissed card. Suppress the same unsolicited topic for seven days. With learning enabled, two explicit negative outcomes for a format within 28 days pause that format for 30 days. If the person never responds, limit suggestions to one per rolling seven days after three consecutive unanswered cards. After six, pause until the person re-enables them in Settings. Treat a card as unanswered after seven days without a scored response or action.

For example, someone who completes lunch comparisons, rejects two motivational tips and marks a birthday dinner as planned should see their chosen lunch result first. Pause motivational tips, retain the dinner in the ledger and leave notification frequency unchanged.

## Delivery and user control

**Separate consent.** Offer the feature as an optional dashboard setting, off until the person chooses it. Let people choose topics, presentation, weekly review day, pause, reset learning or turn it off. Offer **Learn from my feedback** as a separate, initially off control. Without it, honor explicit choices, use a fixed order, skip outcome scoring and keep only the exposure and dismissal records needed for suppression. A requested comparison can run without behavioral learning. A pause hides proactive suggestions and stops learning. Reset clears learned outcomes and preserves explicit exclusions. Turning off the feature removes its personal history and pending comparisons after clearly explaining the effect. Core logging and existing goals continue unchanged.

The [adaptive reminder proposal](adaptive-log-reminders.md) owns all notification decisions. **No new push channel or notification budget.** No quote, tip, milestone or saved comparison generates a push in the pilot. A reminder opens the composer first. Fast logging takes priority. A reminder tap cannot train a preference for motivational content. The two features can be enabled, reset or disabled independently.

**Fit the current architecture.** Keep selection in the existing Application layer. Read authorized aggregates, active judgments and [goal records](../apps/api/MoneyMentor.Domain/Entities/FinancialGoal.cs). Do not revive the retired weekly report scheduler. A weekly review is a short view over current facts. Reuse existing explanation and dismissal actions only when the user explicitly acts on the underlying judgment. Hiding a dashboard card should never dismiss a judgment by accident.

- Compute a due comparison on the next authorized read. Invalidate results when a relevant entry is added, edited, reclassified, refunded, deleted or restored. Recheck permissions, goal status, currency and evidence version before display and again before an action. Show **Updated after an edit** on a revised saved result. Do not award a milestone twice after a correction.
- Keep one decision per profile and local day for unsolicited cards. Reserve it atomically across devices. Distinguish a reserved card from one actually shown. A retry must reuse the same ID. If the data is stale, access changes, the device is offline or the selector times out, omit the card. Logging must never wait for personalization.
- Use reviewed templates and deterministic calculations in the pilot. Any later AI wording must follow existing consent gates, take bounded facts only and preserve all numbers, dates and scope. Fall back to the template if validation fails. Never let a model select private records, authorize changes or calculate money.
- Store preferences, followed questions, source references and minimal outcomes in the application data boundary. Keep outcome and deduplication history for up to 90 days. Remove closed questions after 30 days. Delete derived personal data on account deletion and include it in privacy export. Keep amounts, transaction text, merchant names and user identifiers out of analytics labels. Use aggregate counts for monitoring.

## What to ship first and how to judge it

| Stage | Proposed scope | Decision before expanding |
| --- | --- | --- |
| 1. Follow one question | One chosen category, a seven-day comparison, a dashboard result, evidence drill-down, correction, repeat once and stop. Use neutral templates. | Can users find the result, verify it and finish without a reminder? |
| 2. Personalize the response | Optional tips and quotes, weekly reviews, goal milestones, feedback, topic mutes and per-profile ordering. | Do people complete more useful follow-ups with personalization than with the same facts in a fixed order? |
| 3. Extend only proven hooks | Confirmed recurring charges, planned exceptions, additional saved questions and goal scenarios where the necessary data exists. | Does each addition improve sustained use without increasing annoyance, misleading claims or logging friction? |

**Primary outcome.** Measure the share of enrolled profiles that complete a meaningful action during days 22–28 after enrollment on a voluntary return. Count a valid log that remains after undo, a completed comparison, an accepted correction or a completed goal review. Exclude notification launches and sessions within 60 minutes of a reminder handoff. Keep inactive profiles in the denominator. Report total meaningful returns alongside voluntary returns so the attribution rule is visible.

**Pilot design.** Randomize consenting profiles once. Compare the existing experience with the one-question feature first. For the next test, among people who opt into learning, compare fixed ordering with personalized ordering at the same exposure limit. Within the group that accepts quotes, compare identical guidance with and without a quote. Stratify by reminder mode and prior activity. Keep reminder policy constant. Define sample size, minimum worthwhile improvement and acceptable guardrail changes before enrollment. Allow every cohort a full 28 days.

Track second-week return, due comparisons completed within seven days, repeat choices, explicitly useful responses and completion of a user-chosen next step. Track missed or abandoned logs, time to log, corrections, negative feedback, pauses and opt-outs alongside them. A higher open rate alone cannot justify rollout. Stop immediately for a privacy leak, unauthorized write or materially wrong financial claim. Provide a kill switch that leaves logging, goals and reminders intact.

### Acceptance cases for a future build

| Given | Expected result |
| --- | --- |
| ₹1,250 and ₹1,050 across five confirmed lunches each | Show ₹250 and ₹210 per lunch, a ₹40 difference. No claim that money was saved or transferred. |
| Friday is incomplete, then a lunch is backdated or refunded | Show coverage first. Recalculate affected amounts and suppress unsupported per-order comparisons. |
| Someone has no recorded purchases this week | Never celebrate zero spending or show a missed streak. A voluntary weekly review can still be completed. |
| A goal crosses 50%, drops below it after an edit and crosses again | Show the milestone at most once per goal and threshold. |
| A saved review, a quote and a judgment compete on two devices | One requested result wins. No extra push, duplicate exposure or automatic dismissal of the judgment. |
| The user switches households or loses access while a card is open | Clear the card and block the old action. Never reuse the previous workspace's ranking history. |
| Reminders are off, quotes are muted and no AI provider is configured | A requested comparison still works with verified numbers and plain copy. |
| The selector fails while a voice entry is being saved | The normal assistant confirmation and Undo remain available. |

Implementation, data collection and experiments require a separate decision.
