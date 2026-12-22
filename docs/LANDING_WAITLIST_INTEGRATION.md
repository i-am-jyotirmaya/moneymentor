# Landing waitlist — integration review (not activated)

## Baseline and decision

Reviewed merged [PR #63](https://github.com/i-am-jyotirmaya/moneymentor/pull/63)
(merge commit `1045b6083c1632aebe5c677d46fabbf01883f8b9`) and
`main` at `42f1549d7bbbe8e7fe5d14e71a1bba25a10514f2` (22 December 2026).
PR #63's `apps/landing/waitlist.js` deliberately intercepted submit and
displayed a preview-only message. The landing page is static (including the
CloudFront/S3 deployment described in the PR); don't add a server to the
landing site or couple the app preview to live data.

**Reuse the existing persistence and approval service, but not the existing
auth HTTP contract.** A public-facing adapter is a small transport/security
boundary, not a second registration or queue system.

| Existing main evidence | Consequence |
| --- | --- |
| `AuthEndpoints.cs` maps anonymous POST `/api/auth/access-requests`, validates `MvpAccessRequestBody`, then calls `IMvpAccessService.RequestAsync`. Native and web clients use this contract, including optional reason. | Leave this endpoint, its client behavior and its CORS unchanged. |
| `PostgresMvpAccessService.RequestAsync` trims and Identity-normalizes email, parameterizes its SQL, excludes existing users and inserts Pending with `ON CONFLICT ("NormalizedEmail") DO NOTHING`. `MvpAccessRequestConfiguration` and the existing migration enforce the unique index. | Concurrent case/space variants and requests across both entry points converge in the same auth table. No new migration, EF entity or DB context. |
| `ReviewAsync` uses an operator-only CLI, row locking, hashed seven-day tokens and approval/resend email delivery. `PostgresAuthRepository` locks and redeems the matching approved invitation in the identity transaction. | Public submission never creates users, profiles, sessions, tokens, provider calls or approval emails. An approved invitation and existing signup privacy acceptance are still required under RequestOnly. |
| Current API CORS allows approved app origins with credentials; current global limiter plus access-request policy use the client connection IP after configured forwarded headers. | Do not add marketing domains to the app's credentialed CORS list. A dedicated policy/Origin check plus the existing shared access-request quota protects both submission paths. |

## Transport and persistence

```text
Static landing dialog (explicit request to be contacted)
    |
    | POST JSON, no credentials, exact origin, 4 KiB max
    v
/api/public/waitlist    [off unless explicitly configured AND RequestOnly]
    | validation, shared rate limiter, generic response
    v
IMvpAccessService.RequestAsync(name, email, server-owned reason)
    |
    v
auth.mvp_access_requests   [unique NormalizedEmail, Pending]
    |
    | manual operator review (existing access-requests CLI)
    v
approved invitation email -> existing signup page -> one-time signup
```

Request body: `{"name":"Test Visitor","email":"visitor@example.test","contactRequested":true}`
(application/json). Trim outer whitespace. Require name (128 characters
maximum), valid email (254 maximum, Identity-normalized length <= 256),
no control characters, no extra JSON members, explicit contact request.
The bounded read also covers requests without Content-Length. Use the
fixed server-owned reason `Landing waitlist (access contact requested; notice v1)`
so a newly created record can be identified by reviewers. A duplicate never
overwrites a prior name, reason, status, review, timestamp or token. No source
tracking ID is stored. Plus-addresses and provider aliases are not merged.

| Result | UI behavior |
| --- | --- |
| 202 | Generic request acknowledgment, including existing users and every request status; no PII, ID, status or token returned. Form clears. |
| 400 / 413 / 415 | Input or request format invalid; keep fields for correction. |
| 403 / 404 | Origin rejected or waitlist not available; no account or queue mutation. |
| 429 | Retry-After (seconds) exposed by CORS; show rounded-up minutes when present. |
| Network / timeout / unexpected status | Ambiguous outcome; retry is safe; never claim signup. |

Responses handled by the route are no-store, including rate-limit rejection.
Only HTTP 202 counts as confirmed. Only configured exact origins can receive
the new route's CORS headers. POST and Content-Type are the only allowed
method and request header; credentials are not allowed. The explicit OPTIONS
route supports browser preflight. Require an exact Origin on actual writes,
including non-preflight requests. An Origin header **is not authentication**:
scripts can spoof it. The old auth endpoint remains intentionally accessible
for app/native clients; do not treat landing disablement as a system-wide
freeze of MVP requests.

Rate limiting is intentionally shared with the existing access-request
policy (5 per client IP per hour by default), plus the existing global limiter
and nginx edge limiter. This prevents alternating the old/new routes to bypass
the access quota. It also means shared networks can consume the same quota.
The ASP.NET limiter is process-local and resets on restart. Before a public
campaign, assess distributed bot abuse, shared IPs, edge/distributed throttling
and CAPTCHA or other abuse proof if needed. Verify the API only trusts
configured ingress addresses, which replace X-Forwarded-For; don't trust
arbitrary client-supplied forwarded headers.

## Privacy and operations

- Collect only name, email and the affirmative access-contact request (the
  latter becomes the fixed reason for new landing records). No marketing
  subscription, finance data, account creation, analytics events, request ID
  returned to the user, localStorage, sessionStorage or cookies.
- The enabled UI explains why details are retained, requires an unchecked
  contact checkbox and links to an explicitly configured privacy notice.
  The in-memory demo remains entirely separate.
- Request logging is route/status based; this change does not log form values,
  request bodies or provider responses. Check that production EF sensitive
  logging, PostgreSQL detailed errors and ingress body logging are disabled.
  Existing email delivery may share the approved recipient with the configured
  transactional email provider; no provider call is made by submission.
- Existing auth tables hold email in readable form for legitimate reviewer
  contact. Restrict database/CLI access, encrypted transport and storage,
  and avoid exporting or pasting CLI output in tickets or logs. Existing
  token hashing and signup privacy acceptance are preserved.
- This patch intentionally does not introduce automatic deletion or change
  historical review state. Before enabling, approve a waitlist-specific
  privacy notice, retention schedule, country-appropriate notice/rights,
  monitored withdrawal/deletion contact and reviewer-only erasure process.
  A support request must be verified before erasure; coordinate with the
  existing invitation workflow (including revoking unused tokens), avoid
  deleting existing accounts or finance data, and account for backups.
  The reason is provenance for new requests, not a full consent ledger:
  duplicates do not modify the existing record. No legal-compliance claim.

## Dormant configuration and future activation checklist

This is a review patch only. It does **not** request deployment, activate public
registrations, send email, update a live database or change a public site.

- API `LandingWaitlist:Enabled=false` by default, and `Registration:Mode=RequestOnly`
  unchanged. The API route returns 404 for an ordinary disabled submission.
- Landing HTML ships with both `data-waitlist-endpoint=""` and
  `data-waitlist-privacy-url=""`. Missing/invalid settings retain the original
  preview experience and make no network request. The link is shown only
  when both are present.
- AWS Compose entries are dormant (`LANDING_WAITLIST_ENABLED=false`); future
  origins are `https://spndrr.com` and `https://www.spndrr.com`, not a wildcard
  or credentials-enabled CORS. Development/testing may use exact loopback
  origins. The API URL and privacy notice URL must be confirmed before
  populating the static attributes. Public origins must use HTTPS.
- Before approval to activate: pass real .NET/PostgreSQL integration tests
  and landing browser checks, confirm the existing migration is present
  on the intended DB, approve privacy/retention policy, test exact origin
  preflights and 429 through a **staging** trusted proxy, verify cookie-free
  HTTPS and no PII in logs, operator approval with a test sender, origin
  allowlist, and CDN cache rules (never cache POST/PII; invalidate static
  landing copy on rollback). Confirm the existing web/native invite flow
  remains working. Only separately authorized configuration/deployment
  should enable both back and front; do not set Registration:Mode=Open.
- Rollback: disable the API feature and blank the two static attributes in
  a separately reviewed release. No schema rollback or data deletion needed.
  Already received submissions remain subject to the normal review and
  approved retention process.

## Verification

Run from repository root on a local/staging environment with synthetic data:

```sh
node --test tests/landing/waitlist.test.mjs
dotnet test apps/api/MoneyMentor.Api.IntegrationTests --filter 'FullyQualifiedName~LandingWaitlistTests|FullyQualifiedName~MvpAccessTests'
git diff --check
```

The integration test fixture uses isolated PostgreSQL via Testcontainers
(or SPNDRR_TEST_POSTGRES pointing only to a disposable test database) and a
recording email sender. Never use production connection or email credentials.
Existing CI runs the .NET suites and now the dependency-free landing unit
suite; the existing deployment conditions are unchanged.

Coverage: dormant default and open-mode guard, parallel/case-insensitive
duplicates, existing account non-enumeration, no identity/profile or email
created on submit, approval unaffected, validation/body cap, exact-origin
preflight and app CORS isolation, shared rate quota and Retry-After, frontend
preview and configuration gating, consent, pending state, success, retry,
timeout and stale results. Verify real browser behavior at mobile and desktop
widths in both themes before activation; no unrelated app/demo changes.

Local review execution: nine Node tests passed, JS syntax and git diff
checks passed. .NET SDK and Docker were absent; the integration tests
were added but could not be built or executed here. Chromium's executable
was missing so a real-browser smoke test could not run. These are
release-blocking validation gaps, not evidence of a passing backend build.

## Owner review and queue extension

Each access request now has a permanent internal bigint queue number. The
additive auth migration `20261222111500_AddAccessRequestQueue` backfills existing
requests ordered by RequestedAt and Id, then sets a PostgreSQL sequence default
for future requests. The unique index protects concurrent inserts. Repeated
submissions cannot replace or reset a number. Sequence gaps are normal
(conflicts, rolled-back transactions and erasure); the number is a priority
ticket, not a live position or promise of access. It is not returned by public
submission endpoints because doing so could reveal existing-account/request
status. Pending lists and the existing CLI sort ascending by queue number.
The admin can override this ordering and no automatic approvals occur.

This introduces a migration where the original landing-only patch had none.
Do not apply it to production yet; verify the historical backfill on an
isolated copy with representative synthetic entries before rollout. The
migration is additive and keeps all prior invitation/status fields intact.

### Private review console

The public `spndrr.com` landing is static, so the console is served by the
existing API as a same-origin HTML/JS/CSS page. This avoids granting new
credentialed CORS permissions to a public marketing origin and avoids an
additional server. The future bookmark will be:

```text
https://<configured API_HOST>/ops/access-requests/<private-random-bookmark-key>
```

For example, the existing documentation references api.spndrr.com. Do not put
any credentials in URLs or commit a live bookmark key. The bookmark only
obscures the login shell and is not authorization. The dashboard is not linked
from the landing page; no applicant data is in the shell or static assets.
The API always checks a valid, live JWT session against a single configured
ASP.NET Identity user GUID, not an email or self-assigned role.

Disabled by default:
```text
AccessReview__Enabled=false
AccessReview__OwnerUserId=
AccessReview__BookmarkKey=
```

For a separately approved future staging/production release, configure the
existing owner's Identity GUID (from a trusted operator lookup) and a random
URL-safe key of 24–128 characters in private environment configuration. Choose
a new random key in production, rather than a test fixture or predictable
value. Bookmark only in the owner's browser. Treat ingress access logs as
sensitive; depending on proxy settings, they may contain the bookmark path.
The route template in application logs is parameterized. If a root-domain
path is preferred, a separately reviewed CloudFront origin behavior can route
the shell and admin API to the API host with caching disabled and no
credentialed CORS expansion. This patch intentionally does not modify
CloudFront, DNS or production routing.

Sign in with the existing Spndrr password, which is verified by the existing
auth manager and IP login rate limit. The owner-only login endpoint does not
set a refresh cookie; the access token is held in page memory and expires
normally. Sign-out revokes just that session. No admin credentials are written
to source, browser storage or a URL. If the account needs privacy consent,
complete it in the app first. Use a strong unique account password, do not
share the bookmark, and use HTTPS. MFA/passkey-only operation for this console
is a future hardening option; no separate password database was created.

The console lists 50 requests per page (bounded to 100 server-side), defaults
to Pending, and supports Approved, Rejected, Registered and All filters.
Review by queue number, applicant, request timestamp, reason and delivery
status. Confirm approve/reject/resend individually. Existing approval email
delivery and token expiry/replacement rules remain unchanged. The reviewer
audit trail uses the signed-in owner GUID, never a client-supplied name.
Delivery errors are intentionally generic in the browser: refresh before
retrying because approval may already be saved. Reject invalidates an unused
invite; resend replaces the previous token. No bulk or background approval.

Both the access review feature and landing waitlist are disabled independently;
registration remains RequestOnly. Never enable either or run a live review
operation as part of CI. The integration tests use synthetic applicants and a
recording email sender, never a live recipient.
