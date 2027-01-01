# Official robot builds and OTA delivery

Official robot OTA remains in development. Robot packages, full firmware
images, and server containers have separate build and acceptance paths.

## Compatibility and release evidence

| Starting point | Evidence available | Next acceptance |
| --- | --- | --- |
| OOBE with SSM 3.8.3 | The study Jibo displayed the Open Jibo welcome across two boots, with rollback verified. The Wi-Fi study verified join and cleanup. | Qualify touchscreen input, interrupted Wi-Fi setup, repeat conversion, and a supported route through first contact to the selected server. |
| Pegasus/v1 | Keep evidence scoped to the installed stock and runtime versions. Treat an existing working installation as a compatibility reference. | Record the exact starting firmware and demonstrate update, service reconnect, and recovery on an eligible study device. |
| v2 | Keep a separate inventory for layout, runtime dependencies, and updater behavior. | Qualify the same update and recovery checks on v2 independently. |
| Unknown or mixed state | Start with inventory and recovery evidence. | Identify the installed versions and match an accepted package before offering an update. |

The [OOBE trial](oobe-and-repeat-deployment-test-plan.md) exercises an Open
Jibo-owned skill on the existing runtime. The firmware release
still needs a provenance record for every shipped input, a package matched to
the exact starting build, and verified recovery on that build. Publish only
original or otherwise redistributable files. Keep owner-retained stock backups
private.

## Goal and existing evidence

Build official Open Jibo robot OS and software releases and deliver them through
an OTA service compatible with the robot's existing update process. Reuse that
process where verified; a generic download server is not an OTA implementation.

[Robot internals](jibo-internals.md) identifies `Update_20160301` metadata
operations (`ListUpdates`, `ListUpdatesFrom`, `GetUpdateFrom`), rootfs A/B slots
and `S72jibo-apply-update`. The [development plan](development-plan.md)
distinguishes hosted metadata from robot-local scheduler/update-menu state.
Existing handlers and proof endpoints do not prove signed, bootable updates or
working recovery. Confirm these findings for each supported OOBE, v1 and v2 build.

The [initial contract checkpoint](robot-ota-contract-checkpoint.md) records the
current metadata scaffolding and its dependency-preservation/public-write
boundary repairs. It is not a working OTA deployment or a release offer.

The subsequent [updater 1.3.10 source inspection](robot-ota-stock-1.3.10-evidence.md)
provides version-scoped package/download/apply evidence from an owner-supplied
image. In particular, its A/B implementation does not retain the previous root
through final service verification. Installation/recovery remains unproven.

The [scheduler and trust follow-up](robot-ota-scheduler-and-trust-evidence.md)
traces signed metadata requests and the handoff to native system manager;
native dependency ordering and effective runtime TLS configuration remain open.

## Architecture and ownership

The neutral runtime exposes the compatible robot-facing update API, backed by
a release catalog and immutable artifact storage. Build tooling produces robot
packages; isolated signing and promotion controls approve releases. The public
API server must neither build releases nor hold release-signing private keys.

JiboAutoMod handles owner-approved initial conversion, endpoint/trust setup and
rescue where stock OTA cannot safely bootstrap the robot. Routine updates then
use the verified OTA path. Version robot OS, services/skills, server runtime and
AutoMod independently with an explicit compatibility matrix. OpenJiboCloud can
display status but robot updates must not require its paid membership or identity
provider. Do not duplicate the robot protocol in the commercial application.

## Delivery milestones

1. **Trace the stock contract.** Inspect available source/dumps and collect
   controlled, redacted request traces: subsystem/from-version/filter rules,
   metadata, authorization, download/range/resume behavior, package format,
   digest/signature checks, trust roots, apply/reboot triggers and status reports.
   Replay scheduler/UI transitions too: absent/rejected updates must not cause
   phantom update or backup prompts. Create fixtures before offering packages.
2. **Establish reproducible build inputs.** Inventory source, toolchains,
   architecture/ABI, boot components, partitions and licenses. Separate OS images
   from services/skills packages. Identify what we can build/distribute versus
   owner-supplied proprietary dependencies; do not assume complete OS source,
   redistribution rights for stock dumps or access to Jibo, Inc. signing keys.
   Pin inputs and retain provenance, dependency/license information and SBOMs.
3. **Validate packages offline.** Record immutable version/digest/size, supported
   hardware, component dependencies, minimum source version, migration/storage
   requirements and recovery constraints. Check archive paths, permissions,
   partition bounds and integrity without flashing. Reject unsupported devices
   and unknown formats. Define protected signing, key rotation/revocation and
   anti-replay/downgrade policy. If a new trust anchor is necessary, bootstrap it
   explicitly and reversibly through AutoMod; do not disable stock verification
   as an undocumented shortcut.
4. **Implement a dormant OTA server.** Serve stock-compatible metadata and
   immutable downloads with tested resume behavior. Separate release admin from
   robot polling; authenticate promotion and control eligibility by device,
   subsystem and version. Default to no update; reject withdrawn/incompatible
   releases. Test signatures, metadata freshness and mirror verification—a
   checksum alone is not publisher identity. Support verified local delivery
   without turning self-hosting into an unsigned update path.
5. **Prove installation and recovery on lab hardware.** Confirm the actual boot
   selection/A/B recovery protocol before relying on it. Test corrupt or
   wrong-device payloads, invalid signatures, low disk space, interrupted
   downloads, power loss during write phases, failed first boot and network loss
   after reboot. Verify boot-health/commit semantics and an independent rescue
   path. Preserve calibration, credentials, personal data and memories; updates
   must not implicitly factory-reset the robot. VM tests cannot certify physical
   flashing or power-loss recovery.
6. **Promote through controlled rings.** Lab, explicitly opted-in canary, then
   broader stable availability only with retained acceptance evidence. Provide
   owner-visible changes, consent/scheduling, progress, safe deferral and redacted
   diagnostics. Define measured rollout-stop thresholds and release withdrawal.
   Withdrawal stops new offers; it cannot undo writes already underway. Rehearse
   authorized recovery separately from ordinary anti-downgrade enforcement.

