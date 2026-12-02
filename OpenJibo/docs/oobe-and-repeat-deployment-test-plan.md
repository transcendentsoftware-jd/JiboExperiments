# OOBE and repeat deployment laboratory plan

Use this plan to track first deployment and repeat deployment on the study
unit against its own recorded baseline. Keep firmware qualifications scoped
to the exact tested runtime and configuration.

| Role | Current status | Initial purpose |
| --- | --- | --- |
| Existing robot | Available; established user configuration | Preserve as regression control for current voice, games and normal operation |
| A (OOBE study unit) | Intake backup and checksum recorded privately; SSM 3.8.3 Welcome and Wi-Fi studies completed with rollback | Finish local setup acceptance before first provider provisioning |
| B (reserve reference) | Intake and test evidence pending | Preserve an independent baseline |

Use private lab labels for serial/identity associations. Public reports contain
only case IDs, release/source pins, redacted outcomes and evidence hashes. Do not
publish credential files, keys, Wi-Fi details, raw identity or personal captures.

## Intake before provisioning

For each incoming unit, record arrival, reported/observed condition, initial
screen/OOBE behavior and whatever release information is accessible without
changing state. Do not assume the two devices have identical images or untouched
provisioning merely because their seller descriptions match. Retain the first
baseline before network enrollment, conversion, updater use or reset testing.

Acquire and verify device-specific calibration/storage recovery evidence through
an admitted read-only path before any proposed device mutation. Associate hashes,
sizes, partition layout and release evidence privately with the correct unit.
Do not use A's calibration, credentials or recovery image as B's baseline. Unknown
layouts/features stop that profile's admission; do not guess GPT labels or mounts.

## Ordered acceptance cases

| Case | Platform/device | Evidence required |
| --- | --- | --- |
| HOST-01 | Fresh isolated server | Source/image/config pins, explicit Linux engine/CPU, secrets initialized once, database migration/health and selected endpoint observations |
| HOST-02 | Same server, repeat startup | Same encryption keys, data volumes and selected image; migration ledger and existing ownership/state survive; no duplicate records |
| HOST-03 | Separate restore rehearsal | Database and matching encryption material restored into a new isolated project; verify state and keep the original intact |
| HOST-ARM64-01 | Physical Raspberry Pi running 64-bit Linux | Record board, RAM, OS, native Docker engine and exact source revision. Run HOST-01 through HOST-03 and the synthetic socket and local speech probes on the same board. |
| HOST-MAC-INTEL-01 | Physical Intel Mac | Linux/amd64 Docker engine and image. Run HOST-01 through HOST-03 on this Mac. |
| HOST-MAC-ARM64-01 | Physical Apple Silicon Mac | Native terminal and Linux/arm64 Docker engine and image. Run HOST-01 through HOST-03. Record any emulated result separately. |
| OOBE-01 | A initial baseline | Observed installed release, mode, partition/filesystem mapping and device-specific recovery checks; no invented credential region |
| WELCOME-01 | A local welcome and Wi-Fi | Welcome once per boot across two boots; input at the actual touchscreen size; Cancel after address assignment and before the DHCP handoff; verify return to the Wi-Fi and boot baselines |
| OOBE-02 | A first provisioning | Owner/loop/robot association, issued credentials/tokens, selected API/Hub/DNS/TLS route, normal-mode transition and speech; exact logs/readback hashes |
| OOBE-02A | Offline target and recovery binding | An explicit prepared target or recovery reference cannot be replaced at setup or reconnect. A mismatch returns 409 before the device or loop changes. The original preparation still works. |
| OOBE-02B | Offline interrupted setup and reconnect | Interrupt registration after loop creation. Restart the protocol service against the retained fixture store, prepare again, and finish with the same device, loop, target and recovery reference. The old token is refused. A fresh synthetic connection observation is required for the proof check. |
| OOBE-03 | A interrupted/retried provisioning | Bounded failure/retry behavior; no duplicate ownership/loop/robot, partial secrets or false completion; retain the incomplete attempt |
| REPEAT-01 | A same-target deployment repeat | Identity/ownership and calibration preserved, no unintended key rotation or duplicate enrollment; already-matching configuration treated explicitly |
| REGRESSION-01 | Existing robot | Current voice/socket/game behavior compared with its original baseline; track Word of the Day final blue-ring/no-input sound separately |
| OOBE-04 | B independent first deployment | Repeat the admitted first-deployment procedure from B's own baseline; verify the result without importing A's identity/recovery material |
| MULTI-01 | A/B/existing across selected instances | Issued-token client isolation, concurrent sockets, ownership boundaries and credential separation; tokenless one-client mode cannot qualify this case |
| RECOVERY-01 | A later dedicated recovery/reset window | Verified rollback/restore procedure and retained baseline first; explicitly scoped reset/write/readback evidence rather than assuming a deployment repeat means wipe |

