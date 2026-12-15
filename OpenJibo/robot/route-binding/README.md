# Enrolled OOBE route client

The Open Jibo-owned client works with the study image's stock Node runtime.
After enrollment, the caller supplies the enrolled device ID, issued
credentials, and three explicit TLS origins. The owned client signs both token
requests over the actual JSON and operation header, then opens the authenticated
notification, Hub Listen, and Hub Proactive channels. It does not derive an
endpoint from the enrollment region.

```json
{
  "deviceId": "enrolled-device-id",
  "apiOrigin": "https://api.example.invalid",
  "hubOrigin": "wss://hub.example.invalid",
  "notificationOrigin": "wss://notification.example.invalid"
}
```

The credential file is operator-owned and private. It contains the issued
`accessKeyId` and `secretAccessKey`. The token API must support Open Jibo's
signed notification and Hub operations and the two WebSocket token formats.
Use a provider-supplied certificate chain the stock client can verify.

```sh
node check-routes.js routes.json credentials.json /etc/ssl/certs/ca-certificates.crt
```

The check opens all three channels and closes them. A caller that needs the
routes for an OOBE session can use `require("./client").connect`. The returned
binding has `channels.notification`, `channels.listen`, and
`channels.proactive`. Each channel accepts JSON text through `send` and exposes
`onMessage`. Call `binding.close()` when the session ends. A failed connection
closes any channels already opened. The caller owns retry policy and boot
lifecycle.

## Detached OOBE conversion handoff

Use a copied firmware tree and a separate private journal on Linux. Supply
issued credentials through the provisioning input file with mode `0600`.
For the owned-client flow, combine the route profile above with this input shape:

```json
{
  "credentials": {
    "accessKeyId": "issued-access-id",
    "secretAccessKey": "issued-secret-access-key",
    "region": "issued-region"
  },
  "mode": "oobe",
  "routeBinding": {
    "deviceId": "enrolled-device-id",
    "apiOrigin": "https://api.example.invalid",
    "hubOrigin": "wss://hub.example.invalid",
    "notificationOrigin": "wss://notification.example.invalid"
  }
}
```

From `OpenJibo/robot/startup-launcher` or the extracted provisioning ZIP:

```sh
python3 -B offline_provisioning.py prepare --root "$copy" --state "$journal" --input "$issued"
python3 -B offline_provisioning.py apply --root "$copy" --state "$journal"
python3 -B offline_provisioning.py handoff --root "$copy" --state "$journal" --node "$stock_node" --ca "$ca_bundle"
```

An explicit `routeBinding` selects the owned-client flow. Apply writes the
profile last, after it has installed the issued credentials and selected boot
mode. It preserves the stock server and Jetstream files. Handoff requires the
applied journal, verifies the activation and credential hashes, and takes one
session lease. In the detached lab, the foreground supervisor reports
`ready`, `reconnecting`, and `stopped`. It keeps transport open without
dispatching application events to Welcome or Be. Losing a channel closes the
other channels and opens a new session with freshly issued tokens.

From a second terminal, while the session is active:

```sh
python3 -B offline_provisioning.py rollback --root "$copy" --state "$journal"
python3 -B offline_provisioning.py status --root "$copy" --state "$journal"
```

Rollback withdraws the profile, waits for the session lease to release, and
then restores the original files. If the session fails to release the lease,
the profile remains withdrawn and rollback can be retried after the session
stops. Keep the private journal to check for `baselineRestored`. It holds
the original and issued enrollment bytes.

## VM acceptance

1. Confirm Welcome is visible before enrollment and check the larger Wi-Fi
   dropdown with the VM display and input path available.
2. Rehearse with synthetic issuance. Confirm handoff is refused before apply
   and a second session is refused while the first is active.
3. After `ready`, drop one Hub channel in the isolated network. Verify the
   other channels close, both tokens are reissued, and the session returns
   to `ready`.
4. Run rollback while the session is active. Verify `stopped`, restored files
   and original boot mode, and refusal to start again from the retired journal.

The package supplies the post-enrollment conversion entry point. The attended
VM check and physical trial still need to qualify the actual Welcome-to-
enrollment UI transition and the stock boot lifecycle.

The detached test uses a private container with loopback only, the retained ARM
runtime and trust bundle, and temporary synthetic enrollment and TLS material.
It exercises both signed token operations, both Hub exchanges, notification
delivery, and rejection of untrusted certificates, mismatched hostnames,
cleartext configuration, and wrong credentials. It also verifies that a
failed Hub connection closes the notification channel.

The separate cached-server check passes the stock client through a loopback TLS
gateway configured to reproduce normalized managed HTTPS ingress. It verifies
token issuance, authenticated upgrades on all three channels, and wrong-key
rejection against the Open Jibo server. Live ingress, certificate chains, and
the on-robot OOBE handoff remain separate checks. The fixture and client contain
no stock firmware or enrolled credentials.
