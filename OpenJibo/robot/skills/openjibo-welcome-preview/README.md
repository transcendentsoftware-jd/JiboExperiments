# Welcome 0.2.10 RC2 VM retest

Keep the VM offline. Use the same firmware 1.9.2 stock Electron renderer
and 1281 Ã— 721 viewport as the 0.2.7 test. Verify and extract the preview.

    sha256sum -c openjibo-welcome-0210-rc2-vm-preview.zip.sha256
    python3 -m zipfile -e openjibo-welcome-0210-rc2-vm-preview.zip welcome-0210-rc2-vm
    (cd welcome-0210-rc2-vm && sha256sum -c SHA256SUMS)

Open welcome-0210-rc2-vm/index.html. This is an unreleased UI fixture with
synthetic Wi-Fi, enrollment, reconnect, and deliberate rollback failures.

## Rehearse interrupted setup

Choose **Rehearse interrupted setup** from Welcome. In the simulation, server
recovery is incomplete on the first attempt. Choose **Retry recovery** and
verify that server setup is restored while Wi-Fi recovery remains incomplete.
Connect, Cancel, the network picker, QR import and the passphrase field stay
disabled through both failures. Choose **Retry recovery** again. The network
list and controls should become available, with no join started. Reopen the
page to repeat either starting scenario.

## Verify Wi-Fi and enrollment

1. Tap Set up Wi-Fi. Recheck swiping, the long SSID, and empty Connect.
2. Open QR import with the keyboard visible. Use the on-screen keys to
   enter or edit the sample below. Shift applies to one letter. Changing
   networks after import clears the confirmation and passphrase.
3. With a network selected, type a synthetic passphrase and reveal it.
   Enter an incomplete QR such as `WIFI:T:WPA;S:Open Jibo Test;P:` and
   tap **Use QR details**. Verify the error keeps both drafts and the chosen
   SSID, remasks the passphrase, and returns focus to the masked QR field.
   Correct the draft and import the complete sample. Confirm nothing connects
   until you tap **Connect**. Once Wi-Fi is verified, tap **Check Wi-Fi
   for enrollment**. Confirm that Welcome shows a connection to the setup server.
4. Tap **Simulate connection loss**. Capture the reconnecting message and
   confirm the connection returns.
5. Tap **Roll back setup**. The first attempt should report that server
   rollback is incomplete and Wi-Fi is still active.
6. Tap **Retry rollback**. The second attempt should report that server setup
   was restored and Wi-Fi rollback is incomplete.
7. Tap **Retry rollback** once more. Verify the Wi-Fi form returns and the
   status confirms server setup was restored and the trial Wi-Fi profile was removed.

Use this synthetic decoded QR text.

    WIFI:T:WPA;S:Open Jibo Test;P:openjibo-demo;;

Report firmware, renderer, viewport, input method, both restart recovery
messages, and the three rollback messages. Keep the physical touchscreen
check open after VM testing.
