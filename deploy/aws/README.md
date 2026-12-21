# AWS / EC2 deployment

Run one API and one Next.js server on a Linux EC2 instance, with Nginx terminating HTTPS and the existing Neon database providing PostgreSQL. These templates prepare a manually managed deployment; they do not provision resources or publish images.

```text
app.example.com  ---> EC2 Nginx ---> Next.js
api.example.com  ---> EC2 Nginx ---> API ---> Neon (TLS)
                                    |
                                    +-- Resend API -------> transactional email

Later: landing site ---> CloudFront ---> private S3 bucket
```

The pending `apps/landing` PR is separate. Do not statically export `apps/web`; its current standalone Next.js image continues running on EC2. Resend is the email provider. RDS migration, Secrets Manager, CloudFront provisioning, and deployment automation are future work.

## AWS configuration and credentials

| API / Operations setting | Default | Meaning |
| --- | --- | --- |
| `AWS__Enabled` | `false` | Registers shared SDK options; the EC2 template enables this |
| `AWS__Region` | unset | Required when enabled; choose the region used by the instance/services |
| `AWS__Profile` | unset | Optional named local profile; omit on EC2 |

AWS registration binds configuration without resolving credentials, calling STS, verifying an account, or adding an AWS health check. Startup requires no AWS identity check; an enabled invitation worker may send queued emails as part of its normal work.

On EC2, the SDK obtains and refreshes temporary credentials from the attached instance role. Do not set `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_SESSION_TOKEN`, or a profile in production containers: credential sources earlier in the SDK chain can override the instance role. Do not copy a developer's `.aws` directory into an image. The EC2 role's account determines the application's AWS identity; application users and ASP.NET Identity are independent.

For local development with an IAM Identity Center account assignment, install AWS CLI v2 and configure a profile outside this repository:

```powershell
aws configure sso --profile spndrr-dev
aws sso login --profile spndrr-dev
$env:AWS__Enabled = 'true'
$env:AWS__Region = 'ap-south-1'
$env:AWS__Profile = 'spndrr-dev'
dotnet run --project apps/api/MoneyMentor.Api
```

Choose your actual region. Use the same environment settings when running Operations. The `AWSSDK.SSO` and `AWSSDK.SSOOIDC` packages support this profile; sign in again when your SSO session expires. These instructions use `aws sso login`, not the separate console `aws login` mechanism.

Future AWS service integrations should reuse this configuration and SDK-managed client lifetime, adding only their required IAM permissions. Email uses Resend independently of AWS. Do not introduce a custom credential cache or AWS types into Application/Domain.

References: [SDK configuration and DI](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/net-dg-config-netcore.html), [credential resolution](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-assign.html), and [local SSO](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-idc.html).

## Resend email delivery

