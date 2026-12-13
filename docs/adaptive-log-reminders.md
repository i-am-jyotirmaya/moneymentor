# Adaptive expense reminders

**Draft for product and engineering review.** This proposal covers native iOS and Android. All thresholds are starting hypotheses for a pilot. No push integration, data collection, model, job or schema change is included.

## How this fits the in-app experience

[Keep users coming back with useful financial insights](keep-user-hooked-using-intelligence.md) describes what someone can learn or do when they open Spndrr. This document governs when to invite them to log. The two preferences are independent. Enabling in-app suggestions never grants permission to send a notification or learn purchase timing.

In the pilot, a quote, goal milestone, weekly review or saved question cannot schedule a push. A reminder tap goes straight to the log composer. Keep it free of suggestions until the person finishes. When the person returns to the dashboard, show at most one relevant follow-up under the in-app rules. Never count the same tap as both a successful reminder and a voluntary return.

## What the user experiences

Someone who usually buys lunch at 12:45 on workdays might appreciate a check-in at 13:05. If they already logged lunch, stay quiet. Someone who records the entire day after dinner might prefer one evening check-in. If their routine changes, the suggestions should follow it. The goal is to help people remember expenses with as few interruptions as possible.

Offer reminders after a successful log, with a dismissible explanation. The feature starts **off**. Ask for system notification permission only after the person chooses a mode. Keep the rest of Spndrr usable if they decline.

| Mode | User choice | Behavior |
| --- | --- | --- |
| Off | Default or turn off anytime | Cancel pending sends, stop learning and remove reminder data except short-lived frequency counters. |
| Fixed | Choose local time and days | One scheduled check-in on selected days, subject to quiet hours and recent activity. No habit learning. |
| Adaptive | Opt in to learning from future entries and responses | Pick a useful window on allowed days. Offer an optional fallback time while learning. Without evidence or a fallback, stay silent. |

Settings show the active device, timezone, allowed days, quiet hours, frequency limit, next planned check-in and a plain explanation. Examples include “You often log around 8 pm” and “You marked several weekday purchases around lunch.” Offer **Change time**, **Pause for a week**, **Reset learning** and **Turn off**. Reset starts a new observation period. Pause suspends both sending and learning. Never re-enable on a timer after opt-out.

Use neutral lock-screen copy such as **“Anything to log?”** and “Take a moment to catch up in Spndrr.” Never imply a purchase was detected. Keep amounts, merchants, household names and predictions off the lock screen.

| Action | Result |
| --- | --- |
| Log now | Open the existing [Assistant](../apps/native/app/(tabs)/assistant.tsx) after unlock and session checks with the log composer focused. Preserve unsent drafts. Normal validation and confirmation rules apply. |
| Later | Offer one user-requested follow-up in 30 minutes if still eligible. Show when quiet hours or the daily limit prevent it. |
| Nothing to log | End reminders for the local day. Record a timing mismatch, never a zero-value transaction. |
| Bad time | Mute this window for 14 days and offer a different time or fewer reminders. |

A notification never creates or edits a transaction. The person can answer by voice or text inside the app. No recording starts on tap.

## Which signals are trustworthy?

[Transaction](../apps/api/MoneyMentor.Domain/Entities/Transaction.cs) stores a date-only `TransactionDate`. The [financial event writer](../apps/api/MoneyMentor.Infrastructure/Transactions/PostgresFinancialEventService.cs) sets `CreatedAt` when it writes the entry. A 21:00 save of a lunch expense says when someone logged it. It gives no reliable hour for lunch. Historical rows alone cannot establish purchase times.

Keep separate estimates for each profile. Never pool household members or infer a purchase from another person's activity.

| Signal | Evidence to use | What to exclude |
| --- | --- | --- |
| Purchase time | A future optional, confirmed local purchase time or coarse window attached to a purchase. Offer “Just now”, “Earlier” with a time picker, or skip. Capture source, local date and zone with the observation. | Missing times, defaults, unconfirmed text guesses, inferred midnight, invalid offsets and out-of-range future times. Never require a time to save. |
| Logging routine | Local creation time of a voluntary log. Count a batch once per window. Backfilled entries may describe a logging session. | Automated entries, edits, replays and sessions within 60 minutes after a reminder, including those without a tap. |
| Receptiveness | Completed log, explicitly negative feedback, snooze or confirmed exposure without a response, grouped by invitation time. | Provider acceptance alone, unverified delivery and app opens without a save as positive outcomes. |

