# Attended Startup cold-boot maintenance

This path targets the reviewed study firmware with SSM 3.8.3. It does not yet
cover the separate 1.9.2 profile. Use a disposable detached lab. No installer
in this change replaces the stock boot script on a device.

The detached lab requires a Linux host kernel that exposes `NoNewPrivs` and
`CapAmb` in `/proc/<pid>/status` for both the supervisor and native System
Manager. Use Linux 4.10 or later with those fields available. The recorded
stock Linux 3.10.104 kernel lacks them. QEMU user mode uses the host kernel
and establishes ARM userspace compatibility only. Stock-kernel
qualification is required before attempting this maintenance path on a
physical Jibo.

## Prepare an isolated discovery view

The maintenance gate requires a read-only tmpfs with both discovery roots
inside it. Create a private seed with empty `jibo/` and `developer/`
directories. The maintenance registry must contain no skills. Keep unrelated
skills in the original discovery directories so they remain available when
normal operation resumes.

The boot gate selects the maintenance discovery view only for a boot that
applied an armed maintenance request. That choice survives a same-boot native
service restart. The next boot uses ordinary discovery unless it applies a new
maintenance request.

Generate `system-manager.json` in the seed from the detached stock config.
Use the path that the stock manager will see inside the detached root.

```sh
node scripts/bootstrap/prepare-stock-startup-registry-config.mjs \
  "$DETACHED_MANAGER_JSON" /lab/maintenance-registry "$SEED/system-manager.json"
```

Set `registryFenceRoot` to `/lab/maintenance-registry` in the detached
waiting-recovery configuration. Set `registryFenceNativeHashes.manager`
and `registryFenceNativeHashes.library` to the approved SHA-256 values of
the native System Manager executable and `libJiboSystemManager.so` in that
same detached image. Keep the runtime profile and hash evidence together. Start the detached pre-start gate and
waiting owner in the same controlled mount and network context. The
[sealing wrapper](../scripts/bootstrap/seal-detached-startup-registry.sh)
copies the seed to a private tmpfs, mounts it read-only under the detached
root, and detaches the writable staging path before running the lab command.
The wrapper requires Linux `setpriv` and starts the command with
`CAP_SYS_ADMIN` removed from its capability sets and with privilege gains on
exec disabled. Start the maintenance gate and all services in that command's
process tree. Keep processes with mount privileges outside the private
namespace for the entire rehearsal.
Keep the lab network loopback-only. The wrapper requires the mount point to
exist beneath the detached root.

The supervisor verifies the kernel mount, both discovery roots, and the
configuration and identity of the native process serving the skill list.
It also verifies that the supervisor and native process lack mount privileges
and cannot gain them on exec.
It rehashes the native files when it acquires the fence and just before
committing rollback. Missing, changed, or expired evidence leaves the journal
pending. In a detached binfmt fixture only, set
`registryFenceFixtureEmulator` to an object with the absolute emulator
`path` and its approved `sha256`. The fence hashes the running emulator
and requires the approved manager executable to be mapped as its guest.
Leave this setting absent for native execution on hardware.

## Qualify the boot entry

1. Hash the detached stock `S78jibo-system-manager` and prepare a new candidate.

   ```sh
   node scripts/bootstrap/prepare-stock-startup-admission.mjs \
     "$DETACHED_S78" "$NEW_PRIVATE_CANDIDATE"
   sh -n "$NEW_PRIVATE_CANDIDATE"
   ```

   The preparer pins the reviewed input and refuses to overwrite a file. Keep
   the generated stock-derived script private. The site that starts System
   Manager must pass through this gate, including ordinary starts. The gate
   holds a shared `flock` in `/run` from the running-process check through the
   native start command. The daemon does not inherit the lock descriptor.
   Bypassing the gated boot entry invalidates the maintenance guarantee.

