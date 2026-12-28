# Self-hosted setup observations and conversion target

`prepare-self-hosted-readiness.py` joins the existing host prerequisite checker
with a running runtime's redacted configuration profile. It exports a local HTML
page, a JSON observation record and, when the checked conditions pass, a pinned
`target.json` compatible with the AutoMod offline conversion review.

This is a read-only observation/export command. It does not initialize `.env`,
start containers, query or migrate a database, enroll an owner, contact a robot,
or apply conversion changes. It needs Python 3.9+ and the existing Docker/Compose
host path. Continue to use the [self-hosted runbook](self-hosted-runbook.md) for
installation, secrets, persistence and recovery.

The API loads its bundled experience catalog before accepting requests. Startup
may take longer on a cold host while that local content is read; loading progress
appears in the API logs. A successful `/health` response comes after this warmup,
so the first interaction does not perform that catalog load. Unrelated turns do
not fetch the holiday calendar; holiday greetings still use the selected loop's
calendar. This initialization does not change the configuration-only scope of
`/health/self-hosted` or certify a database, provider, robot or conversion.

## Run

Run from the `OpenJibo` folder of a trusted checkout or from the root of the
[verified standalone tools folder](standalone-preview-tools.md).
Use a runtime with `GET /health/self-hosted`. The signed
[`runtime-preview-41768412801` portable release](integration-transfer-runtime-preview-20261103.md)
exposes this route. Older previews without it return an attention report.
This command leaves the deployed runtime and image in place.

Windows:

```powershell
py -3 scripts/cloud/prepare-self-hosted-readiness.py `
  --api-origin http://192.168.50.20:8080 --hub-origin http://hub.local:8080 `
  --allow-isolated-http --output C:\review\new-server-observations
```

macOS/Linux:

```bash
python3 scripts/cloud/prepare-self-hosted-readiness.py \
  --api-origin http://192.168.50.20:8080 --hub-origin http://hub.local:8080 \
  --allow-isolated-http --output /review/new-server-observations
```

When observing a source-built runtime from a Linux ARM64 host with a Linux ARM64
Docker engine, add `--native-arm64-source` to select the
[ARM64 host prerequisite check](platform-setup-guide.md#check-prerequisites-first).

Replace example origins with your selected server addresses. HTTP requires the
explicit isolated acknowledgement and a private/LAN or `.local` address; HTTPS
uses normal host certificate validation. URLs containing credentials, arbitrary
paths, query or fragment delimiters, or unsupported host syntax are refused.
Choose a robot-facing address for both origins. Loopback addresses and names
under `.localhost` are accepted only for `--probe-origin`. Wildcard bind
addresses, such as `0.0.0.0` and `::`, cannot be used as origins.
Use standard dotted-decimal IPv4 or bracketed IPv6 for IP literals. DNS names
with a decimal or hexadecimal final label are rejected because some clients
can interpret them as IPv4 addresses.

For local setup inspection before exposing the API to the selected LAN, add
`--probe-origin http://127.0.0.1:8080`. This observes local configuration but
**withholds target export** because the probed API differs from the selected
robot-facing origin. Probe the actual selected API origin before exporting its
target.

## Check the Hub transport

Add `--check-hub-transport` to either command above to check the selected
Hub from the computer running the report. For isolated HTTP, `tcp-connected`
means the port accepted a TCP connection. For HTTPS, `tls-verified` also
requires a successful TLS handshake with the selected hostname and the host's
normal certificate trust. A failed requested check produces an attention report
and withholds the target. Review `hubTransportStatus` in the HTML or JSON, fix
the selected address, port or TLS configuration, and rerun with a new output
folder.

The transport probe sends no HTTP or WebSocket request and uses no robot
credential. Use the separate issued-token and robot-network checks to verify
the Hub routes, stock TLS trust and device connectivity.

The output parent must exist and the output directory must be new. Exit 0 means
the checked host/configuration/origin conditions passed and a target was exported.
Exit 2 can mean either a complete attention report or an input/export refusal;
stdout's `reportExported` and a terminal `readiness.json` distinguish them. Without
a completed report and matching file hashes, partial output is incomplete.

## Verify a copied conversion target

Save `reportSha256` from the original successful export separately from the
files you transfer. On the receiving computer, put `readiness.json` and
`target.json` together in one folder. From the trusted checkout or extracted
tools folder described above, verify the pair against the original hash:

```bash
python3 -B scripts/cloud/prepare-self-hosted-readiness.py --verify-target /path/to/copied-packet YOUR_REPORT_SHA256
```

On Windows, use `py -3 -B` in place of `python3 -B` and quote the packet path
if it contains spaces. A successful result prints `targetVerified: true` and
the target hash. From the published preview tools ZIP, use this verification
step and then pass the verified `target.json` to the offline AutoMod planner:

