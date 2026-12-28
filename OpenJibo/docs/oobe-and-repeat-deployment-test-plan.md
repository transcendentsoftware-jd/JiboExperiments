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
| HOST-04 | Supported version-pair upgrade and recovery | Pin both image identities and CPU profile. Preserve historical SQL bytes, verify the backup before upgrading, exercise the original state and synthetic speech on the candidate, and recover the prior state and speech in a separate project on the original image. |
| HOST-WIN-AVX2 | Windows x86-64 and local Docker Desktop Linux engine | Verify AVX2 in the actual daemon, signed starter preparation, launcher startup, repeat startup and separate-volume restore with synthetic speech on the retained installation. |
| HOST-ARM64-01 | Physical Raspberry Pi running 64-bit Linux | Record board, RAM, OS, native Docker engine and exact source revision. Run HOST-01 through HOST-03 and the synthetic socket and local speech probes on the same board. |
| OOBE-01 | A initial baseline | Observed installed release, mode, partition/filesystem mapping and device-specific recovery checks; no invented credential region |
| WELCOME-01 | A local welcome and Wi-Fi | Welcome once per boot across two boots; input at the actual touchscreen size; Cancel after address assignment and before the DHCP handoff; verify return to the Wi-Fi and boot baselines |
| WELCOME-01E | A physical Wi-Fi picker | Swipe without selecting, then select a long SSID with one tap and confirm it stays selected |
| WELCOME-01F | A physical QR editor and keyboard | Keep QR controls visible, verify one character per tap, and verify that selecting another network clears the previous QR draft and passphrase |
| WELCOME-LAB-01 | Detached study runtime in a generic ARMv7 guest | Verify stock Welcome launch, native TLS and all three route channels, reconnect, renderer restart recovery and stock waiting-screen restoration |
| WELCOME-LAB-02 | Detached factory transaction without robot services | Simulate a new boot with SSH and SSM unavailable. Restore factory mode, stock files and metadata from a separate local maintenance process. Verify a second rollback succeeds. |
| WELCOME-LAB-03 | RC2 recovery modules in the detached stock Welcome integration | Distinguish server and Wi-Fi recovery failures after a renderer restart. Keep Connect and Cancel disabled, verify server restoration before Wi-Fi removal, then restore the stock waiting screen and both registries. |
| WELCOME-LAB-04 | RC2 factory candidate in detached stock userspace and a synthetic image fixture | Verify the packaged observer hashes, run two simulated boots, and confirm missing-endpoint recovery. Exercise read-only partition extraction and repeated rollback with an unchanged fixture image. |
| WELCOME-01O | A factory-to-Welcome boot and rollback | Confirm the exact factory baseline and independent recovery first. Verify Welcome on two boots, missing-endpoint recovery, and restoration of the original factory files and mode. |
| OOBE-02 | A first provisioning | Owner/loop/robot association, issued credentials/tokens, selected API/Hub/DNS/TLS route, normal-mode transition and speech; exact logs/readback hashes |
| OOBE-02A | Offline loop, target and recovery binding | Attempts to replace a selected loop, an explicit prepared target or a recovery reference return 409 before the device or loop changes. A completed token preserves the effective registration host across later request hosts. The original setup or retry still works. |
| OOBE-02B | Offline interrupted setup and reconnect | Interrupt registration after loop creation. Restart the protocol service against the retained fixture store, prepare again, and finish with the same device, loop, target and recovery reference. The old token is refused. A fresh synthetic connection observation is required for the proof check. |
| OOBE-03 | A interrupted/retried provisioning | Bounded failure/retry behavior; no duplicate ownership/loop/robot, partial secrets or false completion; retain the incomplete attempt |
| REPEAT-01 | A same-target deployment repeat | Identity/ownership and calibration preserved, no unintended key rotation or duplicate enrollment; already-matching configuration treated explicitly |
| OTA-01 | A separate attended Startup OTA trial | Match the SSM profile and signed offer to A's recorded baseline. Require both display observations within one launch before confirming. |
| OTA-02 | A separate attended OTA recovery trial | Verify the old renderer exited, the original waiting screen returned, and the pinned baseline is selected. Record low-storage recovery and a newer-offer retry as separate results. |
| OTA-02A | Detached study firmware, SSM 3.8.3 | Verify the cold-boot maintenance gate refuses a same-boot start, retires only the exact trial alias before native admission, and restores the stock waiting screen while preserving the spent sequence |
| OTA-03A | Detached firmware 1.9.2, stock ARM Node 6.9.2 and SSM 14.2.9 | Run the shared guard probe and owner-channel preflight. Record the stock boot-entry hash, every known service start path, and which process owns launch admission |
| OTA-03B | Detached firmware 1.9.2, profile-matched cold-boot candidate | Verify same-boot refusal, exact-alias retirement before native admission, the native registry, stock waiting screen, retired sequence, and hook teardown |
| OTA-03 | Detached firmware 1.9.2, SSM 14.2.9, instance-bound same-boot recovery | After launch-specific termination and serialized registry cleanup are available, verify the waiting screen after a controlled crash and capture a fresh receipt for the same launch and boot |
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