2. Preserve the exact launch ID while the attended trial is active. If you
   need launch proof, capture it from a second terminal under the same
   attended owner during the observation hold. Wait for the attended
   `run` command to finish its automatic rollback attempt and release
   the writer lock. Continue only if it reports `rollback-pending`.
   If it already restored the baseline, save the result and skip cold
   maintenance. As the trusted study owner, arm the pending launch using
   `armMaintenance(currentBootId, launchId)`, or the prepared device helper's
   `arm-maintenance` action in the detached environment. The matching
   `cancel-maintenance` action removes a pending request and leaves
   the OTA journal and alias as they were.

   If the final `run` response was lost, use the same attended owner's
   `rollback` command to reconcile the trial even if `status` reports
   `baseline`. The journal can still be at baseline while `run` waits for the
   initial display. Save the command's JSON output in a new private file on
   each attempt and keep diagnostic output separate. If it reports a busy
   operation or held writer lock, wait for that operation to finish before
   retrying `rollback`. Use the returned state to choose the next step:

   - `baseline-restored` can include a cached rollback receipt. Keep it and
     skip cold maintenance.
   - `baseline` from `rollback` means the owner is idle and the journal is at
     baseline. Keep the response and skip cold maintenance.
   - `rollback-pending` requires the exact recorded launch ID. Keep the
     response and arm maintenance after the writer operation has finished.

   Treat an absent response as unresolved and reconcile again before arming.

   If activation stopped before `launch-proof` was available, wait until the
   writer has finished and the trial reports `rollback-pending`. Before arming
   or rebooting, read the owner's private `ota-state.json` under the configured
   OTA root. Confirm `phase` is `rollback` and `floor` matches the signed
   sequence. Save `launch.bootId` and `launch.launchId` in the private trial
   evidence. Use `launch.launchId` to arm maintenance. Read the current boot
   ID independently for the arm command. The original `launch.bootId` is the
   value for the receipt verifier's manual-ID form, together with
   `launch.launchId` and the independently read recovery boot ID from step 4.
   If the pending journal or either launch ID is missing, stop before arming.
3. Exercise a cold start through the candidate. The gate refuses cleanup on
   the original or arming boot and after native admission for the current boot.
   Verify the receipt records the exact retired launch and that the original
   sequence floor and unrelated skills are intact. A failure keeps native
   startup blocked at that entry until the operator corrects or cancels the
   request. Cancellation and normal admission also refuse while the retirement
   directory needs reconciliation.
   An interrupted alias move can be retried. If an unrelated entry cannot be
   put back without displacing another entry, it stays in the owner-only
   `.openjibo-startup-ota-retiring` directory and admission remains blocked.
4. Observe the stock waiting screen after the new start and verify the
   registry has no Startup entry. The recovery supervisor verifies the
   original renderer exit and the current waiting document before clearing
   the pending journal. If the old process was never pinned, recovery
   requires a different boot and the same native registry and waiting-screen
   checks. Its receipt records `previousBootEnded: true` and
   `rendererExitVerified: false`. On the recovery boot, read
   `/proc/sys/kernel/random/boot_id` inside the guest and preserve that value,
   the gate receipt, and one attended `rollback` response before restarting
   the service or rebooting. If startup already verified recovery, the same
   process returns the cached receipt for the current boot and sequence.

   For the interrupted-before-pin case, run this from the repository root.
   `launch_boot_id` and `launch_id` are the values saved from the pending
   journal in step 2. `recovery_boot_id` is the independent value from this
   boot. Keep the receipt files and IDs private.

   ```sh
   python3 -B OpenJibo/scripts/bootstrap/verify-startup-crash-receipt.py "$rollback_receipt" \
     --sequence "$signed_sequence" --boot-id "$launch_boot_id" --launch-id "$launch_id" \
     --cold-maintenance-gate "$gate_receipt" --recovery-boot-id "$recovery_boot_id"
   ```

   The `--pre-crash-receipt` option requires a confirmed `launch-proof`
   response and verified renderer exit. The manual-ID command above verifies
   interrupted-launch recovery from the new boot's evidence. Confirm the
   used sequence is still rejected.

5. Restore and verify the original stock S78 file before removing the Startup
   hook directory. The study cleanup command refuses to remove hooks while
   the S78 entry differs from the pinned stock script.

The Linux regression exercises the gate, independent native registry and
waiting owner, including an interruption between alias retirement and
admission. The detached ARMv7 rehearsal used the generated study boot entry,
stock Electron 1.0.1 with embedded Node 5.10.0, native System Manager, and
the stock SSM waiting owner on Xvfb with software rendering. In the developer
mode fixture, same-boot refusal prevented service start. An eligible
synthetic prior boot retired the alias before native System Manager
registered its services. The waiting owner verified the current screen,
and the journal retained the used sequence. The stock launcher and waiting
owner were run in a loopback-only namespace against a disposable overlay.
A physical trial still requires qualification of the installed boot entry
and independent recovery route.
