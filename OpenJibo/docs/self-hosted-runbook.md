# Self-Hosted OpenJibo Runbook

## Purpose

This is the single starting point for self-hosting the OpenJibo cloud with Docker Compose on your own hardware. Other docs cover specific pieces in more depth; this runbook tells you which one to read next for each step.

- [scripts/cloud/README.md](../scripts/cloud/README.md) — full inventory of every script in the repo, including the managed/Azure path. Use it as a reference, not a starting point.
- [docs/single-robot-http-self-hosting.md](single-robot-http-self-hosting.md) — deep dive on robot token/network overrides and the tokenless single-robot compatibility mode.
- [docs/local-cloud-quickstart.md](local-cloud-quickstart.md) — running the `.NET` cloud directly with `dotnet run` instead of Docker, useful for development.
- [docs/device-bootstrap.md](device-bootstrap.md) — pointing a physical Jibo at your self-hosted server.
- [Standalone starter packaging preview](standalone-starter-packaging.md) — offline preparation for a fresh digest-pinned installation; not yet an official download or verified upgrade path.
- [Current experimental setup/recovery preview](durable-runtime-preview-20261103.md) — explicit signed package selection and exact acceptance scope; fresh installs only.

## 1. Prerequisites

Once the server is running, follow the [readiness observation flow](self-hosted-readiness.md)
to export configuration observations and a selected conversion target. For new
OOBE hardware and repeat deployment, use the [separate test plan](oobe-and-repeat-deployment-test-plan.md).