Use the authenticated actor and owner at creation. Require a match with the enrolled `UserProfile.Id`, current write access and an eligible workspace. Ignore unowned records. Resolve transaction semantics with [ResolveKind](../apps/api/MoneyMentor.Domain/Finance/TransactionFinancialImpactCalculator.cs). Include only purchases. Exclude deleted or reversed purchases, duplicates, linked corrections that would double count, auto-debits, imports, income, refunds, transfers and card repayments. A correction replaces the affected observation. Rebuild affected counts on deletion, restoration or loss of access.

Do not inspect SMS, location, bank alerts, microphone recordings, assistant text or merchant names for reminders. Neither an LLM nor a vector index is needed. A user who never supplies purchase times can still receive reminders based on their logging routine, clearly labelled as such.

## Learning and timing

Use a small per-profile table of half-hour windows in local time, initially split into weekdays and weekends. Rebuild from the last 56 enrolled days after a qualifying event, and age the evidence daily. Store the policy version with each decision so the same evidence can be replayed.

1. **Count distinct days.** For each window and day type, each eligible day contributes at most one purchase hit and one organic logging hit. Weight a day aged `d` days by `2^(-d/14)`. Use the same decay for responses. A four-week-old example carries one quarter of today's weight.
2. **Estimate recurrence.** For either signal, divide weighted hit days by weighted observed days plus two. A day is observed for purchase timing only when it contains at least one reliably timed purchase. For logging, use days with voluntary logging activity. These are relative routine scores conditional on observed days. Missing records do not establish that no purchase happened.
3. **Require support.** Require three distinct hit days across at least two weeks and recurrence of at least 0.30 for a candidate. With hits in the same window on a particular day of the week in at least four distinct weeks, blend its estimate equally with the weekday or weekend estimate. Otherwise retain the broader estimate. Do not borrow another user's history.
4. **Choose candidate times.** For supported purchase windows, propose five minutes after the window closes. For supported logging windows, propose their start. Merge candidates within 30 minutes, keeping the stronger recurrence and the later time. When a logging candidate overlaps a predicted purchase window, defer it until the purchase window closes. Keep the highest-ranked eligible candidate for today.
5. **Learn receptiveness.** For the proposed send window, estimate usefulness as `(1 + weighted successful prompts) / (2 + weighted scored prompts)`. Rank by recurrence multiplied by usefulness. Require a score of at least 0.15. Break ties in favor of the user's preferred time, then the earlier time. If there is no qualifying pattern during initial learning, use only the explicitly selected fallback. Never replace a suppressed prompt with a fallback.
6. **Refresh.** Recompute after feedback, a new purchase or log, a preference change and local midnight. Replace stale pending choices. Once a routine has been learned, declining evidence can silence it. Offer a fallback again in settings instead of escalating frequency.

### Worked example

Suppose five recent weekdays with reliable times have combined weight 4.0. Four have a purchase between 12:30 and 13:00, spanning two weeks with combined weight 3.2. Recurrence is `3.2 / (4 + 2) = 0.533`. With no response history, usefulness starts at 0.5. The resulting score of 0.267 qualifies for 13:05. A weekday log at 12:55 cancels the send. Saturday has its own evidence.

If three prompts in this window receive explicit “Nothing to log” responses with total weight 2.5, usefulness falls to `1 / 4.5 = 0.222`. With the same recurrence, the score falls to 0.119 and the window drops out. If organic logging moves to evenings, the evening window can qualify independently. A person who enters five old purchases together at 21:00 contributes one evening logging hit and no purchase-time evidence unless they confirmed the original times.

### Response attribution

