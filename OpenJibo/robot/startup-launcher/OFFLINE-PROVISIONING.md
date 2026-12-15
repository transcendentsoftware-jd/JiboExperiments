# Reversible offline provisioning trial

For an enrolled OOBE lab using the owned API, Hub, and notification client, use
the [post-enrollment route handoff](../route-binding/README.md). In the extracted
provisioning ZIP, that guide is at `route-binding/README.md`. Its route profile
is published after the issued credentials and revoked before rollback restores
them.

Use this lab ZIP on Ubuntu with Python 3.10 or newer. It operates on a private,
detached Linux directory containing copies of four robot files. It has no
network transport and makes no server or robot calls. Use the synthetic suite
first. Do not mount a robot, boot a robot, or point the helper at a live root.

```bash
umask 077
trial=$(mktemp -d "$HOME/openjibo-provisioning-lab.XXXXXX") &&
python3 -m zipfile -e "$HOME/Downloads/openjibo-provisioning-offline-v3.zip" "$trial" &&
cd "$trial" &&
python3 -B -m unittest -v
```

For an operator-reviewed offline copy, create a private `copy` directory
with the following paths. Preserve the original bytes, permissions and
ownership when copying. The helper will refuse symlinks, hard-linked files,
extended attributes and mount points within the copy.

- `usr/local/etc/jibo-jetstream-service.json` with a `HubClient.region-settings` object
- `usr/local/etc/jibo-server-service.json` with a `NotificationSubsystem` object
- `var/jibo/mode.json` with a supported stock mode
- `var/jibo/credentials.json` if it exists on the baseline

If the detached backup is missing the Jetstream file, leave it absent in the
copy. For the offline rehearsal only, add
`"allowMissingJetstreamForOfflineRehearsal": true` at the top level of
`issued.json`. Prepare reports `syntheticJetstream: true`. Apply creates a
synthetic Jetstream config from the supplied routes, and rollback verifies its
removal. This case does not establish that the study firmware reads that file
or that the stock Jetstream service is installed.

Create a mode-0600 `issued.json` beside the copy. Use the device credentials
issued for the chosen server and substitute that server's actual route values.
The example is synthetic. The helper validates the credential document's shape
and installs the values supplied. Server authorization and reachability are
separate checks. Keep the input and journal private.

```json
{
  "credentials": {
    "accessKeyId": "synthetic-key",
    "secretAccessKey": "synthetic-secret-for-lab-only",
    "region": "lab"
  },
  "apiHost": "api.study.home.arpa",
  "apiPort": 443,
  "hubHost": "hub.study.home.arpa",
  "hubPort": 443,
  "socketSuffix": "-socket.study.home.arpa",
  "mode": "normal"
}
```

Commands from the extracted directory, after preparing the offline copy and input:

```bash
chmod 700 copy
chmod 600 issued.json
state=$(mktemp -d "$PWD/journal.XXXXXX")
python3 -B offline_provisioning.py prepare --root copy --state "$state" --input issued.json
python3 -B offline_provisioning.py apply --root copy --state "$state"
python3 -B offline_provisioning.py status --root copy --state "$state"
python3 -B offline_provisioning.py rollback --root copy --state "$state"
python3 -B offline_provisioning.py status --root copy --state "$state"
```

Run commands individually and check each receipt. Apply should report
`candidateInstalled: true`. Rollback should report `baselineRestored: true`.
Rollback verifies original bytes, owner, group and permission bits, and removes
credentials that were absent at baseline. The journal is retained and contains
both versions of the credentials. Use a fresh journal for each new trial.

If interrupted, retain the same tree and journal. Run `status`; if it shows
`unexpectedChanges: false`, rerun the interrupted action or use `rollback`.
If `pendingStagedFiles` is positive, the process exited before it could publish
or remove one or more staging files. The next apply or rollback for the same
trial clears those files. Expect zero after recovery. If the first preparation
exited before creating the journal, rerun `prepare` with the same inputs.
Once rollback begins, the old journal cannot apply again. If
`unexpectedChanges: true`, preserve the tree and journal for inspection.
Keep the tree quiescent for the trial. Each file is replaced atomically,
and the journal supports recovery across the four replacements.

The offline write set covers the Jetstream API/Hub routes, notification socket
suffix, credential document and stock boot mode. Hardware enrollment and
reconnect still require a separate attended test for native credential
consumption, DNS, TLS, and stock boot compatibility.