Check the [OS/architecture matrix and read-only host checker](platform-setup-guide.md#check-prerequisites-first)
before installation. Choose the setup path for your host and installation:

| Host | Setup path |
| --- | --- |
| Windows x86-64 with Docker Desktop | Use the [signed portable preview guide](windows-portable-runtime-preview-20261103.md) for a fresh setup on the local Linux engine. Use the [version-pair guide](preview-upgrade-recovery-20261103.md#windows-portable-signed-upgrade-and-recovery) to check whether an existing installation qualifies for the rehearsed upgrade. |
| Native Linux x86-64 | Follow the [signed preview guide](integration-transfer-runtime-preview-20261103.md#prepare-and-launch) for a fresh setup with a local Linux/amd64 engine. Choose portable unless the separate AVX2 check passes. |
| Native Ubuntu ARM64 | Follow the [ARM64 source setup](platform-setup-guide.md#linux-arm64-setup). |
| macOS | Check the [Intel and Apple Silicon paths](platform-setup-guide.md#macos-setup) for the current source and offline options. |

The remaining steps in this runbook apply to the source checkout and its
Compose files. The signed-preview guides include their own preparation,
launch, and recovery commands.

Install:

- Docker and Docker Compose (`docker compose` v2 CLI)
- PowerShell, if you prefer the `.ps1` scripts over the `.sh` equivalents
- OpenSSL for the Bash initializer's cryptographic random generation (the
  PowerShell initializer uses .NET's cryptographic random generator)

Everything else — .NET, ffmpeg, whisper.cpp — is built into the container image. You do not need to install any of those on the host.

## 2. Configure `.env`

From the `OpenJibo` repo root:

```powershell
.\scripts\cloud\Initialize-OpenJiboComposeEnv.ps1
```

```bash
./scripts/cloud/initialize-openjibo-compose-env.sh
```

For a new installation, this prepares `.env` from the example and replaces its
sample encryption passphrase and salt with independently generated random
values. Generation/template failure must leave no final `.env`. Values are not
printed. Existing `.env` encryption values are never automatically rotated.
Then edit `.env` and set at minimum:

- `OPENJIBO_POSTGRES_PASSWORD` — required; the stack will not start without it.
- `OPENJIBO_USER_ENCRYPT` / `OPENJIBO_USER_SALT` — generated for new installs;
  retain and securely back up these values with your database recovery material.
  Do not change them after your first run: existing data requires the original values.
- `OPENJIBO_SEARCH_BACKEND` / `OPENJIBO_SEARCH_FALLBACK` — optional knowledge-search backend (Wolfram, ChatGPT, Ollama). Leave as `none` to disable.

If you manually copy `.env.example`, replace its sample encryption values before
the first run. If an existing installation already used those samples, do not
delete `.env` or regenerate keys against that database. Rotation requires a
separate, tested data migration/re-encryption procedure; it is not implemented
by initialization. Restore the matching original keys when restoring a database.
Inherited process environment can override Compose's `.env`; ensure it does not
silently supply different encryption values.

Fresh `.env` files also place encrypted Home Assistant/calendar integration
state at `/data/user-integrations.json` in the persistent API volume. Existing
`.env` files are preserved. Before adding that path to an older installation,
follow the [credential-preservation procedure](self-hosted-recovery.md#preserve-existing-integration-credentials-before-changing-their-path)
while the old API container still exists; copying a new template can strand
its existing file and change its encryption keys.

See [speech-to-text setup](#5-speech-to-text-local-whisper-vs-azure-speech) for the available recognizers. Set these values in `.env`.

- `OPENJIBO_ENABLE_LOCAL_WHISPER` — defaults to `true`. Set to `false` if you only plan to use Azure Speech.
- `OPENJIBO_WHISPER_MODEL` — defaults to `base.en`. Any model name accepted by whisper.cpp's `download-ggml-model.sh`.

### Account-scoped search configuration

Server-side callers with an authenticated account ID can use `IAccountKnowledgeSearchService`.
Configure the account's provider and reference a credential projected from the server's secret store.
The current account provider supports OpenAI through the existing ChatGPT backend.

| Configuration key | Example value |
| --- | --- |
| `OpenJibo__Search__Accounts__account-a__Backend` | `ChatGPT` |
| `OpenJibo__Search__Accounts__account-a__CredentialRef` | `account-a-openai` |
| `OpenJibo__Search__Accounts__account-a__Model` | Optional model override |
| `OpenJibo__Search__Accounts__account-a__RobotVoiceEnabled` | Optional, defaults to false |
| `OpenJibo__Search__Credentials__account-a-openai` | Projected secret value |

Use the canonical lowercase account ID from the identity system. Keep the secret value in the
deployment's secret store. The caller supplies the account ID from its authenticated session or
an authoritative ownership lookup. A missing configuration or failed account provider call returns
an unavailable result. Each account has a separate answer cache.

The portal API accepts `POST /api/portal/account/search` with a JSON `query` string
of up to 500 characters. Send the token issued by account sign-in as an
`Authorization: Bearer` header. The server takes the account ID from that session.
An unavailable provider returns HTTP 503. Responses carry `Cache-Control: no-store`.
An exhausted account budget returns HTTP 429 with outcome `budgetLimitReached`.

Opt in to robot voice search only if the account owner wants the account's key used for
general questions on their paired robots, including questions from guests. Voice search
requires a listen connection authenticated by managed runtime access and an active channel
lease. The connection pins the current portal ownership and must reconnect after a transfer
to use the new owner's settings. Compatibility sockets continue to use the shared search settings.
The opt-in applies to general question fallback. Weather and other dedicated providers use their
own settings.

Search operators can filter the API logs for `Account search provider usage` at
Information level. Group distinct `UsageId` values by account and model to count
provider attempts. Sum reported input and output tokens separately. Cached input
tokens are a subset of input tokens. Missing counts are unknown. The events
contain no prompts, answers, or credentials. OpenJibo's answer-cache hits and
shared-key requests produce no account usage event. These records support cost
measurement. The default local log retains 14 daily files. Export the events
through your existing log collector for longer reporting periods. The
provider's usage statement remains the source for billing.

### Account search spending limits

Account search requires PostgreSQL cloud state and migration `021_account_search_budgets`.
Use a pinned OpenAI model in `Model`. Under each account's `Budget` section set
`MonthlyLimitUsd`, `InputUsdPerMillion`, `OutputUsdPerMillion`, `MaxInputTokens`,
and `MaxOutputTokens`. Optionally set `CachedInputUsdPerMillion`. Omit the cached
rate to value all input at the full rate. Use the verified rates for the exact model
at the default service tier. Review those rates before enabling any account in a
new environment. A missing policy, database error or insufficient allowance
prevents the outbound call. Account search has no shared paid fallback.

The UTC calendar-month limit applies to portal and opted-in robot search together.
PostgreSQL atomically reserves the full configured input and output ceilings per
request. OpenJibo rejects prompts whose UTF-8 text plus a 256-token framing margin
exceeds the input ceiling. Validate that ceiling for the pinned model in sandbox.
The request sets the output ceiling in the provider API. The limit covers OpenJibo
search only. Configure a separate provider-side cap if the key is used elsewhere.

A response for the configured model and service tier settles the reservation using
reported token counts. A canceled or unconfirmed request keeps its reservation
until evidence supports settlement. The usage event ID is also sent as the
provider's client request ID. If a reported charge exceeds its reservation, the
ledger records the charge and blocks further requests for that account for the
month. These checks depend on the configured rates and the provider response.

The ledger stores reserved and settled USD in `AccountSearchBudgetReservations`.
Use `AccountSearchBudgetMonths.CommittedUsd` for the sum of settled usage and
outstanding reservations. To reconcile an outstanding row manually, an authorized
operator can call `SettleAccountSearchBudgetReservation` with the reservation UUID,
confirmed total USD, and nullable input, cached input, and output token counts, in
that order. The function settles a row once. Use zero only with evidence that
there was no charge. If migration and runtime use different PostgreSQL roles,
grant the runtime role access to select, insert and update the two tables and
execute the invoker-rights settlement function.

## 3. Build and start the stack

```powershell
.\scripts\cloud\Invoke-OpenJiboSelfHostedStack.ps1 -RunMigration
```

```bash
./scripts/cloud/invoke-openjibo-self-hosted-stack.sh --run-migration
```

This builds the `api`/`migrate` image (installing whisper.cpp and its model as part of the build, unless disabled), starts PostgreSQL, applies migrations, and starts the API on port `8080`. On macOS, the Bash launcher uses Python 3 to install the first `.env` without replacing an existing destination.

Before startup, both launchers initialize the local `.env` and run
`docker compose --profile self-hosted config --quiet` from the checkout root. A configuration failure
stops the launcher before its `compose up` call, so that invocation does not
build/pull images, start containers or run migrations. Initialization may already
have created or updated `.env`; this is not a side-effect-free dry run. The quiet
check avoids printing the resolved configuration and its secrets. Do not paste
an unredacted `docker compose config` output into support reports.

This checks Compose configuration, not image provenance/availability, Docker
daemon health, database passwords, schema compatibility or safe upgrade/restore.
Existing containers are not stopped by a failed check. Keep the backup and
release-verification steps below even when preflight succeeds.

The launcher suppresses Compose diagnostics during this check as well as its
resolved output. For local troubleshooting, run `docker compose --profile self-hosted config --quiet`
from the same checkout with the same environment, and review errors privately.
Check Docker/Compose availability, YAML syntax, referenced files and required
variables first. Redact credentials before sharing any diagnostics.

- Use `-SkipBuild` / `--skip-build` on later runs if you have not changed the Dockerfile, `.env` whisper settings, or source.

When controlling the stack manually, select its profile as well as the original
project/files. For example, `docker compose --profile self-hosted down` removes
the service containers while retaining volumes. Without an active profile,
Compose can leave these services running. The launchers start named services
explicitly; merely rerunning a launcher does not prove the API was replaced.
- Migrations are a required, idempotent startup dependency: Compose runs `migrate` before `api` on every stack startup, and already-applied migration scripts are skipped by the migration ledger.
- `-RunMigration` / `--run-migration` explicitly targets the migration service for visibility. Source startup builds one image for the API and migrator. For repeat starts, `-SkipBuild` / `--skip-build` uses the existing local source image and stops if the image is missing.

The Windows x86-64 PowerShell source path was rehearsed with Docker Desktop's
Linux engine at commit `7fea3e3d`, with loopback ports and local Whisper
disabled. From fresh volumes, the migrator applied 19 state and three memory
migrations before the API started. A second launch with
`-SkipBuild -RunMigration` replaced the API and migrator and preserved the
configuration file, both migration ledgers and synthetic rows in both
databases. The [hosted CI run](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46847281483)
covers the same source revision. Speech, physical robot use and cross-version
upgrades require their own acceptance checks.

The [native Ubuntu 24.04 ARM64 rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46853989172)
used the Bash source launcher at `cf3ca7f9` with portable Whisper enabled and
the API bound to loopback. The fresh startup built one `linux/arm64` image for
both the API and migrator. After `docker compose down`, the second launch with
`--run-migration --skip-build` created new API and PostgreSQL containers using
the original application image. It preserved `.env`, 19 state and three memory
migration rows, and a synthetic marker in each database. This rehearsal covers
startup and restart on a hosted Ubuntu ARM64 runner. The
[ARM64 recovery rehearsal](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation)
also verified restoration into separate volumes. Raspberry Pi and a signed
ARM64 download have separate acceptance checks.

Rebuild is required any time you change `OPENJIBO_ENABLE_LOCAL_WHISPER` or `OPENJIBO_WHISPER_MODEL`, since those are Docker build arguments, not just runtime environment variables.

Local Whisper compilation defaults to two concurrent jobs instead of the host's
CPU count. `WHISPER_BUILD_JOBS` accepts 1–32; available RAM, not CPU count alone,
should determine the value. This bounds the Whisper compile, not every .NET or
Docker build process. For a manually prepared preview image, for example:

```text
docker build --build-arg ENABLE_LOCAL_WHISPER=true --build-arg WHISPER_MODEL=base.en --build-arg WHISPER_BUILD_JOBS=1 -t openjibo-cloud:speech-preview .
```

This builds locally and does not publish or start anything. The local tag is not
a verified digest reference for distribution. The CPU build disables native-host
tuning and newer x86 feature requirements conservatively; this may reduce speech
performance and has not yet established a supported old-hardware matrix.
Inspect the resulting executable/model and test real audio before promotion.
See [speech build preflight](speech-build-preflight-20260928.md).

### Prebuilt-image starter foundation

The launchers also accept an explicitly selected image digest. This is an
expert/operator path, **not a published official download or automatic updater**.
It still uses this checkout's Compose and initialization files. Match the
checkout/configuration to the image's documented release and verify its source,
signature, architecture and speech/model variant through a trusted release
channel before running it. A digest pins bytes; it does not prove who built them.
Official release signing, bundles and mirrors are tracked in the
[distribution plan](official-distribution-plan.md).

After completing the backup/configuration checks below, replace the placeholder
with a verified `registry/repository@sha256:<64 lowercase hex>` reference:

```powershell
.\scripts\cloud\Invoke-OpenJiboSelfHostedStack.ps1 -RunMigration -Image '<verified image digest reference>'
```

```bash
./scripts/cloud/invoke-openjibo-self-hosted-stack.sh --run-migration --image '<verified image digest reference>'
```

Both API and migration services use the same image. This path disables builds
and pulls missing images; it does not build a missing image from your checkout.
Mutable tags, malformed references and combining the image option with
`-SkipBuild`/`--skip-build` are rejected before environment initialization.
Source-build mode remains the default and selects the local
`openjibo-cloud:self-hosted` image even if an image override was inherited.
PowerShell restores the caller's image environment setting afterward.

Build-time Whisper options do not change a prebuilt image's contents. Select a
matching model/configuration rather than assuming a runtime environment setting
will install it. Running a different image can apply migrations: retain both
database backups and encryption keys, review schema compatibility and the
release's restore plan first. Merely choosing the old image is not a guaranteed
database rollback. These launchers do not perform signature verification,
trusted-network enrollment, mirror selection or unattended updates.

## 4. Database backups and migrations

For a recovery packet covering both databases, encryption/configuration and
the API data/media volume, follow [capture and verify a recovery backup](self-hosted-recovery.md).
Keep all writers stopped during capture and rehearse restoration into a separate
project before an upgrade. The SQL-only examples below do not include media or keys.

The PostgreSQL volume is persistent. Before applying a schema migration or restoring data, make a plain-SQL backup of both databases and keep the files outside Docker's managed volumes:

```powershell
New-Item -ItemType Directory -Force backups | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
docker compose exec -T postgres pg_dump -U openjibo -d openjibo_state > "backups\openjibo_state-$stamp.sql"
docker compose exec -T postgres pg_dump -U openjibo -d openjibo_memory > "backups\openjibo_memory-$stamp.sql"
```

```bash
mkdir -p backups
stamp="$(date -u +%Y%m%d-%H%M%S)"
docker compose exec -T postgres pg_dump -U openjibo -d openjibo_state > "backups/openjibo_state-${stamp}.sql"
docker compose exec -T postgres pg_dump -U openjibo -d openjibo_memory > "backups/openjibo_memory-${stamp}.sql"
```

Protect these files as production data. Do not commit them or leave them in a shared directory.

For a migration review, the existing wrappers support a non-mutating preview.
Run them from the repository root with the PostgreSQL connection set to the
Compose host's loopback address (`127.0.0.1:5432`) and the credentials from
`.env`. API and migration containers connect to PostgreSQL by its Compose
service name. Compose waits for PostgreSQL to accept TCP connections before
starting migrations.

```powershell
$env:OPENJIBO_POSTGRES_HOST = "127.0.0.1"
$env:OPENJIBO_POSTGRES_PORT = "5432"
$env:OPENJIBO_POSTGRES_USER = "openjibo"
$env:OPENJIBO_POSTGRES_PASSWORD = "<the value from .env>"
.\scripts\cloud\Invoke-OpenJiboMigration.ps1 -Target all -Preview
.\scripts\cloud\Invoke-OpenJiboMigration.ps1 -Target all
```

```bash
export OPENJIBO_POSTGRES_HOST=127.0.0.1
export OPENJIBO_POSTGRES_PORT=5432
export OPENJIBO_POSTGRES_USER=openjibo
export OPENJIBO_POSTGRES_PASSWORD='<the value from .env>'
./scripts/cloud/invoke-openjibo-migration.sh --target all --preview
./scripts/cloud/invoke-openjibo-migration.sh --target all
```

The normal containerized apply path is the stack launcher documented in section 3 (`-RunMigration` / `--run-migration`). Review the preview output and confirm the backups exist before applying. Do not use legacy import switches unless you are intentionally importing a preserved legacy snapshot.

If migration fails, migrations are transactional. Do not delete the volumes. Inspect the failure and retry after correcting the cause:

```text
docker compose ps -a
docker compose logs --no-color migrate
docker compose logs --no-color postgres
```

Then rerun the launcher with `-RunMigration` / `--run-migration` (and `-SkipBuild` / `--skip-build` when the image does not need rebuilding). If the backup must be restored, stop `api`, restore the corresponding SQL dump into its matching database with `psql`, verify both databases, and rerun the migration. Keep the pre-migration dumps until the API and robot inventory have been verified.

### PostgreSQL password changes

Changing `OPENJIBO_POSTGRES_PASSWORD` in `.env` does not change the password stored inside an existing PostgreSQL volume; the init environment is only applied when the database is first initialized. That mismatch causes `28P01: password authentication failed` from `migrate` and `api`.

For a safe rotation, stop the API, connect through the local Compose socket, and use `psql`'s interactive password command so the new password is not placed in shell history:

```text
docker compose stop api
docker compose exec postgres psql -U openjibo -d openjibo_state
\password openjibo
\q
```

After `\password` succeeds, update `OPENJIBO_POSTGRES_PASSWORD` in `.env` to the same value, then recreate the API with the documented launcher (`-SkipBuild` / `--skip-build`). Test `/health` before reconnecting robots. If the old role password is unavailable, restore from a known-good backup or use an administrative PostgreSQL role; do not destroy `postgres-data` as a password-recovery shortcut.

Use `docker compose --profile self-hosted down` to stop and remove the
stack containers while preserving the named volumes. The explicit profile
includes the API, migrator and database even when they were started by
service name.

> **Data-loss warning**
>
> Adding `--volumes` removes `postgres-data` and `api-data`. Use it only for
> an intentional reset after confirming your backups.

## 5. Speech-to-text: local Whisper vs Azure Speech

By default, the container image builds [whisper.cpp](https://github.com/ggml-org/whisper.cpp) from source and downloads the `base.en` model at build time, landing both at `/usr/bin/whisper.cpp/` inside the image. `docker-compose.yml` wires this up automatically:

- `OpenJibo__Stt__EnableLocalWhisperCpp=true`
- `OPENJIBO_STT_WHISPER_CLI_PATH=/usr/bin/whisper.cpp/build/bin/whisper-cli`
- `OPENJIBO_STT_WHISPER_MODEL_PATH=/usr/bin/whisper.cpp/models/ggml-<model>.bin`

No extra setup is needed for local transcription to work out of the box.

To use a different model, set `OPENJIBO_WHISPER_MODEL` in `.env` (e.g. `small.en`) and rebuild.

To skip local Whisper entirely and rely only on Azure Speech (smaller image, faster build, no local CPU transcription cost), set in `.env`:

```dotenv
OPENJIBO_ENABLE_LOCAL_WHISPER=false
```

Then also set the Azure Speech settings so a working STT path is actually available:

```dotenv
OpenJibo__Stt__EnableAzureSpeech=true
OpenJibo__Stt__AzureSpeechRegion=<your-region>
OpenJibo__Stt__AzureSpeechSubscriptionKey=<your-key>
```

Rebuild after changing `OPENJIBO_ENABLE_LOCAL_WHISPER` since it controls which Docker build stage runs.

## 6. Verify the stack

```powershell
.\scripts\cloud\Invoke-CloudSmoke.ps1 -BaseUrl http://localhost:8080 -TargetMode open-jibo-self-hosted
```

```bash
./scripts/cloud/invoke-cloud-smoke.sh --base-url http://localhost:8080 --target-mode open-jibo-self-hosted
```

Or just hit the health check directly:

```powershell
Invoke-RestMethod http://localhost:8080/health
```

### Optional Linux watchdog for the source Compose project

On the Linux Docker host, run the watchdog from the `OpenJibo` source checkout:

```bash
bash scripts/self-hosted/openjibo-watchdog.sh
```

The watchdog requires a local Unix Docker socket, `flock`, and `curl`. It uses
the same socket for Compose inspection and any restart. It checks PostgreSQL's
container health and the API's `/health` endpoint at the
loopback address for the published binding. It can restart an unhealthy
container after rechecking that the same container is still running. A
LAN-only binding, ambiguous port output, redirect, or unexpected probe error
requires operator inspection. Keep any scheduler entry disabled during
maintenance or restore, and use the regular readiness checks afterward.

## 7. Point a physical Jibo at the stack

See [portal sessions and ownership transfers](portal-session-boundaries.md) for
robot selection, administrator access and private signing-key configuration.
Upgrading to session-purpose tokens requires signing in again once. Retain a
configured signing key for continuity across later restarts or replicas.

Before replacing an existing preview, use the
[upgrade and separate-project recovery rehearsal](preview-upgrade-recovery-20261103.md).
Fresh preparation and startup do not upgrade existing data or establish rollback.

See [docs/single-robot-http-self-hosting.md](single-robot-http-self-hosting.md) for the robot-side override JSON, the tokenless single-robot compatibility flag, and common `WebSocket Exception: Not authorized` / DNS troubleshooting. See [docs/device-bootstrap.md](device-bootstrap.md) for the device bootstrap steps themselves.

## Troubleshooting

- **`api` logs show a whisper-cli launch failure or missing model** — confirm the image was actually rebuilt after any `.env` whisper changes (`-SkipBuild`/`--skip-build` skips this). Check `docker compose logs api` for the resolved paths.
- **Build is slow or fails compiling whisper.cpp** — set `OPENJIBO_ENABLE_LOCAL_WHISPER=false` and use Azure Speech instead, or lower `OPENJIBO_WHISPER_MODEL` to a smaller model.
- **`migrate` never completes / `api` never starts** — check `docker compose logs postgres` and `docker compose logs migrate`; the `api` service depends on both `postgres` (healthy) and `migrate` (completed successfully).
- **Encryption errors after restoring data** — `OPENJIBO_USER_ENCRYPT`/`OPENJIBO_USER_SALT` must exactly match the values used when the data was written.
