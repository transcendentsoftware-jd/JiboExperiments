# Attended Startup cold-boot maintenance

This path targets the reviewed study firmware with SSM 3.8.3. It does not yet
cover the separate 1.9.2 profile. Use a disposable detached lab. No installer
in this change replaces the stock boot script on a device.

## Qualify the boot entry

1. Hash the detached stock `S78jibo-system-manager` and prepare a new candidate.

   ```sh
   node scripts/bootstrap/prepare-stock-startup-admission.mjs      "$DETACHED_S78" "$NEW_PRIVATE_CANDIDATE"
   sh -n "$NEW_PRIVATE_CANDIDATE"
   ```

   The preparer pins the reviewed input and refuses to overwrite a file. Keep
   the generated stock-derived script private. The site that starts System
   Manager must pass through this gate, including ordinary starts. The gate
   checks the stock running-process guard before releasing admission. Bypassing
   the gated boot entry invalidates the maintenance guarantee.

2. Use the existing attended supervisor to request rollback on the exact
   trial. Preserve the launch ID and confirm the journal is pending. As the
   trusted study owner, arm the maintenance request for that launch using
   `armMaintenance(currentBootId, launchId)`, or the prepared device helper's
   `arm-maintenance` action in the detached environment. The matching
   `cancelMaintenance(launchId)` action removes a pending request and leaves
   the OTA journal and alias as they were.
3. Exercise a cold start through the candidate. The gate refuses cleanup on
   the original or arming boot and after native admission for the current boot.
   Verify the receipt records the exact retired launch and that the original
   sequence floor and unrelated skills are intact. A failure keeps native
   startup blocked at that entry until the operator corrects or cancels the
   request.
4. Observe the stock waiting screen after the new start and verify the
   registry has no Startup entry. The recovery supervisor verifies the
   original renderer exit and the current waiting document before clearing
   the pending journal. Save the attended `rollback` response after boot. If
   startup already verified recovery, the same process returns the cached
   receipt for the current boot and sequence. Confirm the used sequence is
   still rejected.

The Linux test exercises the complete gate and waiting-owner sequence with a
modeled service and a displaced alias. The ARMv7 runtime probe exercises the
maintenance transaction using stock Electron 1.0.1 and embedded Node 5.10.0
with a synthetic prior boot journal. A detached replay of the generated init
entry also verifies that same-boot refusal prevents a downstream service start
and that allowed admission sees the alias already retired. These checks do not boot a robot or
qualify the stock boot installer. A physical trial also requires the independent
recovery route and the approved visual acceptance procedure.
