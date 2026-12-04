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

This lane complements the [official distribution plan](official-distribution-plan.md)
and AutoMod. Contract/source/trust discovery can proceed while the cloud preview
progresses. Hardware flashing, signing authority, proprietary redistribution,
public update offers and fleet rollout require separate explicit approval.
No live robot test is requested for this planning change.
