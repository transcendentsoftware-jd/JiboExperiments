# Offline OOBE Wi-Fi preview

Open `wifi-preview.html` in a browser. Use **Open Jibo Test** and the simulated
passphrase shown on screen. To preview QR import, paste this decoded text
into **Import Wi-Fi QR**, tap **Use QR details**, then confirm with **Connect**.

```text
WIFI:T:WPA;S:Open Jibo Test;P:openjibo-demo;;
```

This preview accepts the visible WPA Personal subset of the [ZXing Wi-Fi QR
format](https://github.com/zxing/zxing/wiki/Barcode-Contents#wi-fi-network-config-android-ios-11).
It imports the SSID and passphrase only. The existing chunked Jibo QR format is
still available for legacy onboarding. Camera decoding and provider enrollment
are separate integration steps. Use synthetic credentials in the preview.

The preview uses an in-memory fake adapter. The OOBE welcome skill in the
source tree uses the separate local study adapter. The previous study ZIP
and its receipts remain the record of the earlier welcome-only trial.

## Welcome integration

Welcome 0.2.8 opens the Wi-Fi form after the owner presses **Set up Wi-Fi**.
It recovers pending trial state and reads cached WPA Personal scan results.
The owner can select a network or import decoded Wi-Fi QR text, then press
**Connect**. The network picker uses large rows in a scrollable list. **Import
Wi-Fi QR** stays above the keyboard. Shift and Symbols stay in one row across
keyboard layouts. The keyboard edits the last focused field. Shift applies to
the next letter, and changing networks clears the previous passphrase and
import message.
An invalid QR import returns focus to the masked QR field so the owner can
correct the draft. The selected network and any typed passphrase are kept,
and the passphrase is masked again.
On a short screen, tap the passphrase field to open the full-width keyboard
and **Done** to return. The larger keys act on touch release, discard a drag
and suppress the synthetic duplicate click. Layout switches reuse the same
key elements. **Show** lets the owner verify the current passphrase.
The form masks the passphrase at submission, keeps it editable after a failed
attempt, and clears it after a successful join, cancellation, or network
change. After a verified join, **Remove trial profile** requests rollback and waits
for a restored-baseline receipt.

After a verified join, **Check Wi-Fi for enrollment** asks the existing
adapter to confirm the trial's association and DHCP evidence again. Welcome
shows that server enrollment is pending when no provisioning host is attached.
The detached provisioning host receives only the verified checkpoint. It
keeps the issued credential file and runtime paths outside the renderer and
reports when the route session connects, reconnects, or stops. When a
provisioning host is attached, rollback must confirm that it restored its
baseline before Welcome removes the Wi-Fi profile. If Wi-Fi evidence is
unavailable before enrollment, the owner can check again or remove the trial
profile.

Welcome reports server restoration and Wi-Fi removal as separate stages.
If server restoration succeeds but Wi-Fi removal fails, Retry rollback
resumes Wi-Fi removal without repeating the verified server step.

When Welcome opens with a provisioning host attached, it asks that host to
recover any earlier Welcome enrollment before clearing the Wi-Fi trial.
If the host cannot verify its restored baseline, the form offers Retry
recovery and blocks new joins.

The join screen distinguishes starting the helper, finding the network,
checking credentials, waiting for DHCP, and rolling back. A monotonic clock
keeps the overall join deadline independent of wall-clock changes. The bridge
also bounds each helper call independently of its completion callback.
Cancel interrupts the in-flight helper and leaves rollback pending if the
bridge cannot confirm that the helper exited. In that case the operator can
retry recovery once the helper has exited or use the wired recovery path.
Only a press of **Connect** starts a join. Network selection and implicit form
submission do not call the adapter. If the local observer cursor is missing,
the form reports it before starting a helper. The rollback screen has its own
30-second timeout and retains the pending operation so retry cannot launch a
duplicate removal. The study helper's `diagnostics` command reads a private
runtime record of recent UI stages and helper outcomes before SSM restore.
The record excludes network names, passphrases, addresses and station IDs.

The study bridge uses the fixed Python helper over subprocess standard input.
The bridge requires a local runtime that already has the study helper's root
permissions. It introduces no privilege elevation. For an attended trial,
a trusted local DHCP observer must atomically publish these records in the
root-owned private directory `/run/openjibo-oobe-wifi`:

- `cursor.json` with `{epoch, sequence}` from immediately before the join.
- `ack.json` with `{trial, lease: {epoch, sequence, event, station, address}}`
  from the fresh ACK. Read the trial token from the private adapter journal.
  The bridge accepts the ACK only for that exact token. The Python helper
  checks the epoch, event order, wireless station, selected profile and IP.

The offline test uses the real Python transaction logic with simulated
supplicant and router evidence. A hardware trial still needs to qualify the
stock renderer permissions and the local DHCP observer handoff. The welcome
screen imports QR text. Camera capture and cloud enrollment are separate
integration steps.

## Study baseline and adapter boundary

The read-only study backup contains `wpa_supplicant`, `wpa_cli`, and
`jibo-system-manager`. The separately preserved reference client describes
operations to read current and saved networks, add a network, and remove one
by SSID. Its add operation also takes a verification duration. The reference
startup script points the supplicant at a persistent configuration. Before
wiring a live adapter, verify the study unit's control interface, daemon
ownership, lease source, and permissions via the independent Mango path.
Use the [supplicant control interface documentation](https://w1.fi/wpa_supplicant/devel/ctrl_iface_page.html)
to interpret the readback.

### Reversible study adapter

`study_wifi_adapter.py` supplies an attended, local adapter for the narrower
first hardware trial. It targets the observed `wlan0` supplicant socket and
requires an idle WLAN with zero configured profiles and no usable IPv4
address. It uses one dedicated WPA Personal DHCP SSID. The adapter accepts
1–32 ASCII letters, numbers, spaces, periods, underscores or hyphens in that
SSID. The browser preview continues to use its mock.

The CLI takes one bounded JSON object on standard input for `begin`, `status`
and `remove`. `recover` uses the private pending state under
`/run/openjibo-wifi-trial`. The keys are:

| Operation | Input | Verification |
| --- | --- | --- |
| `begin` | `ssid`, `passphrase`, `routerCursor: {epoch, sequence}` | Checks the empty baseline, tags one temporary profile, and returns its trial token, profile ID and station MAC. |
| `status` | `trial`, optional `lease: {epoch, sequence, event, station, address}` | Requires association with the exact profile and a newer DHCP `ACK` for that station and the IPv4 present on `wlan0`. Saves the address and prefix before reporting `dhcp: true`. |
| `remove` | `trial` | Removes the verified tagged profile, cleans up an exact lingering trial address if eligible, and checks the empty, idle IPv4 baseline. |
| `recover` | None | Reconciles any pending trial and preserves ambiguous or unrelated profiles. |

Supply the cursor and ACK from the same test-router observation stream. The
epoch identifies that stream and the integer sequence orders events within
it. This evidence is supplied by the attended harness. The adapter has no
router client and does not equate an address or an old lease with a new ACK.
Keep the router receipt and station identifier private. The adapter sends the
derived WPA key through a local Unix datagram socket. Its process arguments,
output and journal omit the key and passphrase. The supplicant configuration
is left in memory.

If the profile was allocated but the process stopped before tagging it, the
adapter preserves the unidentified profile for attended recovery. Before the
router ACK arrives, the adapter can record the sole global IPv4 and prefix
observed while the owned, tagged profile is still associated and is the only
profile on the study WLAN. It checks for this during status polling and again
before removing the profile on Cancel. This local observation only qualifies
the address for rollback. The UI still needs a fresh ACK to report success.

Rollback deletes a lingering address only if it exactly matches the saved
cleanup evidence or the verified lease on the same boot and station. It
requires the address to be the sole usable global IPv4 on `wlan0` and checks
for zero profiles and an idle supplicant before and after deletion. If
evidence is missing, the address has changed, or deletion leaves it in
place, rollback reports `baselineRestored: false` and retains the pending state. The
rollback receipt includes `trialAddressRemoved: true` when the exact delete
command succeeds and the idle baseline is restored. The adapter does not
flush addresses or routes. Before hardware use, confirm
the study runtime supplies Python 2.7 with PBKDF2 support (or Python 3), the
supplicant accepts a local datagram client, and the test router exposes DHCP
evidence. Keep the Mango USB-Ethernet connection for the attended trial.

After successful rollback the adapter writes a redacted receipt before
clearing the active journal. The attended `finish` command independently
checks the idle WLAN and includes `rollbackProof` for the same boot and
observer epoch. The proof reports whether the adapter observed an address
before removing the profile, whether it verified an ACK, and whether it
removed the address. The UI trace establishes whether the operator tapped
Cancel or the attempt timed out. This lets the operator capture evidence
after Cancel, even if the live `observe` read missed the active journal.

### Welcome screen adapter contract

- `recover()` checks for interrupted trial-owned work and restores the
  prior Wi-Fi state before another attempt. Preserve unrelated profiles.
- `scan()` returns the SSIDs of compatible visible WPA Personal networks.
- `begin({ssid, passphrase})` creates and enables one temporary profile and
  returns its opaque ID. Refuse an existing profile with the same SSID and
  clean any partial write before returning an error. Keep credentials in the
  local exchange and out of command arguments, logs and receipts.
- `status(id, remainingMs)` reports association for that profile and SSID.
  Establish that the IPv4 lease is new and belongs to the Wi-Fi interface.
  A wired address, stale lease, link-local address, or cloud reachability
  cannot satisfy this check.
- `remove(id)` removes the exact trial-owned profile and restores the
  prior Wi-Fi state. Preserve ownership evidence if removal fails so the
  operator can retry safely. Verify the rollback over Mango USB-Ethernet
  before considering the profile lifecycle qualified.

## Test

From the `OpenJibo` directory:

```sh
node --test tests/Jibo.Cloud.JavaScript.Tests/openjibo-oobe-wifi.test.mjs
python -B tests/Jibo.Cloud.JavaScript.Tests/test_study_wifi_adapter.py -v
```