The dropdown was skipped in the Welcome 0.2.6 study run. The later Welcome
builds use a larger custom picker. Record the archive SHA-256 and use the
actual touchscreen in the next study.

1. On the study unit, open Wi-Fi setup. Look at the text in the closed
   selector, then open the list and look at the option text and row
   spacing.
2. Swipe down and back if several networks are visible. Confirm the swipe
   scrolls the list without changing the selection. Tap a long network name
   once and confirm the selection is readable and remains for 20 seconds.
   Leave Connect untouched and verify no join starts.
3. Follow the trial rollback and record whether the stock waiting screen
   returned and cleanup reported `registryAndFilesRestored: true`.

The offline 0.2.6 preview showed 24-pixel computed option and control text
and a 60-pixel closed control at 640 × 288 and 800 × 480. Selecting a long
name cleared and masked the previous passphrase without starting a join.
The later 0.2.7 and 0.2.8 VM previews passed with mouse and emulated touch.
Fingertip accuracy and scrolling remain open on the physical display.

### WELCOME-01F · QR and keyboard on the touchscreen

1. Open QR import with the keyboard visible. Type or edit decoded sample WPA QR
   text with the on-screen keys and import it. Verify the focused field receives
   one character per tap, the passphrase is masked, and no join starts.
2. Open QR import again, enter an unsubmitted draft, and switch to another network.
   Verify the QR draft, passphrase and import notice clear. Tap Connect with
   the passphrase empty and verify the inline validation message. Tap Shift
   and type two letters to verify only the first is capitalized.
3. Record missed or duplicate taps, controls clipped by the keyboard, and the
   final cleanup result.

### WELCOME-01O · Factory boot and interrupted recovery

Build the [offline Welcome VM preview](../robot/skills/openjibo-welcome-preview/README.md)
from the repository root before practicing the UI checks, or download the
ZIP and checksum from a successful [Welcome VM preview workflow](../../.github/workflows/openjibo-welcome-vm-preview.yml)
for the revision you are testing:

```sh
python3 -B OpenJibo/robot/skills/openjibo-welcome-preview/build-vm-preview.py openjibo-welcome-0210-rc2-vm-preview.zip
```

Use `py -3 -B` on Windows. The builder prints the ZIP checksum and includes
a manifest for the extracted files. The RC2 archive SHA-256 is
`5d465823e1702cb2f4bc4f5224300f7866101a1ea66d8c47b108bb607432f5a0`.
The RC2 archive runs in a browser with synthetic Wi-Fi and enrollment. Choose
**Rehearse interrupted setup** to test server recovery, Wi-Fi recovery, and
joining only after both have finished. The RC2 form distinguishes the two
failure messages and disables Cancel while startup recovery is pending. The
factory trial still uses its separately pinned package.

The preview workflow also exercises the extracted package in headless Chrome.
Its DOM checks cover the network picker, QR and keyboard interaction, explicit
enrollment, reconnect, interrupted startup recovery, and server rollback
followed by Wi-Fi rollback. Run
the same check on a verified extraction with `--preview` set to the extracted
directory and `--browser` set to a local Chromium executable:

```sh
python3 -I -B OpenJibo/tests/welcome-preview-browser.py \
  --browser google-chrome --preview welcome-0210-rc2-vm
```

This covers the packaged UI with synthetic input. Keep the separate firmware
1.9.2 stock Electron and physical touchscreen checks in WELCOME-01E and
WELCOME-01F.