Start with A and preserve B as a reference. Keep the existing robot's functioning
configuration as the control. Do not run a reset just to make a repeat-start test
look like OOBE. Server restart, same-target reconfiguration, version update,
provider switch, factory reset and recovery are different cases.

The earlier study verified Welcome on two boots, manual launch of the image
skill, and restoration of the Wi-Fi profile and address baseline. Record
the larger touch controls and keyboard responsiveness against the exact
Welcome package under test. Close WELCOME-01 with the redacted Cancel receipt
and rollback result. Track account setup, credential issuance and speech
under OOBE-02.

### WELCOME-01E · Wi-Fi dropdown

The dropdown was skipped in the Welcome 0.2.6 study run. Carry this case into
the next Welcome trial and record the archive SHA-256 with the result.

1. On the study unit, open Wi-Fi setup. Look at the text in the closed
   selector, then open the native menu and look at the option text and row
   spacing.
2. Scroll if several networks are visible. Select a long network name if
   available and confirm the field shows the selected network. Leave Connect
   untouched. Record whether the rows can be tapped reliably.
3. Follow the trial rollback and record whether the stock waiting screen
   returned and cleanup reported `registryAndFilesRestored: true`.

The offline 0.2.6 preview showed 24-pixel computed option and control text
and a 60-pixel closed control at 640 × 288 and 800 × 480. Selecting a long
name cleared and masked the previous passphrase without starting a join.
The native Jibo popup row height and fingertip accuracy remain open.

### HOST-ARM64-01 · Physical hardware

