# Startup rollback handoff for the detached 1.9.2 lab

Supersedes the instruction to run the same-boot crash acceptance on
`f120ec0`. Use the pinned revision supplied with this handoff. Work in a
disposable 1.9.2 image in the offline lab and keep the retained image read-only.

The shared stock rollback verifier now leaves the trial pending whenever
cleanup has not happened independently. It sends no name-based termination,
refresh, or alias removal. A separate attended cold-boot gate cleared the
exact alias before native admission and recovered the stock waiting screen in
the SSM 3.8.3 lab. The boot-entry candidate from that lab still needs
qualification for the SSM 14.2.9 runtime.

## Verify retained detached qualification

From a clean checkout, use the repository verifier with the private cold-boot
receipts and the separate approval-replay and discovery receipts. The recovery
directory contains `pre-recovery-identifiers.private.json`,
`gate.private.json`, `final-rollback.private.json`, and `recovery-boot-id`.

```sh
python3 -B OpenJibo/scripts/bootstrap/verify-detached-startup-qualification.py \
  --recovery-directory "$RECOVERY_DIRECTORY" \
  --replay-receipt "$APPROVAL_REPLAY_RECEIPT" \
  --discovery-receipt "$DISCOVERY_RECEIPT"
```

The output contains status fields and the consumed sequence. The command
reads existing receipts. Run the detached scenarios separately to produce
fresh evidence for a different revision. Record which revision produced each
receipt and keep the raw files private.

Use a detached host with Linux 4.10 or later that exposes `NoNewPrivs` and
`CapAmb` in `/proc/<pid>/status`. The supervisor and native manager must
both expose those fields. The recorded stock Linux 3.10.104 kernel lacks them.
QEMU user-mode results use the host kernel. Keep cold maintenance in the
detached lab until stock-kernel compatibility is established.

## Run the shared guard probe first

Generate a synthetic signed fixture from the pinned checkout with the lab
host Node runtime. Use a short, owner-only scratch directory since socket
paths have a Linux length limit. Run these commands from the repository root
inside the loopback-only lab. The stock path below is the detached 1.9.2 root.

```sh
umask 077
trial=$(mktemp -d /tmp/oj19.XXXXXX) || exit
mkdir "$trial/state" || exit
probe=OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/stock-startup-ota-runtime-probe.js
node OpenJibo/tests/Jibo.Cloud.JavaScript.Tests/stock-startup-ota.test.mjs \
  --fixture-only > "$trial/fixture.json" || exit

# Set these to the already-verified paths in the 1.9.2 lab.
: "${STOCK_ROOT:?Set STOCK_ROOT to the detached 1.9.2 runtime root}"
: "${STOCK_NODE:?Set STOCK_NODE to the stock ARM Node executable}"
qemu-arm -B 0x10000000 -cpu cortex-a15 -L "$STOCK_ROOT" "$STOCK_NODE" --version
qemu-arm -B 0x10000000 -cpu cortex-a15 -L "$STOCK_ROOT" "$STOCK_NODE" \
  "$probe" stock-armv7-node-6 "$trial/fixture.json" "$trial/state"
```

If the lab already has a launcher that supplies the stock loader and library
paths, use that launcher for these two ARM commands. The probe requires ARM
Node 6.9.2. Its credentials and journal are synthetic. It tests the shared
guard and maintenance code in that runtime. Native 14.2.9 boot remains a
separate test.

Look for `stoppedRendererPendingUntilIndependentCleanup: true` and
`coldMaintenanceRetiredExactAliasBeforeAdmission: true` in the result. A
pending rollback with the alias present is the expected negative control.

## Verify the baseline display

Use an independent display capture and require the stock developer-mode
checkmark before arming a trial. The skill-list endpoint can respond while
the boot spinner is still visible. Skills Service waits for the body
service to acknowledge a display-power request before startup is complete.
In the detached fixture, use a simulated body response and keep the stock
SSM startup and renderer checks in place. Record that fixture dependency
with the baseline frame.

## Port and qualify the native boot entry

For the detached 1.9.2 candidate, pass the explicit `--profile ssm-14.2.9` option to the
preparer. Substitute your verified stock S78 input and a new private output
path.

```sh
node OpenJibo/scripts/bootstrap/prepare-stock-startup-admission.mjs \
  "$DETACHED_S78" "$NEW_PRIVATE_CANDIDATE" --profile ssm-14.2.9
sh -n "$NEW_PRIVATE_CANDIDATE"
```

Both layouts share the stock S78 hash. The 1.9.2 profile invokes Electron at
`/usr/bin/electron/electron`, and the default study profile uses its older location.
Keep the generated candidate private and qualify the complete start and
recovery path in a disposable detached lab before running a signed trial.