The RC2 VM ZIP also passed a detached run using the study image's stock ARM
Electron 1.0.1 (Chromium 49.0.2623.75, Node 5.10.0). The actual viewport was
1280 × 721 on Xvfb. After verifying the ZIP and its member checksums, the lab
added a DOM-event driver to a disposable extraction and opened it with
networking isolated. Both restart recovery failures kept the join controls
disabled. Retry restored the baseline and opened the picker. The same run
selected a long SSID, imported the synthetic QR, enrolled, reconnected, and
completed the server and Wi-Fi rollback sequence.
The SHA-256 of the retained receipt and DOM-driver ZIP is
`1a41f308bc6cf3389e7aef06de4bd5efb4454ada9d268630078339cc11e82c5a`.

This run covers the RC2 UI on the older stock renderer. The 1.9.2 renderer
retest, physical touch input, real Wi-Fi and enrollment, factory boot, and
recovery independent of SSH retain their own acceptance cases.

The earlier RC1 VM ZIP SHA-256 is
`8444a22a8e8d8470a4512c8f14831ecc5825fc4b8842f63bb88fba706ca2f536`.
The separate Welcome 0.2.10 RC1 factory package passed two detached stock
SSM 3.8.3 and Electron 1.0.1
userspace starts with simulated boot identities. The packaged helper verified
both starts, missing-endpoint recovery, factory restore, and repeated rollback.
A synthetic provisioning endpoint and lease observer verified explicit
enrollment confirmation, a fresh lease recheck, reconnect status, and server
rollback before Wi-Fi profile removal. Missing or unsafe socket permissions and
unverified recovery kept Wi-Fi setup blocked. A simulated mode-file write
failure interrupted apply and, in a separate run, rollback. Retrying rollback
restored the factory files, permissions and ownership in both cases.

#### Detached recovery evidence

**WELCOME-LAB-01 passed.** The generic ARMv7 guest used study SSM 3.8.3,
Electron 1.0.1 and the stock Node 4.1.2 route client with Welcome 0.2.10 RC1.
Wi-Fi, DHCP, peripherals, credentials and the TLS issuer were fixtures.
After a Listen drop, the renderer showed reconnecting before the fixture
allowed fresh tokens, then returned to ready with all three channels open.
After a renderer restart, the new instance blocked joining until it restored
the provisioning files, then removed the trial Wi-Fi profile. The test
verified channel closure, both stock skill registries, the stock waiting
window and the unchanged guest disk image. The redacted run receipt SHA-256
is `8abc40ce897cfd09c6a6ac5370710f4d6f67fd2efb614d58177f343443dc2f57`.

**WELCOME-LAB-02 passed.** A separate run staged the RC1 factory package in a
disposable ARM userspace overlay and created a separate maintenance namespace
with a different simulated boot identity. It had no TCP listeners, and
Welcome had made no launch attempt. The packaged stock Node transaction
restored the original mode, SSM bytes, ownership and permissions, preserved
the stock configuration, removed the trial files and passed a second
rollback. The redacted receipt SHA-256 is
`e79373689cb7ac9b853292fb4e3cf6373edd16345bc59070d7f62e7432e83cba`.

**WELCOME-LAB-03 passed.** A second generic ARMv7 run used the RC2
`wifi-form.js` and `wifi-setup.js` from revision
`e54516ca1a32af7acb5ad250fd6e8a75c5686799` with the retained native RC1
integration. Stock SSM and Electron launched Welcome. The route client
reconnected over TLS after Listen dropped. After a renderer restart, the
server-side failure left the Wi-Fi profile active and kept joins blocked.
Retry restored the server baseline, then an injected Wi-Fi recovery failure
left the profile in place and showed the separate Wi-Fi recovery message.
Both failure screens kept Connect and Cancel disabled. The next retry cleared
the profile. Teardown verified all channels closed, both stock registries and
the waiting screen returned, and the guest disk image stayed unchanged. The
run receipt SHA-256 is
`b7f7ec8a38b7294aa74275b13aec4b34ac0e1a204219ea45f67e19ed3c5bae25`.
Stock boot on hardware, physical touchscreen and real Wi-Fi retain their own
acceptance checks.