From `OpenJibo` in the trusted source checkout, run
`python3 -B scripts/cloud/inspect-openjibo-host.py --native-arm64-source --json`.
Retain that receipt with the board model, RAM, OS version and storage type.
Use the [source startup instructions](self-hosted-runbook.md#3-build-and-start-the-stack)
and [separate-volume restore procedure](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation).
Record initial build time, available disk space, PostgreSQL and API health,
and whether the repeat launch reused the image. Use the synthetic socket and
speech commands from the [native workflow](../../.github/workflows/openjibo-speech-build-preview.yml)
with the test server's loopback port. Verify that the transcript came from
local Whisper and record the FFmpeg profile. Keep the test server isolated
from both robots. Hosted ARM64 runner results are a separate record.

### HOST-MAC-INTEL-01 and HOST-MAC-ARM64-01 · Physical macOS

Run Intel and Apple Silicon independently. Record the Mac model, RAM, macOS
version, shell architecture, Docker Desktop version, selected engine and Linux
image architecture. On Apple Silicon, use a native terminal and check
`sysctl -n hw.optional.arm64` and `uname -m`. A translated terminal or an
amd64 image is an emulation result and does not qualify native ARM64. A
hosted Linux ARM64 result does not qualify either Mac case.

### Isolated source startup and repeat

Use these Bash commands for the Mac cases and the Raspberry Pi source case.
Run them from a trusted JiboExperiments Git checkout at the revision selected
for the test. Open a fresh Bash shell and select your local Linux Docker
engine. The test uses a separate project, source image tag and loopback port.
Leave the robots disconnected from this test stack.

```bash
set -euo pipefail
umask 077
checkout=$(git rev-parse --show-toplevel)
revision=$(git -C "$checkout" rev-parse HEAD)
docker info --format '{{.OSType}}/{{.Architecture}}'
if env | grep -E '^(COMPOSE_|OPENJIBO_|OpenJibo__)' >/dev/null; then
    printf '%s\n' 'Open a fresh shell without Open Jibo or Compose overrides.' >&2
    exit 1
fi
work=$(mktemp -d "${TMPDIR:-/tmp}/openjibo-host.XXXXXXXX")
git -C "$checkout" archive "$revision" OpenJibo | tar -xf - -C "$work"
cd "$work/OpenJibo"
printf '%s\n' "$revision" > "$work/source-revision.txt"
case "$(uname -s)/$(uname -m)" in
    Darwin/x86_64)
        if [ "$(sysctl -n hw.optional.arm64 2>/dev/null || printf 0)" = 1 ]; then
            printf '%s\n' 'Open a native Apple Silicon terminal.' >&2
            exit 1
        fi
        expected_arch=amd64
        python3 -B scripts/cloud/inspect-openjibo-host.py --json > "$work/host.json"
        ;;
    Darwin/arm64)
        expected_arch=arm64
        host_result=0
        python3 -B scripts/cloud/inspect-openjibo-host.py --json > "$work/host.json" || host_result=$?
        test "$host_result" = 0 || test "$host_result" = 2
        ;;
    Linux/aarch64)
        expected_arch=arm64
        python3 -B scripts/cloud/inspect-openjibo-host.py --native-arm64-source --json > "$work/host.json"
        ;;
    *)
        printf '%s\n' 'Use a physical Mac or a Linux ARM64 test host.' >&2
        exit 1
        ;;
esac
python3 - "$work/host.json" "$expected_arch" <<'PY_HOST'
import json, sys
with open(sys.argv[1], encoding="utf-8") as stream:
    report = json.load(stream)
assert report["hostArchitecture"] == report["engineArchitecture"] == sys.argv[2]
assert report["engineOs"] == "linux"
for check in report["checks"]:
    experimental_mac = report["hostOs"] == "macos" and sys.argv[2] == "arm64"
    if experimental_mac and check == {"name": "preview-architecture", "status": "unvalidated"}:
        continue  # The generic checker has no macOS ARM64 acceptance claim.
    assert check["status"] == "ok", check["name"]
PY_HOST

export COMPOSE_PROJECT_NAME="openjibo-host-$(openssl rand -hex 6)"
source_tag=$COMPOSE_PROJECT_NAME
export OPENJIBO_RUNTIME_IMAGE="openjibo-cloud:$source_tag"
if docker image inspect "$OPENJIBO_RUNTIME_IMAGE" >/dev/null 2>&1; then
    printf '%s\n' 'The generated test image tag is already in use.' >&2
    exit 1
fi
trial_port=18081
overlay=scripts/cloud/compose-speech-audio-candidate.yml
python3 - "$overlay" "$trial_port" <<'PY_PORT'
from pathlib import Path
import socket, sys
path = Path(sys.argv[1])
port = int(sys.argv[2])
with socket.socket() as check:
    check.bind(("127.0.0.1", port))
original = b"127.0.0.1:8080:8080"
overlay = path.read_bytes()
assert overlay.count(original) == 1
path.write_bytes(overlay.replace(original, f"127.0.0.1:{port}:8080".encode()))
PY_PORT
export COMPOSE_FILE="docker-compose.yml:$overlay"
export COMPOSE_PROFILES=self-hosted
OPENJIBO_POSTGRES_PASSWORD=$(openssl rand -hex 24)
export OPENJIBO_POSTGRES_PASSWORD
test -z "$(docker ps -aq --filter "label=com.docker.compose.project=$COMPOSE_PROJECT_NAME")"
test -z "$(docker volume ls -q --filter "label=com.docker.compose.project=$COMPOSE_PROJECT_NAME")"
bash scripts/cloud/initialize-openjibo-compose-env.sh
docker compose config --format json | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
ports = services["api"]["ports"]
assert len(ports) == 1
assert ports[0]["host_ip"] == "127.0.0.1"
assert str(ports[0]["published"]) == sys.argv[1] and ports[0]["target"] == 8080
assert not services["postgres"].get("ports")
assert services["api"]["image"] == services["migrate"]["image"] == sys.argv[2]
' "$trial_port" "$OPENJIBO_RUNTIME_IMAGE"
printf '%s\n' "$COMPOSE_PROJECT_NAME" > "$work/project.txt"
printf 'Private evidence directory: %s\n' "$work"
```

Review `host.json` before starting. The selected engine and the intended
test image should be `linux/amd64` for Intel and `linux/arm64` for Apple
Silicon and Raspberry Pi. If loopback port 18081 is in use, set a free port
in `trial_port` before running the preparation block. If the
Compose check fails, resolve the tooling or configuration issue before
starting services.

Run the following in the same shell. It records both migration ledgers and
adds one synthetic marker to each database. It then recreates the containers
using the same image and volumes and checks that the environment, records,
and ledgers survived.

```bash
wait_for_health() {
    for attempt in {1..50}; do
        if curl -fsS --max-time 3 "http://127.0.0.1:$trial_port/health" > /dev/null; then
            return 0
        fi
        sleep 2
    done
    return 1
}
database() {
    docker compose exec -T postgres psql -X -qAt -v ON_ERROR_STOP=1 -U openjibo -d "$1" -c "$2"
}
ledger() {
    database "$1" 'SELECT scriptname, checksum, appliedutc FROM openjiboschemamigrations ORDER BY scriptname;'
}
image_id() {
    docker inspect "$(docker compose ps -q api)" --format '{{.Image}}'
}
verify_migrator() {
    test "$(docker inspect "$(docker compose ps -aq migrate)" --format '{{.Image}}/{{.State.ExitCode}}')" = "$1/0"
}

bash scripts/cloud/invoke-openjibo-self-hosted-stack.sh --run-migration --source-tag "$source_tag"
wait_for_health
first_api=$(docker compose ps -q api)
first_postgres=$(docker compose ps -q postgres)
first_image=$(image_id)
verify_migrator "$first_image"
test "$(docker image inspect "$first_image" --format '{{.Os}}/{{.Architecture}}')" = "linux/$expected_arch"
docker image inspect "$first_image" --format '{{.Os}}/{{.Architecture}} {{.Id}}' > "$work/image.txt"
openssl dgst -sha256 .env > "$work/environment-before.sha256"
for db in openjibo_state openjibo_memory; do
    ledger "$db" > "$work/$db-before.txt"
    test -s "$work/$db-before.txt"
    database "$db" "CREATE TABLE host_rehearsal_marker (value text primary key); INSERT INTO host_rehearsal_marker VALUES ('$db');"
done

docker compose down
bash scripts/cloud/invoke-openjibo-self-hosted-stack.sh --run-migration --skip-build --source-tag "$source_tag"
wait_for_health
test "$(docker compose ps -q api)" != "$first_api"
test "$(docker compose ps -q postgres)" != "$first_postgres"
test "$(image_id)" = "$first_image"
verify_migrator "$first_image"
openssl dgst -sha256 .env > "$work/environment-after.sha256"
cmp "$work/environment-before.sha256" "$work/environment-after.sha256"
for db in openjibo_state openjibo_memory; do
    ledger "$db" > "$work/$db-after.txt"
    cmp "$work/$db-before.txt" "$work/$db-after.txt"
    test "$(database "$db" 'SELECT value FROM host_rehearsal_marker;')" = "$db"
done
printf '%s\n' 'Fresh and repeat startup passed'
```

Follow the [separate restore procedure](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation)
with a second Compose project and loopback port, for example 18082. In the
restored project, verify the migration ledgers and both synthetic markers.
Change one synthetic value in the restored project and verify that the
original retained its value. Record whether the API and both database
volumes restored and whether the synthetic socket and local speech
checks passed with fixture-only credentials. If a capability was skipped, record it as pending. Retain only
redacted results for sharing. For cleanup, pass the project name, project
directory, environment file and both Compose files explicitly to `docker compose`
before running `--profile self-hosted down`. Use the values from each project
and check that the names differ. The original shell exports its project name,
so changing directories alone can still select the original stack. Both
projects' volumes remain available for review.


## Rehearse provisioning against a verified backup

On Ubuntu, use the [offline provisioning lab](../robot/startup-launcher/OFFLINE-PROVISIONING.md).
The [ZIP builder](../robot/startup-launcher/build-offline-provisioning-lab.py)
reproduces the v3 archive with SHA-256
`e8cc6b0d20e55d78f43cc8197610230028f2678d462a38eab4b5d025cb2de76b`.
The [backup rehearsal runner](../robot/startup-launcher/rehearse-study-backup.sh)
takes the backup path, its verified SHA-256, the v3 ZIP path, and its SHA-256
in that order. Add `--inspect-ssm` before the image path to record the SSM
version and file hashes from the retained services partition in
`ssm-baseline.json`. That receipt identifies the saved software before any
live trial. Keep the image, credential journal and receipts private.

This fresh OOBE profile expects `/etc/jibo-server-service.json` on the
`services` partition and `/jibo/mode.json` on `var`, with Jetstream config
and credentials absent from their expected locations. The runner reads from
a read-only loop without mounting the image. It prepares `issued.json` with
synthetic credentials, applies it to a detached copy, rolls back on exit, and
checks the raw backup SHA-256 again after cleanup. The second hash requires
another full read of the backup.

Use Ubuntu with Bash, Python 3, GitHub CLI and the `sudo`, `losetup`,
`lsblk`, `udevadm` and `debugfs` tools. If you previously mounted the backup,
leave the mount directory in all terminals and unmount it normally before
proceeding. For a busy mount, inspect the exact mountpoint with
`findmnt --mountpoint` and `sudo fuser -vmM`. Both robots can stay disconnected.

Sign in to GitHub CLI to download the kit from the
[verified Ubuntu run](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46852794228).
When prompted, enter the actual backup path on Ubuntu and the SHA-256 from
its verification receipt.

```bash
(
  set -euo pipefail
  umask 077
  read -r -e -p 'Path to the verified raw backup: ' image
  read -r -p 'Backup SHA-256 from the verification receipt: ' image_sha
  test -f "$image"
  [[ "$image_sha" =~ ^[0-9a-f]{64}$ ]]

  kit=$(mktemp -d "$HOME/openjibo-rehearsal-kit.XXXXXX")
  gh run download 46852794228 \
    --repo transcendentsoftware-jd/JiboExperiments \
    --name openjibo-provisioning-rehearsal-kit --dir "$kit"
  (
    cd "$kit"
    printf '%s  %s\n' \
      'e31d8ee3586d3d2ff1453dd2dfa9069b5c0bcc7954cf7099e229abb716623d1f' \
      SHA256SUMS | sha256sum --strict -c -
    sha256sum --strict -c SHA256SUMS
  )
  bash "$kit/run-provisioning-rehearsal.sh" "$image" "$image_sha"
)
```

If the artifact has expired, use the ZIP builder and backup rehearsal
runner linked above from the workflow run's source revision. The wrapper
enables SSM inventory by default.

The [Ubuntu GPT rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46832780812)
used a synthetic image with real read-only loop devices and the exact v3 ZIP.
It restored the original routing and mode files byte-for-byte, removed the
temporary credentials and Jetstream config, reverified the source image hash,
and detached the loop device it opened.

Record `baselineRestored: true`, `rollbackStarted: true`,
`unexpectedChanges: false` and `pendingStagedFiles: 0` from the
`final-status.json` in the private directory the runner prints. Also record
`sourceBackupHashVerified: true` from `source-backup-status.json`. Keep
`issued.json`, the journal and extracted files private. Firmware credential
consumption, reconnect, speech, and the touchscreen dropdown check remain
attended cases.

## Current implementation gaps

The offline AutoMod v2 review requires a credential file containing a matching
region. Fresh OOBE may have missing/empty credentials. AutoMod's separate
`oobe_intake.py` source contract observes absent, empty, blank, partial and populated
fields without establishing factory/OOBE state. See its `Docs/oobe-storage-intake.md`;
the original preview.1 archive does not contain that newer tool. This is intake,
not provisioning: do not relax the credentialed validator, manufacture credentials
or default the region to `api`. Actual firmware/native routing must
determine any region/host policy. The source-documented paths are not a substitute
for the arriving robot's retained mount/release evidence.

The readiness packet observes Docker prerequisites and runtime configuration and
exports a selected isolated target. `/health/self-hosted` does not query the
database or certify migrations, persistence, image provenance or robot protocols.
The existing tokenless compatibility guard admits one client address only. Three
robots require issued-token acceptance or deliberately separate isolated servers.

## Server setup retry behavior

The server accepts explicit setup/reconnect tokens only when issued by
`PrepareRobot`. Legacy tokenless setup is a separate compatibility path; its
implicit state cannot be presented as a prepared token. A successful first setup
binds the completed token to that device. A first-setup planning alias remains
compatible; attempts to move a completed token to another device are rejected.

Verified serial conflicts are checked before registration or loop mutation.
Completion is recorded only after the synchronous registration operations succeed.
Existing state-store loop reuse is retained for fresh tokens and retries. OOBE
operations are serialized inside the service singleton, including status/proof
observations; this is not a cross-instance lock or database transaction. A storage
failure can leave partial registration/loop records even though the token remains
incomplete. Preserve the failed attempt, then reconcile/retry; do not call this an
atomic rollback or a completed provisioning result.

The first robot can replace the synthetic bootstrap primary. Onboarding another
robot preserves an established primary/profile/people graph and updates only the
selected registration. Prepared connection proof requires the exact device record;
it cannot borrow the primary or a matching friendly name. These server-state tests
use synthetic identities. They do not establish owner authorization, credential
issuance/isolation, physical identity, native OOBE compatibility or a working robot
connection. Tokens are in-memory and expire; server restart requires a new prepare.

PostgreSQL must persist the explicit primary selection made by `UpdateRobot`;
ordinary registration upserts preserve that selection. Automatic owner/robot
members use distinct member IDs for each new loop, while their `AccountId` fields
retain the owner/robot association. Account identity is not a globally reusable
loop-member ID. Database integration cases exercise first OOBE setup, additional
robots, repeat preparation and rehydration through independent state facades.
Existing partial loops from failed older attempts require inspection/reconciliation;
these changes do not silently repair historical records or add a transaction
covering all provisioning operations.

## Run records and promotion

For every attempt retain a unique case/attempt ID, robot role, source/image and
configuration pins, input/output hashes, start/finish times, expected/observed
state, failure point and recovery disposition. Preserve failed attempts. A retry
does not erase a failure; a pass on A does not qualify B or a different firmware.
Each result stays pending until its specific evidence exists.

No physical execution window is opened by this document or by purchasing the
devices. Arrival is not a scheduled task or permission to alter the current robot.
CI uses disposable synthetic state; its volume-destroying teardown is not a real
installation upgrade/rollback command. Never apply that teardown to the lab's
retained data. Only promote support claims for the exact host, runtime and robot
release combinations actually exercised with recovery evidence.