- Score at most one outcome per decision. Link the reminder to the authenticated assistant session via an opaque ID. A confirmed purchase saved through that session within 60 minutes earns one success. Remove credit for an undo or deletion. Keep unrelated saves separate for evaluation and recent-log suppression.
- An explicit negative action or confirmed display with no action after 60 minutes earns one unsuccessful trial. A snooze means the original timing was inconvenient. Score a requested follow-up separately. An unavailable delivery signal stays unknown unless an action confirms exposure. Late or repeated callbacks must be idempotent.
- Keep confirmed purchase evidence distinct even when supplied during a prompted session. A “Just now” response immediately after a push can reflect prompting bias. Exclude it from the purchase model unless the person confirms an independent purchase time.
- After three consecutive scored misses (excluding requested snoozes), pause proactive adaptive sends for seven days. After a second such pause, require an in-app choice to resume. For unknown delivery, stop after four consecutive unacknowledged attempts and offer a device check on the next app visit. Never increase volume to compensate for weak signals.

## When to stay quiet

Evaluate these rules when planning and again immediately before provider handoff. Any failed check wins over the timing score.

- Require an enabled feature, selected device, current permission, active account, valid enrollment, write access and matching preference revision. Suppress during a pause or muted window. A foreground signal within five minutes or an active assistant session suppresses the push.
- Default to 21:30–08:00 quiet hours. Respect custom hours and excluded days. Drop prompts that fall into quiet hours or arrive more than 15 minutes late. Never queue a morning burst.
- Skip a proactive check-in if the person already logged a purchase in the target window or in the preceding 90 minutes. Cancel snoozes after any intervening purchase log or “Nothing to log”. Apply suppression across the user's enrolled devices and workspaces.
- Limit **adaptive** prompts to one proactive send per local day, at least 16 hours apart and at most four in a rolling seven days. Fixed mode honors the chosen days up to once daily. Lower user limits win. A single explicit snooze may bypass proactive spacing but never quiet hours, the local day boundary or the hard limit of two notifications per local day. Mode changes cannot reset counters.
- Normalize the confirmed [profile timezone](../apps/api/MoneyMentor.Application/AppUsers/UserTimeZone.cs). Store deadlines in UTC and derive day boundaries in local time. Skip a nonexistent daylight-saving time and use only the first occurrence of a repeated one. On a device-zone mismatch, suspend sends until the user confirms which zone to follow. Replan future windows without reinterpreting old observations or clearing rolling limits. Suppress when the zone is invalid.

## Proposed delivery architecture

Keep this in the existing modular monolith. One server-side schedule lets all devices share recent-log suppression and send limits. Send to one chosen installation. A separate repeating local notification would risk duplicates and stale reminders.

| Boundary | Proposed responsibility |
| --- | --- |
| Native Expo app | Explain opt-in, request permission, register or rotate the selected device token, report permission and timezone changes on resume, handle notification actions and route into the assistant. Unregister on logout or account switch. |
| API and Application | Authenticate preference, installation and feedback requests. Resolve the profile from the session. Check device ownership and decision expiry. Apply the deterministic timing rules using an injected clock. Return the next time and explanation to settings. |
| Infrastructure | Use [MoneyMentorDbContext](../apps/api/MoneyMentor.Infrastructure/Persistence/MoneyMentorDbContext.cs) for reminder records, separate from Identity. Follow the [hosted worker pattern](../apps/api/MoneyMentor.Infrastructure/Commitments/CommitmentDueWorker.cs) with a dedicated cadence. Keep provider calls behind one push adapter. |
| Provider | Evaluate Expo Push Service first for the native clients. Validate physical-device behavior, credentials, notification actions, receipt semantics, provider data handling and expiry before committing to a transport. Send generic copy and an opaque decision ID only. |

### Proposed state

| Record | Minimum contents and lifecycle |
| --- | --- |
| Preferences | Profile, mode, opt-in version and time, learning start, zone, allowed days, fallback, quiet hours, limits, pause, selected installation, revision and next evaluation time. |
| Installation | Profile, random installation ID, encrypted push token, permission state, confirmed zone and last registration. Revoke stale tokens and prevent reuse across accounts. |
| Observations | Profile, source transaction reference for removal, local day, coarse slot, provenance and signal type. Retain up to 56 days. Rebuild small aggregates from these records. |
| Decision and outbox | Opaque ID, profile, local day, proactive or snooze, candidate time, reason code, score, policy and preference revisions, expiry, lease, send state and outcome. Keep identifiable feedback up to 56 days and remove provider routing references after reconciliation. |

