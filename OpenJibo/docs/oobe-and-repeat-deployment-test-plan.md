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
| HOST-03 | Separate restore rehearsal | Verified backup, distinct database and API volumes, both databases and media restored, matching keys, recovered writes survive restart, and original state stays unchanged |
| HOST-ARM64-01 | Physical Raspberry Pi running 64-bit Linux | Record board, RAM, OS, native Docker engine and exact source revision. Run HOST-01 through HOST-03 and the synthetic socket and local speech probes on the same board. |
| OOBE-01 | A initial baseline | Observed installed release, mode, partition/filesystem mapping and device-specific recovery checks; no invented credential region |
| WELCOME-01 | A local welcome and Wi-Fi | Welcome once per boot across two boots; input at the actual touchscreen size; Cancel after address assignment and before the DHCP handoff; verify return to the Wi-Fi and boot baselines |
| OOBE-02 | A first provisioning | Owner/loop/robot association, issued credentials/tokens, selected API/Hub/DNS/TLS route, normal-mode transition and speech; exact logs/readback hashes |
| OOBE-02A | Offline loop, target and recovery binding | Attempts to replace a selected loop, an explicit prepared target or a recovery reference return 409 before the device or loop changes. A completed token preserves the effective registration host across later request hosts. The original setup or retry still works. |
| OOBE-02B | Offline interrupted setup and reconnect | Interrupt registration after loop creation. Restart the protocol service against the retained fixture store, prepare again, and finish with the same device, loop, target and recovery reference. The old token is refused. A fresh synthetic connection observation is required for the proof check. |
| OOBE-03 | A interrupted/retried provisioning | Bounded failure/retry behavior; no duplicate ownership/loop/robot, partial secrets or false completion; retain the incomplete attempt |
| REPEAT-01 | A same-target deployment repeat | Identity/ownership and calibration preserved, no unintended key rotation or duplicate enrollment; already-matching configuration treated explicitly |
| OTA-01 | A separate attended Startup OTA trial | Match the SSM profile and signed offer to A's recorded baseline. Require both display observations within one launch before confirming. |
| OTA-02 | A separate attended OTA recovery trial | Verify the old renderer exited, the original waiting screen returned, and the pinned baseline is selected. Record low-storage recovery and a newer-offer retry as separate results. |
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

### OTA-01 and OTA-02 · Startup confirmation and rollback

Use the [Startup OTA lab](robot-build-and-ota-plan.md#reproducible-startup-ota-lab)
to verify the exact source bundle and detached publisher signature before an
attended run. Keep the eligible starting version, package and baseline
digests, and the authorized trial scope with the receipt.

1. For OTA-01, correlate the skill window load and the original waiting
   window's hide event to one launch. Confirm the candidate only after both
   observations are current and within the same deadline.
2. For OTA-02, record the system boot, launch ID, PID and kernel start time
   of the old skill process. Arm the waiting-window observer while the
   reviewed waiting document is hidden. Do both before invalidating the launch.
3. Verify that late health from the old launch fails and that its process
   exits. Verify the waiting document's show event and ask its owner for a
   fresh recheck over the trusted local channel after verifying the selected
   baseline bytes. Record separate outcomes for display, process exit,
   and package selection. A reply from an earlier request cannot close the
   current attempt.
4. Keep low-storage recovery as a separate result. Use the detached
   injected-write fixture first. For a later approved study fault test,
   record the target filesystem and fault boundary, the baseline readback,
   retirement of the failed sequence, and fresh admission for a newer
   signed offer after capacity is restored.

Keep raw process/window evidence private. The detached rehearsal can validate
the receipt and modeled behavior. Native SSM and physical storage results
are pending until these observations are collected on the study unit.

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
another full read of the backup. The current source runner checks for a
read-only whole-image loop with 512-byte logical sectors. It verifies that a
loop it opened is no longer associated with the backup before writing a
receipt. An existing compatible loop is left attached and rechecked.

Use Ubuntu with Bash, Python 3, GitHub CLI and the `sudo`, `losetup`,
`lsblk`, `udevadm` and `debugfs` tools. If you previously mounted the backup,
leave the mount directory in all terminals and unmount it normally before
proceeding. For a busy mount, inspect the exact mountpoint with
`findmnt --mountpoint` and `sudo fuser -vmM`. Both robots can stay disconnected.

Sign in to GitHub CLI to download the kit from the
[verified Ubuntu run](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/47291529418).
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
  gh run download 47291529418 \
    --repo transcendentsoftware-jd/JiboExperiments \
    --name openjibo-provisioning-rehearsal-kit --dir "$kit"
  (
    cd "$kit"
    printf '%s  %s\n' \
      '42ba7610c0017a82e2874fcd0b8f9fae4f880148de7490b9068498035d4d4dfa' \
      SHA256SUMS | sha256sum --strict -c -
    sha256sum --strict -c SHA256SUMS
  )
  printf 'Verified kit directory: %s\n' "$kit"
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

Keep `rehearsal-receipt.json` from the private directory and record its printed
`Rehearsal receipt SHA-256` separately. If you requested SSM inventory, keep
`ssm-baseline.json` alongside it. Older kits may have individual apply, status
and source-backup receipts instead.

To review a transferred receipt, use the verified kit directory printed by
the setup command. This step uses the saved receipt and independently retained
digests. It works offline and needs neither the backup image nor sudo.

```bash
(
  set -euo pipefail
  umask 077
  read -r -e -p 'Verified kit directory: ' kit
  read -r -e -p 'Transferred rehearsal-receipt.json path: ' receipt
  read -r -p 'Receipt SHA-256 printed by the rehearsal: ' receipt_sha
  read -r -p 'Verified source backup SHA-256: ' backup_sha
  read -r -e -p 'Transferred ssm-baseline.json path (optional): ' inventory

  (
    cd "$kit"
    printf '%s  %s\n' \
      '42ba7610c0017a82e2874fcd0b8f9fae4f880148de7490b9068498035d4d4dfa' \
      SHA256SUMS | sha256sum --strict -c -
    sha256sum --strict -c SHA256SUMS
  )
  args=(--verify-receipt "$receipt" "$receipt_sha" "$backup_sha")
  if [[ -n "$inventory" ]]; then args+=("$inventory"); fi
  bash "$kit/run-provisioning-rehearsal.sh" "${args[@]}"
)
```

Expect `receiptVerified: true` and `baselineRestored: true`. When you supply
the inventory file, require `ssmInventoryVerified: true`. The
`ssmInventoryComplete` field reports whether the inventory includes the
version and all three file records. Verification checks transferred
evidence against the retained pins. Native behavior still requires a
separate study test.

Keep the receipts, issued credentials, journal, and extracted files private.
The rehearsal uses synthetic credentials. Firmware credential consumption,
reconnect, speech, and the touchscreen dropdown check remain attended cases.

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
compatible. A prepared token keeps its selected loop across setup and retry,
including a loop allocated by the first successful setup. After completion it
also keeps the effective host used in the saved registration. This applies
when developer mode inferred its host from the original setup request.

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