## Factory OOBE conversion build

Stage the next Welcome candidate through the detached factory converter so
the readiness observer verifies the same payload used by the provisioning
fixture. Keep the factory mode backup through the Welcome trial. With a
synthetic hosted or self-hosted issuer, verify enrollment and reconnect, then
exercise Cancel and renderer restart. Provisioning recovery must stop the
previous route session and restore the conversion baseline before Wi-Fi
recovery. When restoration cannot be verified, block another join and offer
Retry recovery. Finally roll back the factory conversion and verify the
original mode and files. The detailed acceptance checks are WELCOME-01J and
WELCOME-01K in the [OOBE test plan](oobe-and-repeat-deployment-test-plan.md).

## Distribution boundaries

- Isolated owners can stage verified packages locally, including offline import
  with documented freshness limits. A managed Cloud account is not required.
- Hybrid/managed hosts may cache or relay official artifacts. Trusted-server
  admission does not confer release-signing authority.
- Mirrors preserve signed artifact identity and trust; fallback must not silently
  replace payloads, versions or trust roots.
- Publish robot builds separately from server containers on the neutral site,
  with exact supported starting firmware/hardware, known issues, installation
  path and recovery prerequisites.

## Exit gate and delivery order

### Firmware VM feasibility and Joshua’s ownership

Joshua owns the firmware VM investigation and the decision to proceed or pivot.
The detached ARMv7 OTA lab gives him a known-good starting point. It runs
stock userspace under QEMU user-mode emulation, including Electron, SSM, and
native System Manager and NLU. It has verified WebGL readback and a signed
Startup apply and same-boot rollback. It uses software graphics and local
fixtures for hardware services. Booting the stock kernel and modeling the
robot’s hardware are separate feasibility questions.

Start from a detached copy of the verified firmware and map the interfaces
needed to boot, mount storage, start System Manager, and reach the stock
SSM waiting screen. Check which interfaces the VM can provide and which
require a service fixture or a device model. That includes the boot and
storage path, display, audio, touch, sensors, and motor control. Use the
existing SSM readiness and signed OTA checks as comparison points once the
guest userspace is running.

Keep one reusable lab for stock userspace and OTA regression work. Joshua
can extend it with firmware boot or hardware models as the investigation
warrants. If the hardware dependencies make a full VM impractical, the
detached lab remains usable for software regressions and the attended
study-unit plan covers device behavior. Keep stock images and raw receipts
in the private lab.

### Reproducible Startup OTA lab