```bash
python3 -I -B /path/to/AutoMod/conversion_plan.py --inventory /path/to/inventory.json --target /path/to/copied-packet/target.json --output plan.json
```

Use `py -3 -I -B` for the same planner command on Windows. If your planner's
help lists `--target-file-sha256`, pass the reported `targetSha256` to it.
Verification checks transfer integrity against the hash you retained. Robot
compatibility, installation and apply readiness are separate checks.

If verification reports a missing file or a mismatch, copy both files again
from the same export without opening and saving them in an editor. Use the
original `reportSha256` printed by the exporter. If the report says the target
was withheld, resolve the listed checks and export a fresh packet first.

### Verify and export an offline plan in one step

Use a current JiboExperiments checkout, or a tools bundle whose readiness CLI
accepts `--plan-target --help`. Supply the original report hash, a trusted local
`conversion_plan.py` from AutoMod Dev, your existing inventory, and a new output
path. With the published `preview-tools-e54516ca1a32` ZIP, follow the two-step
handoff above.

```bash
python3 -I -B scripts/cloud/prepare-self-hosted-readiness.py --plan-target /path/to/copied-packet YOUR_REPORT_SHA256 --automod-planner /path/to/conversion_plan.py --inventory /path/to/inventory.json --output plan.json
```

The handoff verifies the copied packet and sends the verified target directly to
AutoMod's offline planner in memory. Review `preparationBlockers` in the resulting
plan. The combined command performs no device discovery, server probes or apply.

## What is observed

The host checker makes its existing read-only Docker/Compose queries on the
selected context. A separate supervised Python child makes one unauthenticated
GET to `/health/self-hosted`; no credentials, cookies, proxy configuration or
redirects are used. Response bytes are limited to 8 KiB. The parent kills and
reaps a child exceeding `--timeout` (default 5 seconds, 1–30). The host checks
have their own per-command timeout, and the optional Hub probe has its own
supervised child with the same deadline. Reports include the selected origins
and redacted status fields.

The runtime route is available only in explicit `self-hosted-isolated` mode and
returns a fixed configuration schema. State/personal-memory backend names are
allowlisted; owner, robot, connection string, credential, inventory and replica
data are absent. It is a cheap configuration snapshot with no state-store query.
All connectivity/robot/apply claims remain false. PostgreSql must be explicitly
configured for both stores for this Compose-starter export path; a configured
backend does not establish that its database is reachable or its schema is valid.

An exported `target.json` uses `openjibo.conversion-target.v1`, `mode: isolated`,
`providerId: self-hosted`, and the selected API origin. The report records its raw
and canonical SHA-256 plus a file index. Use that file as the target input when
preparing the [AutoMod review](https://github.com/Jibo-Revival-Group/JiboAutoMod).
The report's selected Hub origin can inform the separate endpoint manifest;
credential region must come from appropriate robot/storage evidence, not this
server. No other conversion input is manufactured by this export.

The report and HTML distinguish observations from installation acceptance.
`engineToRuntimeAssociationVerified`, `runtimeImageDigestVerified`, database
connectivity/migrations, restart persistence/restore, robot networking/protocol,
OOBE/repeat deployment, `installCertified` and `readyForApply` remain false.
Runtime JSON is a self-report, not authenticated provenance. Host TLS acceptance
does not verify a robot trust store. No ARM64/emulation support is added by export.

## Multiple robots and OOBE

The tokenless single-robot compatibility setting admits one client address at a
time. It is not multi-robot enrollment. Use issued tokens or separately isolated
instances when rehearsing multiple robots; this tool never enables that setting.
The [three-robot test plan](oobe-and-repeat-deployment-test-plan.md) separates the
existing robot, two incoming OOBE units, first deployment, repeat server startup,
and later separately scoped reset/recovery tests. A fresh OOBE robot may have no
credential region; the current credentialed conversion review must not infer one.

CI exports synthetic packets on all three OSes and checks the actual disposable
runtime route before and after stack restart. When a target is exported, CI
copies and verifies the two handoff files and passes the verified copy to
AutoMod in the published starter rehearsal. That verifies the wire and
transfer contracts. It does not certify real robot deployment, data survival,
host installation, recovery or a newly published runtime image.

The [signed portable rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46829987207)
also exported a matching target from the running release on a disposable Linux
Docker bridge. The reviewed AutoMod planner accepted the exact target and
retained its missing audit, calibration and storage recovery blockers. This
proves the configuration-to-plan handoff for that release. Reachability from a
physical Jibo, Hub sockets, ownership and conversion still require separate evidence.
