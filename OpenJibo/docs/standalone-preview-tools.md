# Standalone tools for the Open Jibo server preview

This tools ZIP contains the Python scripts for preparing, checking, starting,
and recovering an Open Jibo server preview. It runs from an extracted folder
with Python 3.9 or newer and needs no Git checkout. The tools ZIP is separate
from the signed runtime starter. Use a trusted publisher-provided ZIP and
verify its independently supplied SHA-256 before extracting or running code.
A ZIP built locally is a source artifact. Use release assets only when the
project publishes and identifies them through its verified downloads.

## Prepare a fresh preview

Use native Linux x86-64 or Windows x86-64 with Docker Desktop in Linux-container
mode. Use GitHub CLI with `gh attestation verify`. Linux also needs Bash and
OpenSSL. Select a new private installation folder with an existing parent.
From the extracted tools directory, run the commands below using the Python 3
command available on your computer. On Windows use `py -3` in place of `python3`.

```text
python3 -I -B scripts/cloud/inspect-openjibo-host.py --published-preview
python3 -I -B scripts/cloud/prepare-published-starter.py --channel preview --version runtime-preview-41768412801 --cpu-profile portable --destination PATH_TO_NEW_PREVIEW --download-with-gh
python3 -I -B scripts/cloud/launch-published-starter.py --directory PATH_TO_NEW_PREVIEW --project openjibo-preview --port 8099
```

Replace `PATH_TO_NEW_PREVIEW` with your path and quote it if it contains spaces.
The host check uses a local Docker context. If it reports `docker-local-context`,
select a local engine on this computer before preparing the preview.
Use a new project name and a free loopback port. On Linux, add `--sudo-docker` to
the launcher command if your local Docker access requires sudo. Preparation
verifies the runtime starter's signed provenance. The launcher preflight
checks the host, installed files, project, and port without starting services.

Read the prepared preview's README. After preflight succeeds, rerun the
launcher command with `--start`. Check the printed health URL on the same
computer. Keep the folder, project name, port, and private settings. Use the
same arguments with `--status`, `--stop`, or `--resume` for that installation.
The [platform setup guide](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/platform-setup-guide.md)
has the host requirements and paths to robot setup once a server is ready.

## Prepare a target for JiboAutoMod

When you have configured the preview with its robot-facing addresses, run
this from the extracted tools folder. Replace both example origins with
those of your API and Hub, and choose a new output folder. Use `py -3` on
Windows in place of `python3`.

```text
python3 -I -B scripts/cloud/prepare-self-hosted-readiness.py --api-origin http://192.168.50.20:8080 --hub-origin http://hub.local:8080 --allow-isolated-http --check-hub-transport --output observations
```

The HTTP example is for an isolated private network. With HTTPS, use your
HTTPS origins and omit `--allow-isolated-http`. The readiness command
checks the selected addresses and the server's redacted configuration. A
default loopback-only preview needs a robot-facing address configuration
before it can export a target.
Follow the [readiness and target guide](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/self-hosted-readiness.md)
for an observation from loopback and help interpreting the report.

When the command reports `targetExported: true`, save its `reportSha256`
separately. Keep `readiness.json` and `target.json` together. You can use the
same standalone tools to verify the packet on the receiving computer.

```text
python3 -I -B scripts/cloud/prepare-self-hosted-readiness.py --verify-target observations ORIGINAL_REPORT_SHA256
```

After `targetVerified: true`, use that exact `target.json` in the
[JiboAutoMod offline conversion plan](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/Dev/Docs/conversion-preparation.md).
If your planner's help lists `--target-file-sha256`, pass the
`targetSha256` from the verification output to that option. This binds
the plan to the file bytes you verified.
The [combined offline handoff](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/self-hosted-readiness.md#verify-and-export-an-offline-plan-in-one-step)
uses a current JiboExperiments checkout or a bundle that supports
`--plan-target --help`. Use the two-step handoff above with
`preview-tools-e54516ca1a32`.
Device inventory, compatibility, and recovery evidence are required
before applying a conversion.

## Back up or recover an existing preview

Use the [private backup and recovery guide](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/self-hosted-recovery.md)
to preserve the original installation before changes. The included upgrade
and separate recovery commands cover the
[reviewed portable release pair](https://github.com/transcendentsoftware-jd/JiboExperiments/blob/main/OpenJibo/docs/preview-upgrade-recovery-20261103.md).
Keep backups, passwords, and robot identities private. Use the
[Open Jibo downloads page](https://openjibo.com/downloads.html) or
[Jibo Revival](https://www.jiborevival.com/) for the other setup paths.