Use Python 3.12 and Node.js 22 with `node:sqlite` available on the lab host,
as in the detached CI workflow. In the Node 22 series, SQLite is available
without a flag starting at 22.13.0. Check the host before running the lab. The
command opens and closes an in-memory database and prints the runtime, OS
and architecture.
[Node.js SQLite history](https://nodejs.org/download/release/v22.23.0/docs/api/sqlite.html)

```sh
node --input-type=module -e 'import { DatabaseSync } from "node:sqlite"; const db = new DatabaseSync(":memory:"); db.close(); console.log(process.version, process.platform, process.arch);'
```

From `OpenJibo`, build the offline Startup 0.3.0 baseline and 0.3.1
candidate from the [Startup skill sources](../robot/skills/openjibo-startup/README.md).

```sh
python3 -B scripts/bootstrap/build-startup-ota-lab.py startup-ota-lab.zip
node --test tests/Jibo.Cloud.JavaScript.Tests/verify-startup-ota-lab.test.mjs
```

The unsigned lab ZIP has SHA-256
`7ea1a48c39f6405a6439bdf36bf65e932267e22ba228cac526545cd3a316c64f`.
Its inventory records source files, payload hashes and the Open Jibo artwork.
To verify a retained ZIP from the exact committed inputs, check out the
reviewed builder and run this in `OpenJibo`:

```sh
python3 -B scripts/bootstrap/build-startup-ota-lab.py startup-ota-lab.zip --verify-source "$(git rev-parse HEAD)"
```

The verifier rebuilds from Git blobs and records the commit, tree, input
hashes and complete ZIP digest. It leaves the ZIP untouched. The Ubuntu and
Windows CI jobs retain this source evidence alongside the lab test results.
The receipt records byte-for-byte reproducibility. Publisher signing,
artwork redistribution review and native study acceptance remain separate gates.

For redistribution review, prepare a private JSON document with schema
`openjibo.startup-ota-redistribution-review.v1`, the verified `sourceRevision`,
the verified `bundleSha256`, and a `files` object. Use repository-relative
paths as keys for all five packaged source inputs. Include `LICENSE`,
`index.html`, `startup.js`, `package.json`, and `openjibo-hero.png`.
The builder itself is part of source verification and is outside the payload.
Each file decision contains `sourceSha256` from `sourceFiles` in the source
verification receipt, a `license` designation, an `evidence` reference to
the retained review, and the reviewer's `redistributionApproved` decision.
The review covers the baseline and the candidate derived from these files for
the declared bundle digest.

After review, retain the finalized document's SHA-256 independently and check
the exact document against the verified lab bundle:

```sh
python3 -B scripts/bootstrap/build-startup-ota-lab.py startup-ota-lab.zip \
  --verify-source "$reviewed_revision" \
  --redistribution-review "$private_review" \
  --redistribution-review-sha256 "$retained_review_sha256"
```

The verifier checks the retained decision and its bindings without reading
the referenced evidence files. A successful receipt keeps
`readyToDistribute: false`. Keep the underlying review private and continue
through signing and device acceptance before promoting a release.

To prepare an unsigned offer from the verified bundle, use a new output
directory and supply the reviewed sequence and Unix expiry in milliseconds:

```sh
python3 -B scripts/bootstrap/build-startup-ota-lab.py startup-ota-lab.zip \
  --verify-source "$(git rev-parse HEAD)" --prepare-offer unsigned-lab-offer \
  --sequence "$lab_sequence" --expires-at-ms "$lab_expiry_ms"
```

Review `signing-request.json`, which binds the candidate and exact
`offer.json` bytes to the source verification. Save the builder's printed
`requestSha256` independently of the copied request directory. This command
exports the unsigned Startup 0.3.0 to 0.3.1 offer for the SSM 3.8.3 developer profile.

```sh
node scripts/bootstrap/check-startup-ota-signing-request.mjs \
  "$request_directory" "$retained_request_sha256"
```

When an authorized signer returns the raw 64-byte Ed25519 signature, supply
it and the DER SubjectPublicKeyInfo file from outside the request directory.
Use the independently trusted SHA-256 of that public key.

```sh
node scripts/bootstrap/check-startup-ota-signing-request.mjs \
  "$request_directory" "$retained_request_sha256" \
  --signature "$returned_signature" --publisher-key "$publisher_public_key" \
  --publisher-key-sha256 "$trusted_public_key_sha256"
```

The signed check requires an unexpired offer. The detached CI rehearsal
verifies the transferred request and returned fixture signature. It resumes
the signed archive on loopback using its digest URL and strong ETag, then
confirms the exact received bytes through the modeled SSM and verifies
rollback. An unrecognized or stale If-Range ETag gets a full response.
The detached downloader checks signed offer metadata and eligibility before
requesting the package. With a private cache directory and one downloader,
it saves received prefixes atomically. A new process resumes only when the
saved package digest matches the freshly verified offer. The downloader
checks the ETag derived from that digest, the range and the byte count. It
rechecks offer eligibility and hashes the whole archive before passing it
to the installer. A full response replaces the saved prefix. Verification
clears the checkpoint, including when the final hash detects corruption.
The downloader applies one deadline to response headers and body reads.
If the transport stops responding, the attempt ends and a later request
can resume from a saved prefix, subject to the same signed-offer checks.

Expired, withdrawn, or ineligible requests get no offer, signature, or
archive. The server fixture uses enrollment supplied by its test host. The
lab handler has no public listener or release administration route. Its
publisher-side SQLite record binds the highest admitted sequence to the exact
offer digest. Workers sharing that original record stop offering on withdrawal
or replacement. Reopening the same signed offer cannot clear a withdrawal,
and a lower sequence or different offer at the same sequence stays withheld.
Initialize the record explicitly once in a private directory and preserve it
across restarts. A missing record requires recovery before serving a release.

The CI workflow checks the same bundle hash on both operating systems and uses
temporary signing keys to exercise duplicate metadata, incomplete downloads,
withdrawal, detached installation and recovery after a failed Startup display
handshake. On Ubuntu the lab passes the modeled renderer IPC and window
state through the [Startup health observer](../robot/startup-launcher/ssm-startup-health-observer.js).
The observer can attach to a fresh skill window before its first navigation.
It accepts IPC only after the exact candidate document commits and reports
success after loading, window visibility and the waiting-screen handoff agree.
A later navigation or reload invalidates the observation and restores the
baseline in the lab. The [Electron 1.0.1 API reference](https://github.com/electron/electron/blob/v1.0.1/docs/api/web-contents.md)
documents the navigation and loading events modeled here.
Withdrawing an offer during an unconfirmed trial restores the detached
baseline selection, prevents late confirmation, and retains the withdrawn
sequence across restart.
An explicit baseline restore also retires a staged offer before its first
boot. The same signed sequence stays retired after reopening the lab store.
A failed install, unhealthy boot, or interrupted boot also retires that offer
locally. The detached lab restores the baseline and refuses the same signed
sequence after restart. A newer signed offer can proceed through a fresh trial.
The detached installer reports storage exhaustion separately from package errors
when candidate preparation or selection runs out of space or quota. It reports
baseline recovery only after verifying and selecting the baseline. The fixture
injects a write failure after the candidate's first file sync, checks that
the partial release is gone, and reopens the store to verify the same signed
sequence is still retired. A newer signed offer can proceed after storage is
available. This models candidate installation. The robot's storage limits
and recovery on a full device remain part of the attended trial.
The interruption test also terminates a separate boot process after it selects
the candidate and before it reports health. Reopening the same store restores
the baseline and refuses the stale boot ID and offer.
If the saved baseline fails its checksum, the lab retains the open attempt
and reports the problem. It clears the attempt only after verifying a
restorable baseline.
An incomplete staged record, invalid signature, or package or sequence
mismatch restores the pinned baseline before launch. The recorded sequence
stays retired across restart, and a newer signed offer can be staged. If the
baseline fails its pin, the lab leaves the staged record intact, including
when eligibility changes or the offer expires.
If the pinned baseline is intact, boot-time rejection retires the staged
sequence before clearing it. A later clock adjustment or restored eligibility
requires a newer signed offer.
If a previously confirmed installation's files differ from its verified
package at a later boot, the lab selects the pinned baseline and retains the
confirmed sequence. A file with an unexpected type or size triggers the same
recovery. The lab preserves the differing files for inspection. A missing
materializer leaves the recorded selection intact and reports an error.
The lab requires the supported SSM profile when it opens the state database.
A different or missing profile cannot open a new or retained trial. The lab
keeps the signed offer with the confirmed package. Later boots check
the signature, target, sequence and package bytes against that offer. Offer
expiry controls admission to a new trial. It does not remove an already
confirmed release. If the bytes or signed evidence fail verification, the next
boot selects the verified baseline and keeps the confirmed sequence. Older
lab state that discarded the signature also recovers to the baseline. A newer
signed offer can then start a new trial.
The detached lab records the release key fingerprint and generation. The
local bootstrap can pin a separate Ed25519 authorization key for the Startup
compatibility profile. A higher release-key generation requires that
authority's signature over the new key fingerprint, generation, profile and
baseline digest. The authorization key must already be pinned locally.
A substitute authority, a signature made by the release key, and a different
key at the same generation are refused.

An authorized change makes older store handles refuse package selection,
offers, and boot confirmation. The replacement store recovers staged, booting,
and confirmed packages from the former key to the pinned baseline. The
sequence floor remains in force for the replacement key. A lab database
without an authority pin can enroll one at generation zero using its existing
release key. An older disposable lab database already rotated without a pin
must be recreated to test authorized rotation.

The detached installer prepares immutable files before publishing the selected
package. Publication then rechecks the signing trust and package under the
store lock. The fixture changes the key after the candidate files are prepared
and before the former installer can publish them. The newer installer recovers
the pinned baseline, and the former installer cannot replace its selection.
If two preparations reach the same content-addressed directory, the second
verifies the installed files against the package and reuses them only when every
file matches. The preparation step leaves the published selection to the
coordinator.

A real release still needs a protected bootstrap path for the public authority,
and custody and recovery for its private key. When an observer finishes after
the signing trust changes, the detached coordinator releases its observers
and returns `signing-trust-changed` with the former boot and launch IDs. The
coordinator using the new trust record is responsible for restoring the
baseline. Verify native renderer exit and the resulting stock display
separately on the study unit. Observer release and a restored selection
provide no evidence that Electron unloaded the previous package.

The detached rollback observer binds the invalidated launch to the old
process ID and start marker in the original system boot. It requires a
matching exit report, a fresh check of the selected baseline package, and
a separately observed stock waiting window that is still visible. The
[Linux process adapter](../scripts/bootstrap/startup-ota-lab-linux-exit.mjs)
pins the PID and kernel start time in the local PID namespace before
rollback. It reports exit after that PID disappears or is reused, with
the same system boot and launch identifiers. A fresh study run must pin
the exact child owned by the launch adapter. See
[Linux process start time](https://man7.org/linux/man-pages/man5/proc_pid_stat.5.html)
and [signal-zero existence checks](https://man7.org/linux/man-pages/man2/kill.2.html).

The waiting-window owner arms the restoration observer while its reviewed
local document is hidden. The observer requires that exact window and
document to become visible through a show event. It invalidates the report
if the window hides, closes, is replaced, or the document reloads before
the coordinator finishes checking the baseline. The Linux fixture combines
this event model with a real child exit.

The [waiting-owner IPC adapter](../robot/startup-launcher/ssm-startup-waiting-rollback-ipc.js)
carries those events across a dedicated trusted channel. It binds one
observation to the boot and launch and requires a fresh, correlated reply
after the coordinator verifies the baseline. A child-process fixture
sends a stale success reply before the current owner's refusal and verifies
that rollback still fails. The fixture also checks observer release after a
timeout. The channel and observers still need to be attached to the stock
processes and exercised on the study unit.

### Stock Startup OTA adapter

The offline adapter stages a Startup skill update from 0.3.0 to 0.3.1 for an opted-in converted robot on the `ssm-3.8.3-int-developer` profile. It updates the local launcher selection and leaves firmware, system services, and cloud settings outside the trial.

1. Use Node 22 and Python 3.12 in a detached lab. The existing verifier checks the publisher's Ed25519 signature and the ZIP digest. `prepare-stock-startup-ota.mjs` materializes the approved ZIP and prepares a manifest binding the target device, profile, baseline hashes, archive digest, all five file digests, sequence, and expiration. The authorized signer keeps the separate RSA delegation key.
2. Establish the baseline and pin the delegation public key through trusted local configuration. The stock-side `stock-startup-ota.js` uses RSA/SHA-256 and a private Linux directory. A single local supervisor must hold exclusive access to that directory. The adapter verifies both releases, stages the candidate, and records the selection and sequence together. Reopening after an interrupted trial selects the verified baseline for recovery. A used sequence remains retired after rollback.
3. The supervisor must arm the SSM observers before activation, record the actual renderer PID and process start ticks, and confirm only after the selected document acknowledges `init-done`, becomes visible, and the original waiting screen hides. A timeout invalidates the trial. Recovery requires proof that the pinned renderer is gone and that the current stock waiting screen is visible. Supply the current boot ID to `recover` and bind both reports to that boot and the invalidated launch. A trial without a recorded renderer stays pending for attended reconciliation.

For a study-only handoff, have the publisher sign the exact `offer.json`
bytes and return the raw Ed25519 signature. Check it against an independently
trusted DER SPKI key or key digest. Then prepare the exact unsigned device
approval using the separately reviewed study profile:

```sh
node OpenJibo/scripts/bootstrap/prepare-study-startup-delegation.mjs \
  "$request" "$request_sha256" "$publisher_signature" "$publisher_der" \
  "$publisher_sha256" "$private_study_profile" "$new_approval_directory"
```

The private study profile supplies `device`, `profile`, `installedVersion`,
`optedIn`, `converted`, `confirmedSequence`, and the five original file
digests in `baselineHashes`. Obtain these from the reviewed enrollment and
baseline. The authorized delegation signer signs the generated
`approval.json` bytes with RSA/SHA-256 and returns the raw signature.
Pin the delegation SPKI from a trusted source independently of the package.
The publisher offer names a release and profile. The delegated approval
enforces the exact study device and baseline.

The attended runner lives in `stock-startup-study-runner.js`. Call
`run(config, packet, observationMs, report)` from the trusted waiting
process after the operator sees the stock ready screen. The runner keeps
the writer lock through activation, the display observation window, and
rollback. It withdraws the confirmed selection explicitly and checks the
same exit, display, registry, and baseline proofs as recovery. Call
`rollback(config)` from the waiting process for an attended retry if a
previous run remained pending. Keep the hooks and private state in place
until recovery completes.

The offline ARMv7 rehearsal used disposable signatures and recorded one
native launch and one terminate, a confirmed display, restored baseline
hashes, unchanged signed candidate files, and rejection of replay.
The hook transaction prepares both SSM entry points from the reviewed
stock bytes. It records the originals in a private recovery journal before
installing hooks, installs the waiting entry last, and verifies readbacks.
On restore it puts the original waiting entry back first. It keeps the
modules available to any old SSM process and permits cleanup after a later
boot. Installation and restore never restart a service.

```sh
node OpenJibo/scripts/bootstrap/prepare-study-startup-hook-bundle.mjs \
  "$detached_stock_lib" "$trusted_config" "$new_private_bundle"
node OpenJibo/scripts/bootstrap/study-startup-hook-transaction.js \
  install "$detached_lib" "$private_journal" "$new_private_bundle" "$manifest_sha256"
node OpenJibo/scripts/bootstrap/study-startup-hook-transaction.js \
  restore "$detached_lib" "$private_journal"
```

The manifest pin comes from preparation. Use owner-only bundle and journal
directories, and retain the journal after restoring the original files.
Complete the Startup runtime rollback before restoring the SSM entries in
the normal attended flow. Use the Node runtime embedded in stock Electron for
study-side installation, status, run, and recovery. The separate stock shell
Node lacks the Buffer APIs used by the adapter. Ubuntu prepares the hook
bundle with Node 22 or later.

The first signed study trial confirmed Startup 0.3.1, restored its 0.3.0
baseline, and passed stock cleanup with sequence 1 retired. The operator
missed the display transition. A subsequent attended run should capture
the visible Startup screen and the stock waiting screen's return.
[Attended study result and visual observation steps](oobe-and-repeat-deployment-test-plan.md#ota-01-and-ota-02--startup-confirmation-and-rollback).

Run the detached fixture on Linux from the repository root with Node 22 and Python 3.12:

```sh
node --test OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/stock-startup-ota.test.mjs OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/ssm-startup-health-observer.test.mjs OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/startup-ota-linux-exit.test.mjs
```

The Startup OTA CI workflow runs the detached signing and stock adapter tests on Windows and Linux. Its Linux probe uses host Node and disposable state. The separate ARMv7 probe below uses the retained stock runtime.

For runtime qualification, use a Linux host with local `qemu-arm` and `readelf`, and a detached stock root that preserves Linux symlinks. It must include the stock Electron executable at `/usr/local/electron/electron`, its resources and ARM libraries. Keep the test on an offline host or in a network namespace with only loopback enabled. The wrapper creates the signed fixture with host Node 22 and runs the probe with the embedded ARMv7 Node 5.10.0 runtime from stock Electron 1.0.1:

```sh
sh OpenJibo/scripts/bootstrap/qualify-stock-startup-ota.sh /path/to/detached-stock-rootfs
```

To run on an offline Linux host without Node or Python, generate the synthetic fixture in the detached Node 22 lab first. Supply that JSON file as the second argument to the wrapper. The retained study image's standalone `/usr/bin/node` reports 4.1.2. Use the embedded Electron runtime for this gate because it is the runtime that executes the SSM hooks.

A passing ARM receipt covers package signature rejection, confirmed selection after reopen, timeout rollback, replay refusal, and interrupted-boot recovery. Its `stockTransportConfirmed` result also exercises the stock-side modules for registration, loopback dispatch, the private owner socket, paused navigation and confirmation. The probe supplies window and stock HTTP fixtures. A `host-fixture` receipt verifies the test on host Linux. The retained Electron binary passed in QEMU Node mode with `stock-armv7`, an ARM process and Node 5.10.0. The native Electron windows and System Manager still have separate rehearsal results. The Linux integration fixture exercises `stock-startup-process.js` with a real child process and the stock waiting-window observer. The process adapter reads the current kernel boot ID and pins the renderer PID and start ticks supplied by the SSM launch owner. It waits for that exact process to disappear. After a reboot, the changed kernel boot ID establishes that the previously pinned process is gone. The waiting-window report must still come from the current boot.

Run the native window and renderer check as an unprivileged user in an offline ARM Linux environment that can execute the retained Electron binary and its ARM renderer subprocesses. Use the retained libraries and resources with an isolated X display. `STOCK_ELECTRON` is the absolute path of the checked Electron 1.0.1 executable in that environment. From the repository root:

```sh
scratch=$(mktemp -d)
timeout 30s xvfb-run -a "$STOCK_ELECTRON" \
  "$PWD/OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/stock-startup-electron-probe.js" "$scratch"
```

The probe puts its profile and two synthetic documents in the scratch directory. The retained binary passed under QEMU with a `stock-armv7-electron` receipt, Node 5.10.0, a separately pinned renderer, `initDone`, and both waiting-screen transitions. The test used synthetic pages, an authenticated Xvfb display, and namespace-local ARM interpreter registration for the renderer subprocesses. The detached browser needed the retained udev and NSS modules that it loads dynamically.

The retained native System Manager and registry passed an offline ARMv7 rehearsal. The manager discovered the owned directory link, returned its discovery path in the skill list, launched a synthetic child, and reported the registration stopped after the child exited. Removing the exact link and refreshing restored the original registry and file hashes. A native manager restart kept the restored registry. This run used synthetic local configuration and a WPA control fixture.

A subsequent detached ARMv7 run confirmed and rolled back the same signed offer. The stock Electron 1.0.1 embedded Node runtime ran the OTA adapter, which refused an invalid signature before staging. A local SSM fixture forwarded lifecycle calls to the real native System Manager and supplied the renderer events. The run verified one native launch and one native terminate, the exact child process exit, registry and baseline file hash restoration, and refusal to reuse the signed sequence.

Stock ARMv7 Electron 1.0.1 passed offline WebGL pixel readback with Ubuntu Xenial Mesa OSMesa 11.2.0 in a separate lab overlay. The stock ARM loader resolved Mesa's matching glapi and the original C and C++ runtimes. In the combined detached run, the stock SSM waiting document reached ready with the real native System Manager and NLU. The lab simulated body and speech input and supplied a local response for the body screen endpoint. The signed candidate confirmed only after real `initDone` and the waiting window hid. Same-boot rollback verified the original renderer's exit, the waiting window's return, baseline file hashes, removal of the candidate registration, and rejection of the retired sequence. The [attended OTA cases](oobe-and-repeat-deployment-test-plan.md#ota-01-and-ota-02--startup-confirmation-and-rollback) retain the on-device checks.

An offline Linux host can check the candidate libraries before loading them. Put the already available candidate libraries and their local symlinks in a separate directory. Use the names expected by the chosen Electron graphics backend. For example, an EGL/GLES backend can be checked with:

```sh
python3 OpenJibo/scripts/bootstrap/check-stock-startup-graphics.py \
  "$DETACHED_STOCK_ROOT" "$CANDIDATE_GRAPHICS_DIR" libEGL.so.1 libGLESv2.so.2
```

The check uses Python 3.11 or later and local GNU `readelf`. It checks the symbol versions supplied by each library in the declared dependency graph and records the entry-point SHA-256 digests. Review any embedded search paths in the receipt and include known dynamically loaded drivers as additional entry points. This static check leaves runtime WebGL unverified.

With the candidate graphics libraries configured only in the detached lab, run the WebGL probe using the same library paths and Electron graphics options planned for SSM. Start with a new private scratch directory.

```sh
scratch=$(mktemp -d)
timeout 60s xvfb-run -a "$STOCK_ELECTRON" \
  "$PWD/OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/stock-startup-webgl-probe.js" "$scratch"
```

The expected receipt is `stock-armv7-webgl` with `result: pixel-verified` and exit status zero. For a backend change, run the stock SSM readiness and signed round trip checks again after the pixel check.

`stock-startup-supervisor.js` coordinates the existing SSM observers over dedicated local channels. The waiting owner arms before SSM starts the skill host. The skill host creates its window with navigation paused and arms its own observer. The first observation request for the current boot and launch releases that window over the local owner channel. A changed window or expired preparation remains paused. The skill owner supplies the renderer PID before confirmation. Rollback arms the waiting owner before requesting baseline restoration, then waits for that display and the pinned process exit. The coordinator releases observation listeners after confirmation or timeout. The fixtures use disposable keys.

The skill host hook in `stock-startup-skill-hook.js` uses the private Unix socket address from the supervisor. It closes the channel and abandons the paused window if the coordinator disconnects before navigation. The Linux test exercises both the disconnect and the successful navigation handoff across two processes. The combined ARMv7 rehearsal and the attended study trial verified the successful handoff through stock SSM. The operator's visual confirmation is pending a future attended run.

Before a study trial, attach those hooks in the reviewed SSM entry points and verify their timing on the exact stock build. The launch owner must dispose of a cancelled preparation while its window is still paused. After navigation, the rollback hook owns renderer shutdown. Confirm the target clock before accepting offers.

The waiting supervisor holds a Linux `flock` for initialization, each signed
trial, and recovery through any ensuing confirmed launch. All waiting
supervisors for one OTA state directory use the same persistent
`.writer.lock` file. Stock Node passes an open descriptor to the retained
`/usr/bin/flock` and keeps its own descriptor until the operation ends.
Another writer fails before dispatch. Process exit releases the lock for
recovery, and the file stays in place. Confirm that the installed helper and
the owner-only local state directory match the reviewed study profile before
the attended trial. The detached stock ARMv7 rehearsal rejected a second
ARM process at the lock, allowed read-only verification, and completed signed
apply and rollback. A separate Linux regression killed the writer and verified
that a new supervisor could recover afterward.

For the detached skill-host rehearsal, run `node OpenJibo/scripts/bootstrap/prepare-stock-startup-skill-host.mjs DETACHED_STOCK_JS NEW_CANDIDATE_JS`. Add `--waiting` before the paths to prepare the separate SSM waiting-process entry. The preparer requires the reviewed SSM 3.8.3 source hash for the selected role and creates a new private candidate file. Keep stock source and generated candidates in the detached lab. Place the owned hooks and their local dependencies in `openjibo-startup-ota` beside the candidates.

The stock developer launch selects a registered skill by name and forwards an empty context. `createLaunchAdapter` binds a single-use Unix socket in the approved launch directory before calling the trusted stock launch adapter. The patched skill host derives the socket and boot identity from the same approved index path and private local configuration. An ordinary stock skill path follows normal navigation. A trial path requires the selected, signed release for the current boot and the owner's release of the paused window. A confirmed release can navigate on a later boot after read-only verification of its saved selection, signature, and files. The exact managed baseline path is eligible when the baseline is selected. The Linux fixtures verify these paths, including drift and alias rejection. A detached fixture without the private managed configuration may pass an explicit `OPENJIBO_STARTUP_OTA_OWNER` descriptor directly to a single process.

The optional `skillsServicePort` in the private waiting-process configuration enables dispatch of an already-registered confirmed release. After the exact stock waiting document shows, the boot hook checks the stock loopback `/skill/list` response for a single matching name, version, and absolute path, with no running skill. It rechecks the selection and waiting screen before sending one `/launch-dev` request. A missing reply is ambiguous and the hook leaves the request unrepeated.

For trial registration and rollback, `open(config)` in `stock-startup-waiting-recovery.js` supplies the supervisor with the stock adapters. Set `systemManagerPort`, `skillsServicePort` and the configured `developerSkillRoot`. The helper publishes one owned `openjibo-startup-ota` link to the signed, selected directory, requests `/skill/refresh`, verifies the exact listed path, and dispatches once. The skill host resolves only that configured link before rechecking the signed package. The retained study configuration uses `/opt/jibo/Skills` for developer discovery. Static inspection of the stock manager found that refresh tests candidate directories with Poco's stat-based directory check, reads `package.json` through that path, and builds the launch path with Poco's path formatter. The verifier permits one terminal slash in a registered directory path. The combined detached run verified discovery and launch using an isolated developer directory.

Stock rollback verification is read-only with respect to skill processes and registration. The stock termination route addresses a skill by name. A renderer can exit after the supervisor checks its identity, and the request can hit its replacement. An idle listing and a subsequent refresh do not reserve the registration against concurrent launches. The supervisor leaves rollback pending until the original renderer is independently verified exited, the developer alias and Startup registry entry are absent, and the stock waiting display is current. The journal keeps the original launch pin and sequence floor during the wait. A detached Linux fixture verifies that both a live original and a replacement are left alone and that verification can succeed after independent cleanup.

The attended maintenance gate stages a request for the exact launch in the pending journal. It keeps the consumed sequence and never retires the alias in the boot that armed the request, the boot of the original trial, or a boot where the native launcher has already admitted startup. The stock S78 pre-start candidate retires only the expected owned alias, syncs its directory, saves the admission record, and then starts System Manager. A conflicting entry or interrupted cleanup leaves the request armed. An operator can cancel the request before startup without changing the OTA journal. Rollback can clear only when the waiting owner verifies the display, the native registry fence is current, and the maintenance skill list is completely empty. Use the [detached maintenance trial](startup-stock-cold-maintenance.md) to qualify that path.

Unattended same-boot recovery still needs the service that owns launch admission to serialize registration cleanup with new launches and to terminate by launch identity. Keep physical stock OTA trials on hold until the attended path is qualified for the installed boot entry and device profile.

The waiting candidate registers each stock window and its document before the first navigation. Use `createWaitingAdapter` from the same module instance in the waiting process to supply the supervisor's launch and restore observers. Launch requires the loaded, visible stock document and a fresh hide event. A reload or replacement invalidates the current observation. Set `OPENJIBO_STARTUP_OTA_RECOVERY=1` on the detached waiting process to start reboot recovery before the stock ready handler. The private `openjibo-startup-ota/waiting-recovery-config.js` module supplies the existing stock OTA options as `ota`, the owner-only `socketDirectory`, and a bounded `timeoutMs`. The supervisor verifies the durable baseline, previous kernel boot identity and fresh waiting-window report before clearing rollback. The hook holds the first show until the observer attaches and releases the stock display if arming fails or times out. A retry after the first show attaches a new observer to the current trusted waiting document and rechecks visibility. The Linux fixture exercises persisted rollback and replay refusal over the private socket. The detached stock runtime still needs to verify the supervisor's boot ordering and Electron's event timing together.

Read-only inspection of the detached study image found SSM 3.8.3. The skill process creates its BrowserWindow before the single initial navigation and handles `init-done` separately. The waiting process owns its own show/hide path. The inspected skill spawn site uses standard streams and has no configured Node IPC channel. The fixture's dedicated channel is therefore an integration dependency. Validate that the exact Electron build can transport owner reports and expose the renderer PID before relying on either in an update. A skill-host PID and a renderer PID can refer to different processes. On a new boot, the waiting owner must arm before its initial show if that show supplies the rollback observation.

`ssm-startup-owner-socket.js` provides a separate single-peer Unix socket for each trusted owner. It requires an owner-only directory, closes the listener on first connection, bounds JSON messages and closes on timeout. The detached integration test launches a second Linux process and obtains a fresh waiting-window reply and recheck over the socket. The approved coordinator and SSM owners must share a trusted local user. Use the dedicated address only for the owner it was created for.

The retained Electron 1.0.1 build did not return a renderer PID through its legacy JavaScript execution callback in the detached browser test. The skill host now attaches an Open Jibo preload for the trial window. After the approved document loads, its owner sends a one-use IPC challenge. The preload replies with `process.pid` only from the expected top-level document. The owner checks the WebContents sender and current document before forwarding that PID over the launch-bound channel. The supervisor verifies the current boot and Linux process identity before confirming the package. The stock `libnode.so` embeds Node 5.10.0. The OTA journal reader uses that runtime's public `constants` module for its Linux no-follow and nonblocking flags.

### Study SSM 3.8.3 startup boundary

Stock Electron runs the Startup renderer and owns the display processes. The
detached OTA coordinator and publisher have a separate Node.js SQLite
runtime requirement. Before a physical OTA trial, choose and verify the
coordinator runtime, its boot supervisor, and the local channel to stock SSM.
Record the executable source, CPU and ABI, recovery path if the coordinator
fails to start, and which process owns the launch and rollback receipts.
The study preflight observes stock SSM and Electron. Run the SQLite check
on the separate coordinator host or runtime when that path is selected.

Read-only inspection of the study backup found two Electron entry points.
`jibo-ssm.js` loads the main process that owns the waiting display.
`skill-main.js` loads the skill process, which creates its own window and
registers the `init-done` IPC handler that shows that window. The skill service
manager dispatches the developer launch and separately sends the waiting
window its hide command. The source establishes distinct responsibilities.
Both retained launch descriptors select the packaged Electron 1.0.1 executable.
The same image includes a separate 1.4.3 package. The read-only study preflight
can now record the installed version markers and distinguish running processes
from the two packaged executables. Live process identities, window ownership
and event timing still need confirmation on the study unit. The documented
window and rendering APIs match the 1.0.1 source profile.

The original lab fixture supplies both windows to one observer. The lab can
also combine independent adapter reports. The coordinator assigns a fresh
launch ID and requires both owners to report it alongside the boot ID. Each
observer captures those IDs when it attaches to the attempt. The coordinator
rechecks both observations before confirmation, and uses the same bounded
rollback when either observation fails. The skill-side observer can keep its
report valid only while the same document and window stay current, allowing a
reload to invalidate a report that the waiting-side adapter has yet to match.
The lab accepts asynchronous rechecks within the same boot deadline. Matching
reports that arrive after that deadline trigger rollback even when a synchronous
observer delays the timer callback. Two synthetic process owners exercise
fresh and stale replies over local IPC.
The lab also rolls back if either owner's recheck times out.
The waiting-side observer starts with the original window visible, requires
its hide event and checks its visibility again at confirmation. The fixture
also exercises a waiting window that reappears after its report. These events
are documented in the [Electron 1.0.1 BrowserWindow API](https://raw.githubusercontent.com/electron/electron/v1.0.1/docs/api/browser-window.md).
Before wiring the trial to stock SSM,
prove the following on the exact starting build:

1. The skill-side observation is attached after its window is created and
   before its first navigation. Match the committed Startup document, IPC
   sender, completed load and visible skill window.
2. The SSM-side observation independently confirms that the original waiting
   window is hidden. A successful launch response or a show/hide request alone
   supplies no display observation.
3. Correlate the two observations to the same boot and launch attempt. Exercise
   skill reload, one-sided success, missing observations, stale messages from
   a previous boot or launch and timeout. Verify recovery with the pinned baseline.
4. In a separate authorized rotation trial, capture the old launch identity
   and process start identity while its renderer is visible. Verify that late
   health cannot confirm the old launch. Require independent evidence that the
   old process exited, the stock waiting display returned, and the pinned
   baseline is selected. Check the next launch can start under the replacement
   key and does not inherit the former renderer's events. If any of these
   checks is missing, keep the rotation trial unqualified.

The prior automatic Startup 0.3.0 display trial demonstrated launch after the
waiting screen. The attended OTA install and recovery trial must separately
verify the health observations before confirming 0.3.1. Keep stock source,
device paths beyond these entry points, and raw traces with the private
study evidence.

An official robot release requires build/provenance evidence AND real-device
OTA/recovery results for its supported matrix. A metadata response, successful
download, synthetic version change or one successful boot is insufficient.
Retain CI/package tests, lab traces and recovery results with the release.

### First Open Jibo update candidate

Start with two versions of an Open Jibo-owned skill or service package. The
first gives a converted study robot a known installed version. The second
proves it can discover, verify, install and recover from an Open Jibo update.
Keep the lab catalog empty for all other devices during this trial. Scope
the first package to app files and keep root filesystem and bootloader
updates in their own qualification track.

The offline lab build uses Startup 0.3.0 as the baseline. It generates a 0.3.1
candidate with a version marker on the screen and the same runtime code and
artwork. From `OpenJibo`, run:

```sh
python3 scripts/bootstrap/build-startup-ota-lab.py startup-ota-lab.zip
```

The result is an unsigned bundle that contains both skill ZIPs and a per-file
source and payload inventory. Use the inventory to review the exact bytes,
including the artwork and license, before signing. The Startup sources are
still local, so repeatable package bytes do not yet establish a source revision
that another builder can check out.

The host-side lab verifier checks an Ed25519 signature over the exact offer
bytes, then checks the channel, profile, versions, opt-in, expiry, confirmed
sequence, package size, and SHA-256. Run its simulated acceptance and refusal
cases from `OpenJibo`:

```sh
node --test tests/Jibo.Cloud.JavaScript.Tests/verify-startup-ota-lab.test.mjs
```

The fixture builds the lab archive twice and checks that its bytes match. It
signs metadata for the generated candidate with a temporary key, rejects the
baseline ZIP and an incomplete candidate, then accepts the complete candidate
on retry. Run this suite with Node.js and Python installed.
The lab verifier also rejects duplicate fields in signed metadata, including
field names written with JSON escapes.
The verifier receives its trusted key and clock from the caller. The host-side
lab store uses SQLite to retain the baseline ZIP, stage the verified candidate
and record a boot attempt before selecting the candidate. On the next startup,
an unconfirmed attempt restores the baseline. A matching healthy boot commits
the sequence. Restoration preserves that sequence, and withdrawing a staged
offer prevents its replay after reopening the store. Expiry and eligibility
are checked again before a staged candidate can start.

The host fixture uses Node 22 or newer with `node:sqlite`, Python and
caller-supplied boot observations. Its installer unpacks only the five fixed
Startup files, verifies the skill manifest and file bytes, and atomically
publishes a selection inside a detached lab directory. An unconfirmed restart
restores the baseline selection. The host boot coordinator requires evidence
for the current boot and selected version and directory. The modeled SSM
must complete `initDone`, hide its waiting screen and show the skill renderer.
The installer reads back the installed bytes before confirming the sequence.
A missing display acknowledgement, stale or mismatched observation, or timeout
restores the baseline. Run one coordinator per lab directory.

A [read-only main-process observer](../robot/startup-launcher/ssm-startup-health-observer.js)
tests the native health signal against the selected window and exact document.
It produces a receipt only after IPC from that renderer and the matching
window visibility changes. A replacement, reload, crash or timeout invalidates
the observation. The test double exercises the observer without running stock
Electron.

The study client still needs a pinned window-creation and acknowledgement hook
that can attach the observer before IPC on the installed SSM build. It also
needs the qualified install and recovery procedure, trusted clock, key source
and withdrawal input. The host fixture serves no updates.

| Case | Pass condition |
| --- | --- |
| OTA-01 Build and contents | Both packages build reproducibly from pinned sources. The per-file inventory identifies provenance, redistribution permissions, and required notices or source obligations. Keep owner-retained stock files out of the package. |
| OTA-02 Update authority | The converted client accepts publisher-signed metadata for its explicit version and lab channel. A provider can mirror the same bytes. Unconverted, incompatible, and non-opted-in robots receive no candidate. |
| OTA-03 Offline refusal | Wrong-target packages, expired or stale metadata, invalid signatures, modified payloads, and interrupted downloads leave the installed component usable. An incomplete download can be retried safely. |
| OTA-04 Study install and recovery | On one study robot, verify the old version, install the candidate, reboot, and verify the new version and normal operation. Exercise a controlled failure and restore the prior package while preserving local configuration and calibration. |
| OTA-05 Withdrawal | Removing the lab offer prevents new installs. The prior package and recovery instructions remain available through the approved recovery path. |

After the lab gate, consider an attended, opt-in canary on the exact tested
firmware and hardware profile. Broader update offers need their own recovery
and compatibility evidence.

This lane complements the [official distribution plan](official-distribution-plan.md)
and AutoMod. Contract/source/trust discovery can proceed while the cloud preview
progresses. Hardware flashing, signing authority, proprietary redistribution,
public update offers and fleet rollout require separate explicit approval.
No live robot test is requested for this planning change.