All transactional emails use the [Resend HTTPS API](https://resend.com/docs/api-reference/emails/send-email), including MVP approvals, approval resends, and household invitations.

1. Verify a sending domain in Resend and create a sending API key for that domain.
2. Set `RESEND_API_KEY` and `RESEND_FROM_ADDRESS` in the EC2 `.env`. Optionally set `RESEND_REPLY_TO` to your support address.
3. Set `RESEND_DISPATCHER_ENABLED=true` to deliver queued household invitations. Keep `RESEND_RECOVERY_INTERVAL=01:00:00` unless you need a different crash-recovery bound. MVP approval/resend commands send directly even when this flag is false. Compose maps these values to the corresponding `Resend__*` settings on both API and Operations.
4. Recreate the containers after changing their environment. For direct CLI execution, supply the `Resend__*` variables in the Operations environment. Never expose the API key through frontend variables.

Remove old `SES_*` / `SES__*` variables and the SES sending policy from the instance role if no other application uses it. Email no longer requires AWS credentials or enablement. The invitation dispatcher is event-driven; `Resend:RecoveryInterval` (default 1 hour) controls only the fail-safe sweep for work left behind by a crash. No database migration is needed; queued invitations use Resend on their next attempt and historical provider IDs remain unchanged.

The sender has a 15-second timeout and records sanitized errors. Each delivery GUID supplies a stable `Idempotency-Key`; Resend [retains keys for 24 hours](https://resend.com/docs/dashboard/emails/idempotency-keys). Identical retries within that window are deduplicated, but changed payloads using the same key are rejected and retries after expiry can duplicate delivery. The existing bounded invitation retry schedule remains in place. Approval failures require an explicit operator resend, which creates a new delivery ID and signup token.

After deployment, approve an intended test access request and verify receipt, then enable and test a household invitation. Check application delivery history and the Resend dashboard for failures, bounces, or complaints. A returned message ID means provider acceptance, not guaranteed inbox delivery. Do not log email bodies, tokens, API keys, or recipient details.

## EC2 host and instance profile

1. In the intended AWS account, create an IAM role named `SpndrrEc2Role` using [ec2-trust-policy.json](ec2-trust-policy.json). Its `sts:AssumeRole` trust action allows the EC2 service to assume the role; it is not an application STS check. Email delivery needs no IAM permission.
2. Create an instance profile containing that role and attach it to the instance. The IAM console normally creates the profile when creating an EC2 service role. If using the CLI from your operator session:

   ```bash
   aws iam create-role --role-name SpndrrEc2Role --assume-role-policy-document file://deploy/aws/ec2-trust-policy.json
   aws iam create-instance-profile --instance-profile-name SpndrrEc2Profile
   aws iam add-role-to-instance-profile --instance-profile-name SpndrrEc2Profile --role-name SpndrrEc2Role
   aws ec2 associate-iam-instance-profile --region YOUR_REGION --instance-id YOUR_INSTANCE_ID --iam-instance-profile Name=SpndrrEc2Profile
   aws ec2 modify-instance-metadata-options --region YOUR_REGION --instance-id YOUR_INSTANCE_ID --http-endpoint enabled --http-tokens required --http-put-response-hop-limit 2
   ```

   For an instance that already has a profile, review and replace the association instead of adding another. Wait for the metadata-options change to finish. IMDSv2 must be required, with hop limit `2` so bridged Docker containers can retrieve role credentials. See [EC2 instance roles](https://docs.aws.amazon.com/AWSEC2/latest/UserGuide/iam-roles-for-amazon-ec2.html) and [metadata options](https://docs.aws.amazon.com/AWSEC2/latest/UserGuide/configuring-IMDS-existing-instances.html).
3. Install Docker Engine with the Compose v2 plugin on a supported Linux host, and enable Docker to start at boot. Use matching CPU architectures for the host and built images. Keep the instance to one API replica: clarification drafts and rate limits are process-local, and workers run inside the API.
4. Assign a stable address and point sibling application/API DNS names at it. Allow inbound TCP 80/443; restrict SSH to operator addresses if used. API port 8080, web port 3000, and PostgreSQL ports are not published. Allow outbound HTTPS, DNS, and PostgreSQL TLS to Neon. Containers use the host's role trust boundary; only run trusted workloads on this instance.
5. Provision a trusted TLS certificate covering both hostnames. Put `fullchain.pem` and `privkey.pem` in a host directory such as `/opt/spndrr/certs`. Mount that directory read-only using `TLS_CERTS_PATH`; keep private keys out of Git. If using a certificate tool's symlinks, copy the resolved files into this directory. Configure certificate renewal to update these files and reload Nginx with `docker compose exec ingress nginx -s reload`.

## Configure the release

From the repository root on the EC2 host:

```bash
cp deploy/aws/.env.example deploy/aws/.env
chmod 600 deploy/aws/.env
```

Edit `.env` and replace the example hosts, region, database connection, JWT key, support email, image tags, and certificate directory. Keep secrets in this private file for this phase; Secrets Manager integration is deferred. Do not put AWS credentials in it. Keep `.env` values containing `$` in single quotes so Compose does not interpolate them. Do not source this file into a shell.

- Preserve the existing Neon database. Use Npgsql keyword/value syntax with a direct Neon endpoint and TLS verification, as shown in the template. The same connection string feeds the separate auth and finance DbContexts and the migration process. No database is created on EC2. A later move to RDS PostgreSQL can retain these boundaries but requires a planned data migration and TLS configuration.
- For an existing deployment, preserve JWT signing key, issuer, audience, registration mode, and whichever optional workers are currently enabled. Replace SES variables with the Resend settings above; existing queued invitations will send through Resend. Defaults disable optional workers for a fresh smoke test. Changing issuer/audience/key invalidates existing access tokens.
- `WEB_HOST` and `API_HOST` must be sibling domains under the same site, with no scheme or path. The template uses secure `SameSite=Strict` cookies and exact HTTPS CORS. Moving between unrelated sites requires a separate cookie/CORS review.
- Request-only signup remains enabled. Configure Resend for access-approval emails even if household email dispatch is disabled. See [MVP access operations](../../docs/MVP_ACCESS.md).
- The private Docker subnet is `172.30.0.0/24`; Nginx has address `172.30.0.10`, which is explicitly trusted by the API. If this overlaps your VPC/VPN/Docker networks, change the subnet, ingress address, and `ReverseProxy__KnownProxies__0` together. Do not set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` for this deployment. Nginx replaces inbound forwarded headers; only Nginx publishes ports.

Build both images from the same CI-verified revision. Substitute the exact release tags stored in `.env`, your real API URL, and support address:

```bash
docker build -f apps/api/MoneyMentor.Api/Dockerfile -t spndrr-api:YOUR_RELEASE .
docker build -f apps/web/Dockerfile -t spndrr-web:YOUR_RELEASE --build-arg NEXT_PUBLIC_API_BASE_URL=https://api.example.com --build-arg NEXT_PUBLIC_SUPPORT_EMAIL=support@example.com .
```

Frontend `NEXT_PUBLIC_*` values are compiled into browser assets. Changing a running container's environment cannot change them; rebuild the web image. Alternatively transfer the same immutable images from a build host/registry, keeping architecture and release tags consistent. Registry publication and CI deployment are not automated here.

## Prepare the native live voice release

The main-branch workflow builds the API image for ARM64, pushes the commit-SHA tag
to ECR in `ap-south-1`, and runs the deployment through Systems Manager. A POC
branch push can validate the build. A push to `main` that changes API inputs
triggers production deployment, so stage the EC2 environment before merging.

- On the existing host, set `CARTESIA_API_KEY`, `OPENROUTER_API_KEY`, and
  `OPENROUTER_PRESET=spndrr-voice` in the private `/opt/spndrr/.env`. Set
  `JEV_API_KEY` for voice account resolution. Preserve existing production
  database and JWT settings. The API's development-only `.env.local` is for
  local testing. The standalone EC2 script passes `/opt/spndrr/.env` directly
  to Docker. The Compose templates map the same variables.
- Check the preset's action schema against the [voice POC contract](../../docs/voice-pipeline-poc.md)
  and confirm the configured model and provider may handle production transcripts.
  Use synthetic inputs only with the Nemotron Lightning free route.
- Record the currently deployed image tag or digest before rollout. The existing
  deploy script runs migrations before stopping the old API. This voice change
  adds no migration. For an application rollback, redeploy the recorded working
  image using the existing script.
- After rollout, check `GET /health/ready`. An unauthenticated
  `POST /api/assistant/transcription-session` should return HTTP 401. With a staff
  test account, verify that a synthetic voice question displays live text before
  recording ends and produces a backend reply. Do not print the issued token.
  Verify two expenses in a disposable test workspace and confirm two saved rows.

## Trial embeddings on EC2

Use a separate test PostgreSQL database with synthetic transactions, queries, and
judgment feedback. On the internal test API host, set these variables in
`/opt/spndrr/.env` and recreate the API container:

```dotenv
Embeddings__Provider=OpenRouterTrial
Embeddings__SyntheticDataOnly=true
```

The embedding client uses the existing `OPENROUTER_API_KEY` and
`nvidia/nemotron-3.5-embed-8b:free`. NVIDIA's free endpoint is for internal
evaluation and excludes confidential and personal data. See the [OpenRouter model page](https://openrouter.ai/nvidia/nemotron-3.5-embed-8b:free/). Set
`Embeddings__Provider=OpenAI` to switch back to `text-embedding-3-small` using
`OPENAI_API_KEY`. Each reader only searches vectors from the selected model.

The automatic EC2 workflow runs on pushes to `main`. Use a separately
authorized build and SSM deployment to the test target for branch images.

## Deploy and migrate

Take a recoverable Neon backup/restore point before migrations. Stop any old Railway API and workers before enabling the EC2 API against the same database; avoid two worker sets writing concurrently. This single-host rollout includes downtime.

All commands below run in `deploy/aws`, where Compose automatically reads the private `.env`:

```bash
cd deploy/aws
docker compose config --quiet
docker compose stop ingress web api
docker compose up --force-recreate --no-deps --abort-on-container-exit --exit-code-from migrate migrate
```

The migration command must exit `0` before proceeding. It runs `/app/operations/MoneyMentor.Operations.dll migrate` from `API_IMAGE`, applying both existing EF migration sets. A failed migration must be investigated before starting the release.

```bash
docker compose up -d --wait api web ingress
docker compose ps
docker compose logs --tail 100 api ingress
```

Compose also gates the API on successful migration completion and gates web/ingress on API readiness. The readiness probe supplies the API host and HTTPS forwarded scheme over trusted loopback so it checks PostgreSQL instead of accepting a redirect. API and web restart after host reboot; migrations are a one-shot release step.

Nginx resolves container names when loading its configuration. On every release, stop/start ingress as above so it picks up recreated API/web addresses. Reload it after certificate renewal. Keep previous release images available for rollback.

## Smoke tests and operations

1. Confirm `docker compose ps` shows a healthy API and running web/ingress; inspect logs for production configuration and migration errors.
2. Visit both HTTPS hostnames and confirm certificates. Verify `https://api.example.com/health/live` and `/health/ready` return `200` with `Healthy`, and HTTP redirects to HTTPS. Readiness verifies Neon connectivity and applied migrations; it does not verify AWS permissions.
3. From a clean browser, exercise access request/approval, signup, consent, login, reload, refresh, and logout. Inspect CORS and secure-cookie behavior. Use the existing Operations commands inside the API container:

   ```bash
   docker compose exec api dotnet /app/operations/MoneyMentor.Operations.dll access-requests list --status pending
   docker compose exec api dotnet /app/operations/MoneyMentor.Operations.dll access-requests approve --id REQUEST_ID --operator YOUR_NAME
   ```

4. Confirm the approval email arrives through Resend. If household dispatch was already enabled, verify an invitation email too. Test two household members' Private/Household visibility boundaries.
5. Capture a transaction, reload the app, and compare a supported spending question with the stored data. Confirm data survives an API restart.
6. Inspect the instance's attached role/profile and metadata settings in EC2. There is deliberately no startup identity probe: verify email with the approval/invitation send above and inspect the Resend dashboard.

Follow logs with `docker compose logs -f api ingress`; configure host log retention and monitor Neon availability, API readiness, EC2 disk/memory, and certificate expiry. AWS calls do not influence current health endpoints.

## P0 CloudWatch metrics

The API now emits request latency/count, EF command attempts for both DbContexts, database connection failures, Jev calls and capture fallbacks, OpenAI calls and reported token counts, and a heartbeat. The metrics use the existing .NET `Meter`; logs still go through the existing `awslogs` driver. See [the metric contract](../../docs/CLOUDWATCH_METRICS_PLAN.md) for exact names, outcomes, dashboards, and alert starting points.

The deployment runs a pinned AWS OTel Collector (`v0.50.0`) on a private Docker network and forwards **metrics only** to the regional CloudWatch OTLP endpoint over HTTPS with the EC2 instance role. In the current standalone deployment, GitHub Actions copies the versioned `deploy.sh` and `otel-collector.yaml` to `/opt/spndrr/` before calling the script. For a manual deployment, copy both files to that directory before running the script. The Compose template uses the same collector configuration. No credential or provider payload goes into a metric label. `Metrics__CoreOnly=true` keeps runtime and generic HTTP client metrics out of this initial rollout.

Attach the minimal metrics policy to the instance role (from an authorized operator session). For an existing instance, set `SPNDRR_INSTANCE_ROLE` to the role currently attached to its instance profile; for a new installation the role is `SpndrrEc2Role`:

```bash
SPNDRR_INSTANCE_ROLE=SpndrrEc2Role # Set to the existing attached role on an existing instance
aws iam put-role-policy --role-name "$SPNDRR_INSTANCE_ROLE" --policy-name SpndrrMetrics \
  --policy-document file://deploy/aws/metrics-policy.json
```

Renaming the role or profile in these instructions does not rename an existing IAM resource; keep the current attached role/profile and attach this policy there until a separately planned instance-profile migration. Changing the Compose project name from `moneymentor` to `spndrr` also changes Compose-managed resource names; recreate the old Compose stack intentionally when migrating. Existing JWT issuer/audience values remain unchanged to preserve issued tokens.

Verify the instance is in the intended region (currently `ap-south-1`) and the instance profile has the policy. To check export, look for `spndrr.telemetry.heartbeat` in CloudWatch Query Studio after a few minutes, then exercise one API request, one DB query, and a Jev capture. Check `docker logs spndrr-otel` for SigV4, network, or export errors if metrics do not arrive. CloudWatch OTLP uses OTel counters/histograms and PromQL (`increase`, `rate`, `histogram_quantile`); use the metrics endpoint's query tools rather than assuming classic `PutMetricData` statistics. Create the dashboard and alarms from the thresholds in the plan after a baseline; cloud account dashboards, SNS destinations, and external readiness probes are not provisioned by this PR.

References: [CloudWatch OTLP metrics](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/metrics-otel-send.html) and [ADOT collector releases](https://github.com/aws-observability/aws-otel-collector/releases).

## Rollback

Stop ingress/web/API, restore the previous `API_IMAGE` and `WEB_IMAGE` tags in `.env`, then run `docker compose up -d --no-deps --wait api web ingress` and repeat the smoke tests. This deliberately skips migrations. Only use it if the previous application is compatible with the current schema. Image rollback does not undo migrations; incompatible database changes require a separate reviewed restore/forward-fix decision.

## Repository validation

```bash
dotnet build MoneyMentor.slnx --configuration Release
dotnet test apps/api/MoneyMentor.Application.Tests --configuration Release --no-build
dotnet test apps/api/MoneyMentor.Api.IntegrationTests --configuration Release --no-build
docker compose --env-file deploy/aws/.env.example -f deploy/aws/compose.yml config --quiet
```

Integration tests need Docker for disposable PostgreSQL. AWS tests use isolated configuration and require no AWS account. Build both images with the commands above; real EC2/Neon smoke tests remain a deployment step.

### Resend live smoke test

After a successful API deployment, the Deploy API workflow runs `email-smoke-test`
inside the single running container matching the immutable deployed image. This uses
that container's `Resend__ApiKey`, `Resend__FromAddress`, and optional
`Resend__ReplyTo`; no additional GitHub secret is required. The remote deploy script
must return only after the API is running. Missing/ambiguous containers or a failed
send fail the workflow, but do not roll back an already completed deployment.

The command sends only to `jyotirmayasahu38@gmail.com`. It uses the production sender,
requires a non-empty provider message ID, and logs that ID for tracing. Acceptance
by Resend does not prove inbox delivery: check the inbox/spam folder or Resend delivery
events. It does not create accounts or change database records.

Manual test inside the running API container:

```bash
docker compose exec -T api dotnet /app/operations/MoneyMentor.Operations.dll email-smoke-test --delivery-id YOUR_GUID
```

Generate a new GUID for a new test; reuse it when retrying the same test. The workflow
derives it from the workflow run ID so reruns use the same payload/idempotency key.
Resend deduplicates within its 24-hour window; retries later can send another email.

The regular test suite covers command success, failure, missing provider ID, and
invalid delivery ID without sending mail. To explicitly run the live integration test
with a .NET 10 SDK, configure `Resend__ApiKey`, `Resend__FromAddress` (verified sender),
and optionally `Resend__ReplyTo` in your environment, then run:

```bash
export RUN_RESEND_LIVE_TEST=true
export RESEND_TEST_DELIVERY_ID=YOUR_GUID
dotnet test apps/api/MoneyMentor.Api.IntegrationTests/MoneyMentor.Api.IntegrationTests.csproj --filter 'Category=LiveEmail'
```

Do not enable the live test in ordinary PR CI. When explicitly enabled, missing
credentials or an invalid delivery ID fail the test. Keep API keys out of shell
history and source control.
