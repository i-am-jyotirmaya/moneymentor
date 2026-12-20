# Native reminders and For you

This pilot implements the first release of the [reminder design](https://github.com/i-am-jyotirmaya/moneymentor/blob/docs/adaptive-log-reminders/docs/adaptive-log-reminders.md) and the [in-app follow-up design](https://github.com/i-am-jyotirmaya/moneymentor/blob/docs/adaptive-log-reminders/docs/keep-user-hooked-using-intelligence.md). Both server switches and both user preferences start off. Enabling the server switches only makes the controls available.

## Try it in a test environment

1. Apply the application migration before starting the updated API. Use the existing Operations command against the test database.

   ```sh
   dotnet run --project apps/api/MoneyMentor.Operations/MoneyMentor.Operations.csproj -- migrate
   ```

2. Set `Guidance__Following=true` to offer the dashboard feature. It works independently of push credentials and AI providers. Open Settings → For you, enable it and save. In the personal workspace, open this month's Dashboard and choose a category. If a review already appears, use **Why this?** to find **Follow a category**.
3. For push testing, configure an Expo project for the app identifiers in `apps/native/app.config.ts`. Configure APNs and FCM credentials in Expo. Set `EXPO_PUBLIC_EAS_PROJECT_ID` in the native build and `GOOGLE_SERVICES_JSON` to the Android Firebase configuration file path. Install dependencies with `pnpm install --frozen-lockfile` and rebuild the development client. Use a real device for the delivery checks. See [Expo push setup](https://docs.expo.dev/push-notifications/push-notifications-setup/).
4. Share and persist the API's ASP.NET Data Protection key ring across worker instances. Supply `Guidance__ExpoAccessToken` through the server secret store for a push project with access security enabled. Set `Guidance__Reminders=true` on the API instances. The worker runs every five minutes. A fixed check-in at least ten minutes ahead is a convenient first test. Confirm the device and profile zones match, leave the app, and use a test profile with no recent logs.
5. Turn either server switch off to suspend that feature. Turning the preference off inside the app clears its personal state. Reminder send counters expire after seven days. Export excludes tokens, token hashes and Expo receipt references. Deleting the profile cascades to both new tables.

## Product decisions

- The app offers reminders after saving an expense. The optional time prompt uses the recorded purchase date and a 24-hour time. Adaptive timing counts only new, eligible logs and confirmed purchase times. It defaults to four proactive reminders per rolling week. Fixed mode defaults to seven. Users can lower either limit.
- The server keeps one pending invitation per profile, with a row lock and a durable reservation before calling Expo. A timeout spends the slot. Only an explicit rate-limit rejection can release it for retry. Tickets and receipts never count as views. Unknown deliveries remain unscored.
- A tap opens the existing composer after unlock. A separate callback links a successful save to the opaque invitation and selected installation. The server rechecks the saved purchase. The app sends no recording, text, merchant or balance to the reminder provider.
- One exact category can be followed. The baseline covers the last seven closed dates if a purchase exists. Otherwise two new seven-day periods start today. The result appears after both periods close and expires 30 days later. A missing entry can be added in Assistant or corrected from the evidence list. Amounts use the ledger's signed impacts. A per-purchase change requires three distinct purchase days in each period and no ambiguous adjustments.
- The dashboard is the only proactive coaching surface. The Assistant preserves Edit and Undo. Weekly reviews, fresh personal savings milestones and existing ASK or NUDGE judgments compete for one card. English coaching and quotes are optional. Quotes are limited to reviewed contexts and INR. Learning from feedback requires a separate choice.
- The pilot excludes automatic recurring-charge classification, alternate totals for planned exceptions, multiple concurrent questions, randomized experiments and long-term return analytics. **Planned** suppresses the current interpretation without changing the judgment or ledger. Do not interpret provider counts as evidence of improved retention.

## Verification before rollout

```sh
dotnet test apps/api/MoneyMentor.Application.Tests
dotnet test apps/api/MoneyMentor.Api.IntegrationTests
pnpm --filter native typecheck
pnpm --filter native lint
pnpm --filter native test
```

Use the integration suite's isolated pgvector container or set `SPNDRR_TEST_POSTGRES` to a disposable database. The storage tests exercise two workers, a timeout, cross-account rejection, privacy export and independent opt-out.

On both mobile platforms check cold and warm notification taps, a locked device, unsent drafts, notification denial and revocation, token rotation, logout, a second account on the same device and a device zone change. Check **Later** across quiet hours and midnight, **Nothing to log**, **Bad time**, a purchase before dispatch and Undo after a prompted save. Verify the single category result after an edit, refund, restore and workspace switch. Keep delivery disabled if duplicate, post-opt-out or quiet-hours sends occur.