Maintain an index on pending evaluation or dispatch time. Recompute only due or changed profiles. Persist a pending decision with a unique key on profile, local day and send kind. Rescheduling updates the unsent decision. A completed or uncertain send consumes its slot. Use a per-profile lock for cross-day and cross-device limits. Store minimal send counters separately from learning so a reset cannot bypass caps.

1. A committed transaction change, feedback or preference update marks the profile due in the same database transaction. A worker checks due profiles every five minutes, including daily aging. Plan only the next eligible opportunity.
2. Claim a bounded batch of due records with short leases. Recheck consent, time, recent activity, eligibility and revision. Reserve the send atomically before handing it to the adapter. Do not hold a database lock over a network call.
3. For a known pre-acceptance transient failure, retry with bounded backoff inside the original 15-minute expiry. Disable invalid tokens. If a crash or timeout leaves acceptance uncertain, reconcile by provider reference when possible and otherwise skip retry. A missed reminder is preferable to a duplicate. Expire stale work after outages.
4. Recheck the signed-in profile and current permissions on every action. Stale or cross-account taps must reveal no financial data. In-flight pushes can survive cancellation, so keep payloads generic, set a short provider expiry and ignore obsolete actions.

Keep adaptive consent independent of AI consent. Turning off learning, switching to fixed or resetting removes learned history and cancels adaptive decisions. Retain only minimal recent send counters for abuse prevention until their seven-day limit expires. Turning off all reminders also removes tokens for this feature. Extend [privacy export and account deletion](../apps/api/MoneyMentor.Infrastructure/Privacy/PostgresPrivacyService.cs) to cover reminder settings, explanations and history. Exclude secrets from export. Delete all reminder data on account deletion and prevent late callbacks from recreating it.

## How to evaluate it

Measure additional days with a valid purchase logged per enrolled user-week versus an eligible control. Count the user's local save date once, exclude undone entries and include users with zero logs. A tap alone is insufficient. Track optional “Was this useful?” responses and corrections to detect unwanted or duplicate records. Logged days cannot measure all real-world purchases.

- **Replay first.** Use synthetic schedules and a controlled clock. Check sparse histories, lunch versus batch logging, changed routines, weekday versus weekend, bad times, backfills, refunds, deletes, revoked membership, and a last-minute log. Verify the worked example and that prompted saves cannot manufacture an organic routine.
- **Shadow mode.** With separate pilot consent, compute candidate times without sending. Compare the next observed confirmed purchase to predictions made using only prior data. Report coverage and the fraction of suggested windows containing a confirmed purchase. Evaluate logging windows separately. Missing observations remain unknown.
- **Small opt-in pilot.** Explain experimental scheduling to volunteers. Randomize by profile across adaptive timing, a chosen fixed time with the same frequency budget, and a silent holdout. Keep ordinary fixed reminders outside the experiment. Compare enrolled user-weeks over at least four weeks with uncertainty intervals. Report sends per additional logging day, snoozes, bad-time reports, pauses, opt-outs, delivery errors and duplicate sends.
- **Release decision.** Expand only if adaptive timing improves logging over fixed timing without increasing opt-outs or negative feedback beyond an agreed pilot tolerance. Predefine sample size and tolerance before enrollment. Any cross-profile disclosure, duplicate dispatch, post-opt-out handoff or quiet-hours handoff stops the pilot. A server kill switch must cancel queued work without affecting normal logging.
- **Operational checks.** Test two workers claiming the same job, token rotation, account switching, invalid permissions, retries after a timeout, clock changes, midnight snoozes, offline devices and repeated callbacks on physical iOS and Android devices. Emit aggregate CloudWatch counts by mode, decision reason, outcome and policy version. Never emit tokens, user IDs, financial details or individual routines as metric labels or log fields.

### Decisions for review

- Is a voluntary purchase-time confirmation worth the extra interaction, or should the first pilot learn only preferred logging times?
- Should the initial adaptive cap be four times per week, or should users select a lower limit during opt-in?
- Which provider meets the pilot's delivery, privacy and operational requirements?

Implementation requires a separate decision after this design review.