**WELCOME-LAB-04 passed.** The RC2 factory candidate ZIP SHA-256 is
`c24e2de35654415247daa5cb63006688977bc60ee0c8a4a198799eb96cbc3502`.
Its observer refused an altered payload. Stock SSM and Electron opened Welcome
for both simulated boot identities. With the provisioning endpoint missing,
Retry kept Connect disabled and the Wi-Fi helper was never called. Rollback
restored the factory files, mode and metadata, including on a repeat run.
The two-boot receipt SHA-256 is
`8d1e99cc353cafe64a091ef1c12503fb24cfcd9144f4aaef2f606278e3ca52be`.
A separate synthetic GPT image containing the three pinned factory files
exercised the complete checksum and read-only ext4 extraction path. A wrong
checksum was refused. The fixture bytes were unchanged, the loop devices were
detached, and the copy returned to its baseline. The full retained study image
rehearsal and the physical acceptance checks remain open.

For WELCOME-01O, retain separate receipts for the detached image rehearsal and
the recovery method demonstrated on the physical study unit with SSH unavailable.
Record whether that method reaches a maintenance interface, identifies the same
study baseline and supports verification of the original mode and SSM files.
The ARM guest used a generic kernel, and the maintenance namespace was local
to the lab. The physical boot and recovery results remain open.

The physical trial remains open. Verify the retained image with the kit's
detached rehearsal and verify recovery independent of SSH before staging.
Use the factory trial only if preflight admits the exact factory baseline.
On the first boot, run WELCOME-01E and WELCOME-01F. Arm the reviewed
missing-endpoint probe for the second boot. Verify Retry recovery keeps
Connect disabled until the baseline is verified. After rollback, verify the
original factory mode and files. If apply or rollback fails, retain the
status receipt and complete recovery before rebooting.

### HOST-04 · Version-pair upgrade and recovery

