# Choose a hosting and conversion path

Status: November 2026. This page connects the existing tools and records the
remaining delivery work. The runtime is running on managed infrastructure;
public paid enrollment and complete automatic conversion are still gated.

## Start here

| Your goal | Starting point | What you operate |
| --- | --- | --- |
| Use managed hosting | [Managed service](https://cloud.openjibo.com), subject to its enrollment status | Your robot and account; the provider operates hosting |
| Find robot help or another provider | [Jibo Revival Project](https://www.jiborevival.com/) and [community server directory](https://servers.jiborevival.com/) | Follow the selected provider's compatibility and setup instructions |
| Host on your own computer or server | [Self-hosted setup by platform](#self-hosted-setup-by-platform) | Runtime, database, secrets, backups, updates and network access |
| Convert or recover a robot | [Conversion and device preparation](#conversion-and-device-preparation) | A separate USB/device procedure, followed by a selected hosting target |
| Develop the runtime | [Local cloud quickstart](local-cloud-quickstart.md) | Source-built development services |

Self-hosting does not require buying managed membership. Hybrid owner-fleet and
multi-owner provider admission have separate trust and identity requirements;
starting a container does not enroll either. Choose the hosting target before
planning device changes.

## Host and architecture matrix

The operating system running the tools, the Docker engine's operating system
and CPU, and Jibo's installed software are separate compatibility dimensions.
Linux containers are required even when the computer runs Windows or macOS.

| Tool computer | Existing self-hosting entry point | Current evidence and limit |
| --- | --- | --- |
| Linux x86-64 | Bash Compose launcher; reviewed published-preview preparer/launcher | Portable and opt-in AVX2 have native install, account-boundary, replacement-container, restore and recorded-speech evidence for [the exact integration-transfer preview](integration-transfer-runtime-preview-20261103.md). Physical robot acceptance remains separate. |
| Windows x86-64 | PowerShell Compose source/digest launcher; current Python preview launcher with local Docker Desktop Linux engine | The signed portable preview passed fresh install, persistence, separate-volume restore, account boundaries and recorded speech. The [published portable pair](preview-upgrade-recovery-20261103.md#windows-portable-signed-upgrade-and-recovery) passed a cross-version rehearsal. The opt-in AVX2 preview passed fresh start and same-release recovery. Physical-robot and other version-pair checks remain open. See [Windows instructions and results](windows-portable-runtime-preview-20261103.md). |
| macOS Intel | Bash Compose source/digest launcher with a Linux Docker engine | Script path exists; complete native host acceptance remains required. The published-preview Python launcher currently refuses this host. |
| Linux ARM64 | Bash Compose launcher from source; use the ARM64 preflight below | Native Ubuntu ARM64 passed [first and repeat startup](self-hosted-runbook.md#3-build-and-start-the-stack), [separate-volume restore](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation), and [synthetic speech and sockets](ffmpeg-audio-candidate.md#native-linux-arm64-source-rehearsal). Physical Raspberry Pi and published ARM64 images remain open. |
| macOS Apple Silicon | Tooling can inspect the selected Docker engine | macOS Docker on Apple Silicon and emulation still require their own acceptance evidence. Current reviewed preview images are Linux/amd64. |

Portable and AVX2 are CPU build profiles, not operating systems. Portable is the
default preview; AVX2 requires checks on the actual engine host. A remote Docker
context may use a different OS or CPU from the computer where the command runs.
The [integration-transfer preview record](integration-transfer-runtime-preview-20261103.md)
binds the newer opt-in runtime to its exact source, image and archive hashes and
describes its test limits. The [older guarded-source preview record](guarded-source-preview-publication-20261011.md)
remains historical; older evidence does not certify a new image or operating system.

## Check prerequisites first

From a trusted source checkout's `OpenJibo` directory, use Python 3.9 or newer:

```powershell
# Windows
py -3 scripts/cloud/inspect-openjibo-host.py
```

```bash
# Linux or macOS
python3 scripts/cloud/inspect-openjibo-host.py
```

Add `--published-preview` when preparing a published preview on Windows or
Linux. It checks for an x86-64 tool computer, a Linux/amd64 Docker engine and
Compose 2.24.4 or newer. Use the default check for source-build prerequisites,
including the macOS source-build path. The preview launcher performs additional
checks on the chosen release, daemon memory, disk space and project name.
For a published preview, choose a local Docker context first. The checker and
launcher ignore `DOCKER_*` environment overrides and pin the selected local
Unix socket on Linux or local named pipe on Windows for their Docker probes.
To host on a separate machine, open a terminal
on that machine and run its platform guide there.

For the portable Linux ARM64 source candidate, run this explicit check from
`OpenJibo`:

```bash
python3 scripts/cloud/inspect-openjibo-host.py --native-arm64-source
```

This checks the Linux ARM64 host, the selected Linux ARM64 Docker engine and
Compose v2. For the tested build and speech configuration, follow the
[native ARM64 rehearsal](ffmpeg-audio-candidate.md#native-linux-arm64-source-rehearsal).

The checker queries Compose and the Docker engine with a five-second deadline
for each query. Published-preview mode first inspects the local context and
stops before querying a remote engine. Source modes use the selected Docker
context. The checker does not initialize `.env`, download images, build, start containers, migrate a
database or contact a robot. Docker itself may contact its configured engine.
It reports only allowlisted status and platform fields; it does not print
environment variables, daemon responses, paths or configuration secrets.

Exit `0` means these prerequisites passed. Exit `2` means follow the reported
next action and rerun the check. Neither exit certifies image trust, available
resources, AVX2, networking, installation, data recovery or conversion.
Use `--timeout 15` for a slow engine, up to 30 seconds per query. Use `--json`
for a redacted report that can accompany a support request.

## Self-hosted setup by platform

- **Linux x86-64** — use the [signed preview walkthrough](https://openjibo.com/downloads.html#check)
  for a fresh local Ubuntu install.
- **Windows x86-64** — use the [Windows portable preview guide](windows-portable-runtime-preview-20261103.md)
  with Docker Desktop running Linux containers.
- **Linux ARM64** — build from source on the [Linux ARM64 setup path](#linux-arm64-setup).
- **macOS** — follow the [macOS setup paths](#macos-setup) for Intel or Apple Silicon.

### Linux ARM64 setup

Run these steps on the actual Linux ARM64 host. On hosted Ubuntu 24.04 ARM64,
revision `ba57e4bdbd64095edfd8aca46d6415ec03af8423` passed fresh and repeat
startup and a separate-volume restore of both databases and API data. A
separate audio candidate at the same revision passed recorded speech and the
authenticated socket checks. Physical Raspberry Pi and signed ARM64 downloads
remain open. [Source install and recovery](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/52141201096) ·
[Speech and sockets](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/52141270734)

1. Install Docker with Compose v2, start the local engine, and run the
   [ARM64 host check](#check-prerequisites-first) from `OpenJibo`.
2. Follow the [portable ARM64 source rehearsal](ffmpeg-audio-candidate.md#native-linux-arm64-source-rehearsal)
   for the exact tested revision and source build settings. Configure a new
   installation with the [runbook](self-hosted-runbook.md) and bind the first
   test to loopback.
3. Complete the [local verification](self-hosted-runbook.md#6-verify-the-stack)
   and [separate-volume restore rehearsal](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation)
   before using the installation for a robot.

### macOS setup

**Intel Mac:** Docker Desktop's Linux engine and the Bash source launcher
provide an experimental path. Start Docker Desktop, open the trusted source
checkout, and check the selected engine from `OpenJibo`:

```bash
python3 scripts/cloud/inspect-openjibo-host.py --json
```

Look for `engineOs: linux` and `engineArchitecture: amd64` in the report.
Then follow the [source runbook](self-hosted-runbook.md#1-prerequisites) in a
disposable project. Native macOS startup, persistence, and restore still need
acceptance evidence.

**Apple Silicon:** Docker Desktop and emulation need separate acceptance. For
a tested host path, run the server setup on a separate Linux host and use the
Mac to administer it. Follow [Linux ARM64 setup](#linux-arm64-setup) or the
[signed Ubuntu x86-64 walkthrough](https://openjibo.com/downloads.html#check)
on that computer. For hosting without a separate computer, check the
[managed preview](https://cloud.openjibo.com/) and the
[community server directory](https://servers.jiborevival.com/) for availability.

## Start self-hosting

After starting the signed integration-transfer preview or a source build
containing the self-hosted profile endpoint, use
the [setup observation and target export flow](self-hosted-readiness.md). It
connects host checks and a redacted runtime configuration snapshot to an AutoMod
target, while retaining the unverified installation/robot gates. The
[OOBE/repeat deployment laboratory plan](oobe-and-repeat-deployment-test-plan.md)
tracks first and repeated deployment separately from real device acceptance.

Continue with the [self-hosted runbook](self-hosted-runbook.md) to initialize
per-install encryption values, set the database password, retain recovery
material and choose source or digest mode. The existing startup commands are:

```powershell
# Windows / PowerShell, from OpenJibo
.\scripts\cloud\Invoke-OpenJiboSelfHostedStack.ps1 -RunMigration
```

```bash
# Linux / macOS / Bash, from OpenJibo
bash scripts/cloud/invoke-openjibo-self-hosted-stack.sh --run-migration
```

These commands perform installation work: they may create `.env`, build images,
start services and run migrations. Configure the runbook's required values first.
Both launchers quietly validate Compose configuration before startup. Keep the
encryption keys with the database backup; an upgrade must preserve existing keys.

For a reviewed prebuilt image, the same launchers accept `-Image` or `--image`
with an exact `registry/repository@sha256:<64 lowercase hex>` reference; tags
are rejected. Use a release's verified identity and instructions rather than
guessing a current digest. Avoid `--skip-build` / `-SkipBuild` in digest mode.

The targeted [published-preview preparation and launch path](published-starter-provenance-20261006.md)
verifies reviewed release identities and provenance, prepares a new directory,
and requires an explicit start. Use the current trusted checkout and the
[`runtime-preview-41768412801` instructions](integration-transfer-runtime-preview-20261103.md)
for native Linux portable/AVX2 or [Windows portable](windows-portable-runtime-preview-20261103.md).
The fresh launcher refuses macOS. On Windows, AVX2 requires the
[explicit Docker Desktop opt-in](windows-portable-runtime-preview-20261103.md#opt-in-avx2-on-windows).
The [download page](https://openjibo.com/downloads.html) includes a version-pinned
guide. When calling the preparer directly, pass the release version explicitly.
Preparation and host checks do not certify an upgrade
or physical robot conversion.

For this newer runtime, a different portal account sets up calendar and Home
Assistant again; same-account re-pairing preserves settings. Review
[ownership boundaries](integration-ownership.md) and [backup/restore](self-hosted-recovery.md)
before upgrading. Updated source backup receipts flag configurations that need
separate integration retention; published archives keep their original scripts.

After startup, follow the runbook's health, database persistence, backup/restore,
network and device checks. If you started the Linux preview with sudo Docker
access, use the [matching backup procedure](self-hosted-recovery.md#capture-a-preview-started-with-sudo-docker-access).
Keep a known-working image and matching recovery
material before upgrading. HTTP isolated operation and tokenless compatibility
are separate choices described in the [single-robot guide](single-robot-http-self-hosting.md).

## After the local server preview

The Ubuntu and Windows signed previews listen on your computer's loopback
address. Keep that installation for local checks and practice.

- **Use your own server with a Jibo.** Set up a separate installation for the
  intended network using the [self-hosted runbook](self-hosted-runbook.md).
  Rehearse a restore and check the server at the API address you intend the
  robot to use. Follow the [target export guide](self-hosted-readiness.md)
  to prepare the AutoMod review for that address. Confirm the Hub path and your
  robot's build compatibility before changing the robot.
- **Use a hosted provider.** Check current enrollment and firmware support with
  [OpenJibo Cloud](https://cloud.openjibo.com/) or a
  [community provider](https://servers.jiborevival.com/).
- **Practice first.** Run the [offline conversion demo](offline-conversion-review-preview-20261104.md)
  on Windows, macOS or Linux. For a real conversion or provider switch, start
  by [choosing the right recovery backup](#choose-the-backup-that-matches-your-task).

## Conversion and device preparation

### Find the next step for your robot

| What you see | Where to start |
| --- | --- |
| Your Jibo already works with a provider | Keep that setup while you evaluate a new server. For a planned move, confirm the new provider supports your installed build, then [choose the right backup](#choose-the-backup-that-matches-your-task). |
| Your Jibo is new or factory-reset and shows first-time setup | Ask [Jibo Revival](https://www.jiborevival.com/) for the supported path for your build. Keep verified recovery material for this robot before installing anything. The OpenJibo factory onboarding path is still in testing. |
| Your Jibo is stuck after a setup or software change | Use the [recovery guide](#recover-after-setup-fails) to identify the last change and the matching recovery material. |
| You want to practice without connecting a robot | Use the [offline conversion-review demo](offline-conversion-review-preview-20261104.md) on Windows, Linux or macOS. |

When comparing a [community server](https://servers.jiborevival.com/),
[OpenJibo Cloud](https://cloud.openjibo.com/) or your own server, confirm that
it supports your robot’s build and can enroll it. OpenJibo Cloud signup is closed
to the public. For your own server, start with the
[self-hosted setup guides](#self-hosted-setup-by-platform).

To try the current interface without a robot, use the
[released offline conversion-review demo](offline-conversion-review-preview-20261104.md).
It includes the v3 backup-GPT/MBR review and separate blank-credential intake.
The guide gives exact release/hash and OS entry points, and explains why Apply
is unavailable. It performs no robot conversion.

For a graphical walkthrough of the community conversion flow, see the
[Jibo Revival Conversion Preview](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/3f5cb17fe8418812d5c26b6573c3e0f42ad0940b/Docs/owner-preview.md).
The [packaged preview checks](https://github.com/Jibo-Revival-Group/JiboAutoMod/actions/runs/52306844061)
passed on Windows x64, Linux x64, Intel Mac and Apple Silicon. These CI
candidates use sample data to show the screens from setup through verification.
For a real robot, use the community host support matrix and the recovery
instructions for the installed firmware.

JiboAutoMod owns USB/device mutation; this runtime repository owns server and
protocol configuration. Start from its [repository and current instructions](https://github.com/Jibo-Revival-Group/JiboAutoMod)
and the [community host support matrix](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/Dev/Docs/host-support.md).
For server integration, use this repository's [device bootstrap](device-bootstrap.md) and
[mode-conversion plan](open-jibo-mode-conversion-plan.md).
Use instructions for the actual selected branch and tool version: OS entry
points and recovery methods differ. The existence of Linux, macOS or Windows
code is not a completed hardware support claim.

The easy-button product must connect these stages in one guided flow:

1. Inspect host prerequisites and robot release/partition state without writes.
2. Select isolated self-hosting, hybrid owner-fleet or a named managed provider.
3. Create immutable device-specific recovery material and show the exact plan.
4. Apply the selected, confirmed profile through the proven bounded writer.
5. Read back changes, verify provider/identity, then exercise API, socket and speech paths.
6. Export redacted diagnostics and provide verified rollback or provider switching.

The firewall/access tool alone is not complete conversion. Do not silently
choose a paid provider, infer cloud ownership from legacy credentials or make
offline conversion depend on the managed service. Preserve personal and
calibration data. Unknown device layouts require an audit result, not guessed writes.

### Choose the backup that matches your task

| Task | Keep this recovery material |
| --- | --- |
| Recover the robot's original storage after a conversion | Keep the verified recovery image for that exact robot. Use the supported backup and verification steps for your tool computer and robot in the [JiboAutoMod instructions](https://github.com/Jibo-Revival-Group/JiboAutoMod). |
| Practice first-time provisioning on Ubuntu | [Use a detached copy of a verified backup](oobe-and-repeat-deployment-test-plan.md#rehearse-provisioning-against-a-verified-backup). Keep the original verification receipt and device credentials private. |
| Rebuild a self-hosted OpenJibo server | Use the [server backup and recovery guide](self-hosted-recovery.md) to capture its data and configuration. Retain the matching recovery material for that installation. |
| Recover supported device data from a managed backup | Scheduled robot backup and assisted restore are in qualification. Keep your device recovery image available while that path is being tested. |

## Recover after setup fails

Start with the last change you made. Keep your original robot backup and
verification receipt, the server's previous address and software version, and
any setup notes you already have.

| What happened | First check |
| --- | --- |
| Jibo stopped at the welcome or waiting screen after a device change | Record the screen and the last completed step. Use the recovery instructions for that exact robot and tool version. If you are unsure that the backup belongs to this robot or that its verification passed, ask the [Jibo Revival community](https://www.jiborevival.com/) before writing to the device. |
| A self-hosted server started, but Jibo cannot connect | Use the server address you intend Jibo to reach. Check that the server starts and follow the configuration checks in the [self-hosted readiness guide](self-hosted-readiness.md). A loopback address such as `127.0.0.1` only reaches the computer it is run on. Keep the previous working server available while checking the new one. |
| A self-hosted server lost data or settings after an update | Keep the original volumes and matching keys. Verify the saved backup and rehearse its restore in a separate project before changing the existing installation. Follow the [self-hosted recovery guide](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation). |
| A managed or community provider stopped accepting your connection | Check the account, server address, and any service notice with that provider. If you are considering a change of provider, start with the [community server directory](https://servers.jiborevival.com/) and confirm support for your Jibo's installed software. |

When asking for help, share the screen text, tool version, and last successful
step. Keep passwords, credentials, recovery images, and private backup receipts
out of public posts.

## Delivery checklist

| Milestone | Acceptance required before calling it delivered |
| --- | --- |
| Live managed platform | Verified public origin/sign-in, durable ownership assignment, runtime credential enforcement, recovery and support; metering/entitlement/subscription gates before paid enrollment |
| Windows self-hosting | Fresh Linux-engine install, startup, real device sockets/speech, restart persistence, isolated restore and update/rollback |
| macOS self-hosting | Same host acceptance; record Intel and Apple Silicon separately, including actual engine architecture |
| ARM64 | Reproducible native image, provenance, speech/model compatibility and complete host acceptance; emulation is a separately labeled experiment |
| Easy conversion | Host/robot compatibility matrix, audit/plan/export, immutable recovery, bounded apply/readback, provider handoff and hardware rollback evidence |
| Documentation | Versioned OS instructions, exact tested release identity, prerequisites, recovery, redacted support export and known issues linked from the main entry points |

Keep the full distribution queue in [official distribution](official-distribution-plan.md)
and robot build/OTA work in its [separate plan](robot-build-and-ota-plan.md).
Container updates, server installation and robot OS conversion require their
own tests and recovery procedures.