1. Identify the exact 1.9.2 System Manager start file and the commands that can
   start it during ordinary boot and restart. Record the file SHA-256,
   executable and config paths, stock Node/Electron versions, and native
   skill-list endpoint. Keep stock bytes and detailed logs in the private
   lab. Share the status and hashes.
2. Run the [owner preflight](startup-owner-channel-preflight.md). Preserve
   the two-account boundary used by the image. A refusal is a useful result
   for the permission review.
3. Review the 1.9.2 start entry before preparing a profile-matched candidate.
   Apply the [cold-boot acceptance sequence](startup-stock-cold-maintenance.md)
   only after every ordinary native start passes through the same gate.
   Verify that the ordinary boot still uses the stock discovery configuration.
   In the disposable image, check that a competing start is refused before
   spawning a second manager. With an entry held by interrupted alias
   retirement, verify that cancellation and ordinary admission both refuse and
   preserve the held entry and maintenance record until reconciliation.
4. While the candidate is confirmed on its original boot, save the launch
   proof from a second terminal under the same attended owner. Capture it
   during the observation hold while the first terminal is still running
   the trial. Use a private receipt directory and a new path for every
   attempt. Keep the first valid proof.

   ```sh
   (umask 077
    set -o noclobber
    ELECTRON_RUN_AS_NODE=1 "$electron" "$attended_module" "$control_directory" launch-proof \
      > "$pre_crash_receipt")
   ```

   Wait for the trial command in the first terminal to finish its automatic
   rollback attempt and release the writer lock.
   If it reports `baseline-restored`, preserve the result and skip cold
   maintenance. If the final `run` response was lost, follow the
   [cold-maintenance reconciliation steps](startup-stock-cold-maintenance.md#qualify-the-boot-entry)
   before arming.

   If the result is `rollback-pending` and you have no valid `launch-proof`
   receipt, save both `launch.bootId` and `launch.launchId` from the private
   pending `ota-state.json` before arming maintenance or rebooting. Verify
   that the journal phase is `rollback` and its sequence floor matches the
   signed offer. This applies whether or not the renderer was pinned.
   Successful recovery clears the launch record. If either ID is missing,
   stop before arming.

   Once you have a `rollback-pending` response and the writer is idle, arm
   maintenance using the exact launch ID from the confirmed `launch-proof`
   receipt or the saved journal. Use the current boot ID for the arm command.

   Verify that the gate refuses maintenance admission on
   the original or arming boot and
   that the exact alias is retired before native discovery on the recovery
   boot. After the cold start, save the single gate JSON object from the boot log
   and the single attended `rollback` response in separate private files.
   Independently read the recovery boot ID from `/proc/sys/kernel/random/boot_id` in the guest.
   Collect all three records and the waiting-screen observation **on the
   recovery boot, before restarting the native service or booting again**.
   Confirm Startup is absent from the native registry and that its sequence
   stays consumed. Keep an unrelated skill in normal discovery so you can
   confirm it is absent during maintenance.

   Use the command below when you saved a confirmed `launch-proof` receipt.
   If you did not capture a valid `launch-proof` receipt, use the
   [manual-ID command in step 4 of the cold-maintenance guide](startup-stock-cold-maintenance.md#qualify-the-boot-entry)
   with the launch IDs from the private pending journal and the independently
   read recovery boot ID. Keep that result with the interrupted-launch
   evidence. The signed crash trial still needs independent renderer-exit
   evidence.

   ```sh
   python3 -B OpenJibo/scripts/bootstrap/verify-startup-crash-receipt.py "$rollback_receipt" \
     --sequence "$signed_sequence" --pre-crash-receipt "$pre_crash_receipt" \
     --cold-maintenance-gate "$gate_receipt" --recovery-boot-id "$recovery_boot_id"
   ```

   A matching set reports `coldBootReceiptsMatch: true` and keeps the boot
   IDs, launch ID, and configuration path local. Keep the visual observation,
   used-sequence refusal, and unrelated-registration check with that result.
5. After saving the matched receipts, restart the native service in the same
   maintenance boot. Confirm that it retains the empty view and refuses a
   new trial. On a later boot with no armed request, confirm ordinary
   discovery resumes and the unrelated skill reappears with the same hooks.
   Restore the original boot entry before removing its hook files. Share
   only a status summary. If a gate is missing, report it and keep the trial
   pending. The [historical same-boot verifier](startup-1.9.2-crash-receipt.md)
   applies to retained receipts with the earlier contract.

Keep the physical Jibos and managed pilot outside this rehearsal. The
instance-aware same-boot supervisor trial is a separate milestone.
