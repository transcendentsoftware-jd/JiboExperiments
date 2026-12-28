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
   Verify that the ordinary boot still uses the stock discovery configuration
   with the maintenance directory configured. After the attended rollback,
   the same maintenance boot must retain the empty view across a native
   service restart and refuse a new trial. A later boot with no armed request
   must use ordinary discovery again with the same installed hook files.
   On the disposable image, run two start attempts against the same boot entry.
   Verify the competing caller is refused before spawning a second manager.
   With a synthetic entry held by interrupted alias retirement, verify
   cancellation and ordinary admission refuse, preserve the held entry, and
   leave the maintenance record intact until reconciliation. Record these
   outcomes alongside the receipt verifier result.
   Check same-boot refusal, the exact alias retired before admission, native
   registry without Startup, the stock waiting screen, and rejection of the
   already-used sequence. Keep an unrelated skill in the normal discovery
   root, verify it is absent during maintenance, and verify the original
   skill reappears after normal discovery resumes.
4. Preserve the pre-crash launch ID and sequence, the gate receipt, the
   post-boot rollback JSONL, and a visual record of the waiting screen.
   Save the single gate JSON object from the boot log and the single attended
   `rollback` response in separate private files. Record the new boot ID
   independently from `/proc/sys/kernel/random/boot_id` in the detached guest.

   ```sh
   python3 -B OpenJibo/scripts/bootstrap/verify-startup-crash-receipt.py "$rollback_receipt" \
     --sequence "$signed_sequence" --pre-crash-receipt "$pre_crash_receipt" \
     --cold-maintenance-gate "$gate_receipt" --recovery-boot-id "$recovery_boot_id"
   ```

   A matching set reports `coldBootReceiptsMatch: true` and keeps the boot
   IDs, launch ID, and configuration path local. Keep the visual observation,
   used-sequence refusal, and unrelated-registration check with that result.
   Restore the original boot entry before removing its hook files. Share
   only a status summary. If a gate is missing, report it and keep the trial
   pending. The [historical same-boot verifier](startup-1.9.2-crash-receipt.md)
   applies to retained receipts with the earlier contract.

Keep the physical Jibos and managed pilot outside this rehearsal. The
instance-aware same-boot supervisor trial is a separate milestone.