Use the [preview upgrade and recovery guide](preview-upgrade-recovery-20261103.md).
Retain the old and candidate image identities, backup manifest checksum, both
migration ledger results, and the socket and recorded-speech results before
declaring a version pair supported. Record the upgrade and the separate restore
as distinct outcomes. Repeat for each supported CPU profile and candidate
digest. The [Windows portable rehearsal](preview-upgrade-recovery-20261103.md#windows-portable-signed-upgrade-and-recovery)
qualifies one pair of published portable digests on Docker Desktop. The Linux
x64 audio results cover the portable and AVX2 local candidate images. Future
published digests require their own checks.

For the reviewed portable pair, verify the [explicit apply command](preview-upgrade-recovery-20261103.md#apply-the-reviewed-portable-stage)
retains the original volume mounts, exits successfully after the migration and
health checks, and refuses to replay an attempted stage.

### HOST-WIN-AVX2 · Windows Docker Desktop

The [runtime compatibility rehearsal](windows-portable-runtime-preview-20261103.md#avx2-runtime-compatibility-rehearsal)
confirmed the CPU flags inside the local daemon, the signed AVX2 starter and
authenticated local speech for the pinned runtime. From `OpenJibo`, use
`py -3 -B scripts/cloud/preflight-whisper-avx2.py --docker-desktop` to repeat
the CPU check with the portable preview already cached. The
[signed launcher rehearsal](windows-portable-runtime-preview-20261103.md#avx2-launch-and-recovery-rehearsal)
passed HOST-01 through HOST-03 for the AVX2 preview on the same Windows host,
including speech after resume and in the recovered installation. Retest with
the exact signed candidate digest and Docker engine when either changes.
Windows portable remains the default installation path.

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

### OTA-02A - Study firmware cold-boot rollback

The candidate in [Startup rollback PR #409](https://github.com/transcendentsoftware-jd/JiboExperiments/pull/409)
passed the detached SSM 3.8.3 rehearsal. The reviewed S78 gate rejected
same-boot maintenance before native admission. With a synthetic previous
boot, it retired the owned alias before System Manager started. The native
registry had no Startup entry, and stock SSM verified the current waiting
screen. The used sequence stayed retired. The study Jibo's installed boot
entry and independent recovery path still require attended qualification.

Keep the gate receipt, native registry snapshot and stock waiting-screen
receipt with the same private attempt record. Record whether recovery used
a pinned renderer exit or a new boot after an unpinned launch. Also verify
restoration of the stock entry and removal of the hooks.

### OTA-03A, OTA-03B and OTA-03 - Firmware 1.9.2

Start OTA-03A in a disposable 1.9.2 lab using the
[pinned handoff](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/77c9833e1cfd2eba31abcd7c9c18bbd2704f3aa9/OpenJibo/docs/startup-1.9.2-maintenance-handoff.md).
Record the probed ARM runtime and retain the owner preflight result,
boot-entry hash and known native start paths. Keep the stock files, raw log
and owner identifiers private.

Keep OTA-03B open until a reviewed 1.9.2 startup entry covers ordinary boot
and service restart. On that candidate, verify that same-boot refusal
preserves the trial alias and a cold start retires only that alias before
the native service starts. Verify the waiting screen and registry under the
1.9.2 owner split. Restore and verify the stock boot entry before removing
the hook directory.

Keep OTA-03 on hold until the supervisor can target the exact launch and
exclude a new launch during registration cleanup. Then use a fresh
lab-only signed offer, record the confirmed launch and boot before
triggering the crash, and verify the same-boot receipt and the display
return. Retain the [earlier signed crash-trial checklist](https://github.com/transcendentsoftware-jd/JiboExperiments/pull/356)
with the historical results. Cold-boot recovery can close OTA-03B once it
passes on 1.9.2. OTA-03 requires its own same-boot receipt.

### OTA-01 and OTA-02 · Startup confirmation and rollback

Use the [Startup OTA lab](robot-build-and-ota-plan.md#reproducible-startup-ota-lab)
to verify the exact source bundle and detached publisher signature before an
attended run. Keep the eligible starting version, package and baseline
digests, and the authorized trial scope with the receipt.

Run the [detached stock runtime probes](robot-build-and-ota-plan.md#stock-startup-ota-adapter) first.
Retain the exact source revision and record the following results separately.

- Stock ARMv7 Node reports `stock-armv7` and `stockTransportConfirmed: true`.
  This verifies the stock runtime with synthetic SSM services.
- Stock Electron reports `stock-armv7-electron`, a separate pinned renderer,
  `initDone`, and both waiting-window transitions.
- Detached native System Manager verifies discovery and launch of the exact
  staged path. In the cold-boot trial, the pre-start gate retires that alias
  before native admission. Retain the renderer or previous-boot proof and
  registry results alongside the display receipt. Record same-boot traces
  separately with their original revision and scope.
- The signed ARMv7 round trip verifies confirmation and rollback of the same
  offer through native System Manager with fixture renderer events. Record
  signature refusal, process exit, registry and baseline hash restoration,
  and rejection of the retired sequence.
- The stock ARMv7 Electron pixel probe passed with OSMesa in the detached
  lab. The combined signed run verified real SSM readiness, `initDone`,
  waiting hide and show events, process exit, and baseline readback after
  same-boot rollback. Body and speech input were simulated in the lab.
  The study trial below repeated the runtime confirmation and rollback checks.

**Study result, December 14, 2026.** The signed Startup 0.3.1 trial started
from the pinned 0.3.0 baseline at sequence floor 0. Stock SSM reported
`candidateConfirmed: true` and `baselineRestored: true` in the same boot.
The final journal was at baseline with floor 1. The stock entries were
restored, the temporary hooks were removed after reboot, and the read-only
post-cleanup preflight matched the reviewed stock profile. The journal was
retained. The operator missed the display transition, so the visual result
is **not observed**. A subsequent trial on this enrollment needs a fresh
signed approval for sequence 2 or higher.

Record a graphics setup failure as blocked before launch. Keep it separate
from a candidate launch failure or rollback failure. Use a detached
loopback-only lab and a disposable signing fixture for the retry.

1. For OTA-01, correlate the skill window load and the original waiting
   window's hide event to one launch. Confirm the candidate only after both
   observations are current and within the same deadline.
   Before issuing the run command, put the study display in view and have the
   operator ready to watch after entering the SSH password. The terminal
   emits `watchScreen: true` immediately before calling the runner. Watch for
   the Open Jibo Startup screen, then keep watching until the original stock
   waiting screen returns. Record both visual observations separately from
   the runtime receipt, and mark either missed observation as not observed.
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

Before admitting an attended offer, compare the study unit’s UTC clock with
the trusted signing host and record both timestamps and the signed expiry.
Repeat the comparison after a reboot if the trial includes one. Resolve an
unknown or incorrect clock before accepting an offer. Use the detached clock
fixture for the expiry boundary. It verifies refusal to confirm when an offer
expires during startup, successful rollback, and sequence retirement after
the clock moves back.

Verify that the installed waiting supervisor uses the reviewed local
`/usr/bin/flock` and the same private OTA state directory for launch and
recovery. Carry the detached writer-contest receipt into the attended
record. It checks refusal of a second writer, read-only access by the skill
host, and recovery access after the first writer exits.

The read-only Ubuntu preflight comes before installing any OTA hooks. Run
the [capture command](../scripts/bootstrap/capture-study-startup-ota.py) with
the previously verified study SSH target while the study waiting screen is
visible. Leave the existing host key pinned. The receipt compares the stock
SSM entries, Electron package marker, OTA registration slot, and exact
writer helper. It brackets the study clock against the Ubuntu clock.
Authentication and transport time can widen the bracket. Use a trusted UTC
reference and retain the comparison before an offer is admitted. The
preflight never acquires the lock, starts a skill, or changes the robot.

For native System Manager maintenance research, run the same collector with
`--native-inventory`. It adds hashes of the stock S78 entry, native manager,
and loaded-library candidate on disk, plus metadata for the expected native
discovery config and mount tooling. Keep this receipt private. The collector
does not execute the mount tools or establish that the running manager uses
those files. Match the receipt to the exact firmware in a detached rehearsal
before qualifying a maintenance boot.

Keep raw process and window evidence private. Keep the detached results with
the source revision and record the study-unit display, reconnect and physical
storage results separately. The Welcome touchscreen dropdown remains
WELCOME-01E in the next Welcome trial.

## Rehearse provisioning against a verified backup

On Ubuntu, use the [offline provisioning lab](../robot/startup-launcher/OFFLINE-PROVISIONING.md).
The [ZIP builder](../robot/startup-launcher/build-offline-provisioning-lab.py)
builds the v4 archive, which checks for staging files left by a different
provisioning journal. Its SHA-256 is
`b38bc289193bc4aae5f8bde5725f266064d40643b4b28e19cbd8d101bdc80082`.
The [backup rehearsal runner](../robot/startup-launcher/rehearse-study-backup.sh)
takes the backup path, its verified SHA-256, the v4 ZIP path, and its SHA-256
in that order. Add `--inspect-ssm` before the image path to record the SSM
version and file hashes from the retained services partition in
`ssm-baseline.json`. That receipt identifies the saved software before any
live trial. Keep the image, credential journal and receipts private.

For earlier v3 receipts, retain the original v3 archive and its recorded
SHA-256 `e8cc6b0d20e55d78f43cc8197610230028f2678d462a38eab4b5d025cb2de76b`.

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

Use Ubuntu with Bash, Python 3 and the `sudo`, `losetup`,
`lsblk`, `udevadm` and `debugfs` tools. If you previously mounted the backup,
leave the mount directory in all terminals and unmount it normally before
proceeding. For a busy mount, inspect the exact mountpoint with
`findmnt --mountpoint` and `sudo fuser -vmM`. Both robots can stay disconnected.

From `OpenJibo` in a trusted checkout, build the v4 kit. When prompted, enter
the actual backup path on Ubuntu and the SHA-256 from its verification receipt.

```bash
(
  set -euo pipefail
  umask 077
  read -r -e -p 'Path to the verified raw backup: ' image
  read -r -p 'Backup SHA-256 from the verification receipt: ' image_sha
  test -f "$image"
  [[ "$image_sha" =~ ^[0-9a-f]{64}$ ]]

  kit=$(mktemp -d "$HOME/openjibo-rehearsal-kit.XXXXXX")
  lab=robot/startup-launcher
  bundle=openjibo-provisioning-offline-v4.zip
  python3 -B "$lab/build-offline-provisioning-lab.py" "$kit/$bundle"
  cp -- "$lab/run-provisioning-rehearsal.sh" "$lab/rehearse-study-backup.sh" \
    "$lab/verify-provisioning-receipt.py" "$kit/"
  (
    cd "$kit"
    printf '%s  %s\n' \
      'b38bc289193bc4aae5f8bde5725f266064d40643b4b28e19cbd8d101bdc80082' \
      "$bundle" | sha256sum --strict -c -
    sha256sum run-provisioning-rehearsal.sh rehearse-study-backup.sh \
      verify-provisioning-receipt.py "$bundle" > SHA256SUMS
  )
  printf 'Verified kit directory: %s\n' "$kit"
  bash "$kit/run-provisioning-rehearsal.sh" "$image" "$image_sha"
)
```

The wrapper enables SSM inventory by default. The
[provisioning lab workflow](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/workflows/openjibo-offline-provisioning-lab.yml)
also builds and rehearses the kit on Ubuntu.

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
For a receipt produced by the earlier v3 kit, use `--verify-v3-receipt` in
the v4 wrapper in place of `--verify-receipt`.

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
