# Rehearse a preview upgrade and recovery

Use a separate synthetic installation before changing a server that holds real
robot data. Preparation verifies a new package; it does not upgrade an existing
installation. The native launcher is for fresh installations and must not be
used to regenerate keys over retained data.

This procedure targets the standard isolated PostgreSQL/File-media Compose
profile. Custom mounts, external databases, custom integration paths and live
robot traffic require their own recovery plan. The examples below use Linux
paths and shell syntax. The [Windows acceptance record](#windows-portable-signed-upgrade-and-recovery)
covers one exact pair of signed portable releases.

## Retain the old installation first

Record the exact old image digest, signed package and source revision. Preserve
its Compose files, effective overrides, project name, PostgreSQL image/major
version and private `.env`. Keep a local copy of the old image available. A
mutable tag or a recorded image ID alone does not guarantee recovery.

Stop application, migration and external writers with the original project,
files and `--profile self-hosted`. Keep PostgreSQL running for the backup. Do
not run `down` or replace the API before exporting any container-local files.
Follow [backup and recovery](self-hosted-recovery.md), including the separate
encrypted integration-file export. A backup of `/data` does not capture the old
API's `/app/api/App_Data/user-integrations.json` writable-layer file.

Export that file to a new private destination. Verify the proposed volume
destination is absent, stage the original bytes into `/data`, copy them back
and compare hashes. Refuse an existing destination, including a dangling link.
Keep the original encryption passphrase and salt. Only after the byte comparison
passes, explicitly select
`OpenJibo__UserIntegrations__PersistencePath=/data/user-integrations.json` in the
old environment. Follow the full [credential preservation procedure](self-hosted-recovery.md#preserve-existing-integration-credentials-before-changing-their-path).

With the staged configuration effective and all writers stopped, capture and
verify a second full backup. Retain the original export, both backups and a
trusted copy of their hashes separately. This second backup is the pre-upgrade
recovery point: it contains the old runtime configuration, both databases and
the staged encrypted file in the API volume.

## Prepare and review the new package

Use the [current preview's signed preparation](durable-runtime-preview-20261103.md#prepare-without-starting-anything)
with explicit version and CPU profile, into a new private directory. Do not run
the fresh-key initializer or `Start` entrypoint there. Review the new package's
Compose settings against the retained old settings before starting services.

### Rehearse an ARM64 source upgrade in CI

Enable `upgrade_from_v1_0_20` in the
[native ARM64 source rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/workflows/openjibo-arm64-source-rehearsal.yml)
at the candidate source ref. The job builds the reviewed `v1.0.20` source on
the native runner, backs up its disposable Compose project, and verifies the
backup before building the candidate. It checks candidate startup with the
same PostgreSQL and API volumes and unchanged migration ledgers. It then
restores the pre-upgrade backup under the earlier image on separate volumes
and verifies independent writes and restored restart. It checks authenticated
sockets and three local speech turns on each installation.

Use `upgrade-result.json` for the source pair, both local image IDs, and the
backup manifest SHA-256. In upgrade mode, `result.json` records first and
repeat startup on the pinned `v1.0.20` baseline, and `restore-result.json`
records recovery under that same baseline image. The rehearsal also retains
socket and speech receipts for both installations.

For the preview publication input `arm64_source_run_id`, use a successful
default-mode rehearsal on `main` at the exact publication commit. Leave
`upgrade_from_v1_0_20` disabled for that run. The publisher requires
`result.json` and `restore-result.json` to identify the publication commit,
so an upgrade-mode run is ineligible. The source-pair rehearsal covers
matching Compose inputs and migration ledgers. Published ARM64 packages,
physical robot behavior, and installations with changed migration ledgers
require separate acceptance.

### Stage the rehearsed portable pair

For `runtime-preview-41757874916` to `runtime-preview-41768412801` on Windows
Docker Desktop or native Linux x86-64, the staging command checks the verified
backup against the original stopped installation, the original loopback
override, and the two cached image digests. Keep PostgreSQL running and leave
application and external writers stopped as for backup capture. If the legacy
integration file exists or the storage path is custom, follow the
[credential preservation procedure](self-hosted-recovery.md#preserve-existing-integration-credentials-before-changing-their-path)
before staging.

From `OpenJibo` on Windows, set `$originalDir` and `$candidateDir` to the original
installation and freshly prepared signed candidate directories. Set `$backupDir`
and `$manifestSha256` from the verified backup, `$project` and `$port` from the
original installation, and `$stageDir` to a new path under your private
installation folder.

```powershell
py -3 -I -B scripts/cloud/stage-published-portable-upgrade.py `
  --source "$originalDir" --candidate "$candidateDir" --backup "$backupDir" `
  --expected-manifest-sha256 "$manifestSha256" --project "$project" `
  --port "$port" --output "$stageDir"
```

Linux uses `python3 -I -B` with the same arguments. A complete stage has
`upgrade-plan.json` alongside the checked Compose files and private `.env`,
and reports `staged: true`. The command validates the staged Compose config
while the source API and migrator are quiesced. Review the plan's Compose
arguments and image and volume identities before the separate manual upgrade.
Keep the source, stage and backup private, and keep the verified backup for recovery.

The Windows rehearsal ran the upgrade from the staged files and recovered on
separate volumes. The local `windows-portable-upgrade-stage-recovery.zip`
contains the redacted result and fixture verifier. Its SHA-256 is
`5c71f4711e098de3b3c84371897d143d9fc40fac29a2790f6ea7c202fc96b029`.

### Apply the reviewed portable stage

Keep the original project quiesced after staging. Use the same paths, project,
port and backup checksum from the staging command. Recreate the stage with the
current tool if it was prepared before the apply command was available.

```powershell
py -3 -I -B scripts/cloud/stage-published-portable-upgrade.py `
  --source "$originalDir" --backup "$backupDir" `
  --expected-manifest-sha256 "$manifestSha256" --project "$project" `
  --port "$port" --output "$stageDir" --apply
```

On Linux, use `python3 -I -B` and the same Docker access options used for
staging. The command rechecks the source containers, backup, staged files and
cached image identities before replacing services in the original Compose
project. Successful apply writes `upgrade-result.json` after verifying the
migrator exit, loopback health, image identities and original volume mounts.
Use the checks below to verify retained data and speech before switching traffic.

The apply attempt marker prevents a repeat from the same stage. If a failure
occurs after it is written, keep the stage and backup, inspect the project,
and use the [separate-installation recovery procedure](#recover-under-the-old-version-in-a-separate-project)
when restore is needed.

The Windows rehearsal verified explicit apply, replay refusal and recovery
from the original backup. The local `windows-portable-upgrade-apply-recovery.zip`
has the redacted result and fixture driver. Its SHA-256 is
`81e96df03a80899eef6e8d5a6e91d4c9db65a9639a15b541615383793651b49f`.

### Prepare other reviewed configurations manually

Copy the retained private environment into the new directory, preserving every
original secret. Published preview Compose files pin the API and migrator image
directly; editing an `OPENJIBO_RUNTIME_IMAGE` variable does not select a different
image in those files. Inspect the effective configuration privately and confirm
that both services select the intended new digest. Do not publish that output.

Keep the **same Compose project name** for the upgrade, so the existing named
volumes remain selected. Carry forward reviewed loopback-only port and speech
overrides. Do not blindly copy unrelated host or production overrides. For the
synthetic rehearsal, ensure no physical robot can send traffic to the instance.

After backup verification, a native Linux manual upgrade uses this command
shape, with all placeholders replaced by the reviewed installation values:

```text
docker compose --project-directory NEW_DIR --env-file NEW_DIR/.env -f NEW_DIR/docker-compose.yml -f REVIEWED_UPGRADE_OVERRIDE --profile self-hosted --project-name ORIGINAL_PROJECT up -d --no-build postgres migrate api
```

Check migration completion and health. Verify the actual API image digest and
container replacement, unchanged named volumes and original encryption keys.
Compare device IDs, canonical robot IDs, original creation times, loop links,
primary selection, personal memory and retained file bytes. Prove the encrypted
integration state can still be read without contacting real external services.
Then exercise issued-token sockets and recorded local speech. Repeat the
persistence checks after a real down/up with the selected profile and retained
volumes. A health response alone does not prove data continuity.

PostgreSQL migration files use LF in both the repository and Docker publish
output. The migration runner checks the applied script's text against its
recorded checksum. If an older locally built image recorded different script
bytes, preserve its backup and image identity and investigate the mismatch
before attempting the upgrade.

Before pushing a Linux x64 preview, the publication workflow compares its
migrations with the matching portable or AVX2 image from
`runtime-preview-41768412801`. It checks stopped image contents and records
the candidate image ID and script hashes. The comparison catches changed or
removed historical files and CRLF in the candidate. The two-image recovery
rehearsal below remains the check for actual data restoration.

## Recover under the old version in a separate project

Stop the upgraded rehearsal's services. Use the **pre-upgrade** backup and old
signed package in a new project with fresh, distinct API and PostgreSQL volumes
and a different loopback port. Preserve the old configuration and encryption
keys. Restore both database dumps with exit-on-error into empty databases, then
restore the API volume before starting the old API. Use the same PostgreSQL
major version and reviewed image as the backup.

### Recover the reviewed portable preview with one command

For the two reviewed portable versions, prepare the original signed starter into
a fresh directory and keep the original image and PostgreSQL image cached. This
command uses a verified backup with the standard integration path under `/data`.
For a backup that requires separate integration retention, follow the full
recovery procedure with those private files.

From `OpenJibo` on Windows, set `$oldStarterDir` to the freshly prepared original
starter. Use the original project, port and independently retained backup
checksum. Choose a new private `$recoveryDir`, a new `$recoveryProject`, and an
unused `$recoveryPort` distinct from the original port.

```powershell
py -3 -I -B scripts/cloud/restore-published-portable-preview.py `
  --starter "$oldStarterDir" --backup "$backupDir" `
  --expected-manifest-sha256 "$manifestSha256" `
  --original-project "$project" --original-port "$port" `
  --project "$recoveryProject" --port "$recoveryPort" --output "$recoveryDir"
```

On Linux x86-64, use `python3 -I -B` and, if required for the local engine,
`--sudo-docker`. Before creating resources, recovery compares Docker Compose's
effective settings with the captured environment of the original containers.
If the saved configuration would change those settings, use the retained
runtime record privately to investigate the drift before attempting recovery.
Recovery checks the separate volume identities before writing either database.
It restores both dumps into empty databases, restores the
API data in a network-disabled container, and verifies health on the specified
loopback port. A successful run writes `restore-result.json` in the recovery
directory. Verify restored data and sockets in that project before switching
traffic. Retain an incomplete recovery directory and inspect its receipt and
project state before trying a new destination.

### Verify restored state and integrations

Follow the [separate-installation recovery steps](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation).
Verify original identity timestamps, loop associations, memory and binary file
bytes before API startup. Run the old package's migrations and API, confirm its
exact old digest and keys, then check health, original primary selection,
issued-token sockets and recorded speech. Read the restored encrypted state
using the old runtime's persistence code as well.

Do not point old binaries at the upgraded database to simulate rollback.
Selecting an older image does not undo migrations. Never use `down -v` or reuse
the source project's volumes for a recovery rehearsal. Stop test services when
finished and retain keys, volumes, exports and verified recovery material.

## Acceptance record

### Windows portable signed upgrade and recovery

The tested pair was `runtime-preview-41757874916` to
`runtime-preview-41768412801`, both portable, on Windows x86-64 with a local
Docker Desktop Linux engine. The signed starter for each release verified before
use. The Windows launcher initialized the original fixture. The upgrade reused
its Compose project, named volumes, private environment and loopback binding.

| Role | Runtime digest |
| --- | --- |
| Original and restored | `sha256:7a6b86f60204c18e97fe870c68f26cb94c52a9c143738b840b937d0fc5956758` |
| Upgraded | `sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a` |

The stopped-image check matched all 18 historical SQL files. The upgraded
migrator applied only `019_portal_ownership_epochs.state.sql`. The state ledger
advanced from 17 to 18 entries and the memory ledger stayed at 3. The historical
ledger checksums, synthetic ownership row and its timestamps,
and the database and API-volume markers survived upgrade and API replacement.
The two newly added ownership columns were null on the retained fixture row.

The verified backup recovered the prior schema and ownership row under the
original signed image on distinct volumes. A post-backup table added in the
upgraded installation was absent in recovery. Recovery writes survived restart
and left the upgraded installation's markers unchanged. An authenticated
synthetic speech turn passed through local Whisper in each of the original,
upgraded and recovered installations. The disposable projects were removed.

This Windows result covers the exact portable image pair and standard Compose
profile. It used no external integration credentials. AVX2 cross-version
recovery, external integrations and physical robot acceptance remain separate.

To repeat the migration check from `OpenJibo` on Windows, select the local Docker
Desktop Linux context and cache both exact digests first:

```powershell
py -3 -I -B scripts/cloud/verify-runtime-migration-upgrade.py `
  --baseline-release runtime-preview-41757874916 --cpu-profile portable `
  --candidate ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a
```

The check compares files in stopped inspections. Keep the verified backup
and follow the separate-volume restore procedure if recovery is needed.

The local `windows-portable-signed-upgrade-recovery.zip` contains the two
redacted results and fixture source. Its SHA-256 is
`66afa0b23e41f9218badc2a2a04db8bdef0fde0fcb92de8a25568738f752cc02`.

### Linux x64 audio candidate upgrade and recovery

Both `runtime-preview-41768412801` profiles were upgraded in disposable Linux
x64 Compose projects to local `linux-x64` application builds using the audio
FFmpeg profile. The candidate build source was
`f4f7db570fbf191f0672deb1a65a8ed9459969ee`. The identifiers below refer to
local image IDs, which cannot be used to pull an image from the registry.

| CPU profile | Published predecessor digest | Local candidate image ID |
| --- | --- | --- |
| Portable | `sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a` | `sha256:a0c3c71af13843eb7832694d0cc6596fe7d2f9de5af95c800af0a426b47c5348` |
| AVX2 | `sha256:0751de785ba77dd15725ba76ec5cee6c83624b1946c03eab6c212f64205abe92` | `sha256:c6f5f5a8e5aa8f9f1339974fe0de35bfa1f6ae2a2df3c16ad9d7348f3d2b3564` |

For each profile, the backup helper captured and verified both PostgreSQL
dumps, the API data archive and the synthetic configuration. All 19 historical
SQL files matched the predecessor byte for byte. The state migration ledger
advanced from 18 to 19 entries, while the memory ledger stayed at 3. The
upgraded API accepted the original synthetic account and preserved the
database and volume markers. Recorded speech returned the expected phrase
through local Whisper over the robot Listen socket.

Recovery restored the verified backup into separate API and database volumes,
then brought up the original signed image. The original state ledger, account
and volume marker returned, the account created after backup was absent, and
the recorded speech probe passed again. Writes in recovery left the upgraded
installation unchanged. The earlier CRLF candidate failed migration validation
and was excluded from this result. The disposable projects were removed after
the trial.

The private run evidence archive `linux-x64-preview-upgrade-recovery.zip` has
SHA-256 `e6220b63c3d328c8d661eb4d77238dad063b8b9fe5934dc098aed75ada9e8422`.
These results qualify the exact image pairs under synthetic traffic. External
integrations, physical robots and any future published digest require separate
acceptance.

### Earlier signed preview rehearsal

Both exact profiles passed on native Ubuntu 24.04.5 x86_64 with an i5-8250U/8GB,
Docker 29.8.2 and Compose 5.6.0. The source installation used
[`runtime-preview-38165346370`](guarded-source-preview-publication-20261011.md),
source `b9dd0de89dfdb7bea558c2ae0923eefd50758b52`. The target used
[`runtime-preview-41729015780`](durable-runtime-preview-20261103.md), source
`ac0b30b11025944cb0e88d4a3437c39f07307a8d`. Both packages underwent actual
source-bound signed preparation; no signature or manifest overrides were used.

| Profile | Passed checks | Old / upgraded / restored recorded turn times, ms |
| --- | ---: | --- |
| Portable | 55 | 6,896 / 6,445; 6,266 / 6,307; 5,584 / 6,588 |
| AVX2 | 52 | 624 / 506; 595 / 546; 638 / 511 |

All 12 synthetic recorded turns returned the expected cloud-version transcript
and instruction with Azure Speech disabled. These are bounded fixture times,
not an SLA. Both upgrade paths preserved three original device IDs, canonical
robot IDs, creation timestamps, loop associations, primary selection, personal
memory and encrypted integration credentials. The API was actually replaced
with the target digest, using the original volume and keys; a subsequent
down/up replaced it again and retained identities and credentials.

Old-image recovery used fresh, distinct API and database volumes and the
pre-upgrade backup. An independent read-only audit compared both the upgraded
and recovered databases with the archived device/loop rows. Canonical IDs,
original timestamps and primary flags matched. Ciphertext read back from both
stopped APIs matched the original export. The old runtime read restored
credentials, while the current runtime refused wrong keys without changing
bytes and then read the original secret and feed with the correct keys.
Credential probes injected only a small helper executable and used each
image's shipped production assemblies and dependency/runtime configuration;
they did not replace the persistence library. No real integrations were called.

The old image returned `Loop scope was not found` on each first fresh synthetic
registration after committing the device/loop rows. Retries succeeded after
those rows were independently checked. This is retained as an old-version
registration finding, not counted as a successful first-attempt OOBE deployment.
Harness corrections for missing preflight input, speech identity naming, image
assembly layout and an assumed image environment variable also retained their
original failure logs and resumed existing state without resetting data/keys.
The portable count includes three additional resume-health checks.

All new services are stopped with private keys, volumes, original exports and
backups retained. All 18 previously running containers remained running without
restart. Only redacted metadata was copied from the host. The release's
[supplemental upgrade/recovery report](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41729015780/upgrade-recovery-acceptance.json)
and `UPGRADE-RECOVERY-SHA256SUMS` preserve these observations. These supplemental
records are not additional signed attestation subjects. Original release assets,
image digests, default selectors and deployments are unchanged.

This guide does not certify general upgrade compatibility,
owner isolation, physical OOBE deployment, robot playback or stable release
readiness. A synthetic credential read is not an end-to-end Home Assistant or
calendar integration test.

### Correction: the old API's default integration-file directory

The standard image resolves its unset integration path from the API assembly's
`AppContext.BaseDirectory`, so the legacy path is
`/app/api/App_Data/user-integrations.json`. The shell working directory `/app`
does not determine this default. The earlier rehearsal injected a valid
encrypted fixture under `/app/App_Data` and read it through persistence helpers;
that did not prove the old API loaded its default file. Its export/staging and
store-compatibility results remain bounded to that supplied fixture.

A fresh portable correction rehearsal used the exact old
`runtime-preview-38165346370` package and current
`runtime-preview-41757874916` image. The old API itself created and read a link
through real HTTP/WebSocket routes with an unset persistence path. Export from
`/app/api/App_Data` succeeded; the previously documented `/app/App_Data` path
was absent. Staging was byte-identical, overwrite refusal and full backup
verification passed, and the upgraded API read the original link and command
secret after a fresh code login. All 19 checks passed. The new services stopped
with keys, exports, backup and volumes retained; all 18 older running containers
remained running without restart. No physical robot or production cloud changed.

Local redacted evidence is under
`artifact-output/legacy-integration-path-evidence-20261103/`. This corrected
portable API/default-path check does not add AVX2, physical, all-version upgrade
or rollback certification. Existing signed ZIPs and historical evidence assets
remain unchanged; follow the corrected current guide before operating them.
