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

The module makes no on-device configuration changes. Keep enrollment and route
settings in the existing reversible provisioning flow. This package supplies the
client to invoke from that flow after enrollment. It does not replace the
proprietary server service or install a boot hook.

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
