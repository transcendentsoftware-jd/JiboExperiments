# Runtime preview on Windows Docker Desktop

The fresh preview launcher supports Windows x86_64 with a local Docker Desktop
Linux daemon. It uses the signed starter's existing PowerShell initializer;
Bash and OpenSSL are not Windows launcher prerequisites. Native Linux launch
behavior remains available. Portable is the default on Windows. The AVX2
profile of this exact preview has a [Windows opt-in](#opt-in-avx2-on-windows).

The runtime remains `runtime-preview-41768412801`, source
`cb33f0c46aacfa062e3fb351196f6e3be2641d8a`. This launcher update does not rebuild
or replace its image or signed ZIP. Portable image:

```text
ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a
```

## Prepare and check

On Windows x86-64, start Docker Desktop in Linux-container mode. Use PowerShell,
Python 3.9 or later with the Windows Python launcher (`py`), and GitHub CLI with
attestation verification support. The check needs at least 4 GiB RAM in Docker,
1 GiB available on Windows, and 3 GiB free on the installation drive. Use a local
Docker Desktop context.

Use the [verified tools ZIP and PowerShell unpack steps](https://openjibo.com/downloads.html#standalone-tools).
Continue in the extracted tools folder or open PowerShell in the `OpenJibo`
directory of a trusted, current checkout.
The commands create a fresh installation folder under your Windows user profile
and use loopback port 8099. Change the port before running this block if 8099 is
already in use. Keep the same PowerShell window open for the next steps.

```powershell
. {
    $previewChecked = $false
    $previewPort = 8099
    $previewProject = 'openjibo-preview-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
    $previewRoot = Join-Path $env:LOCALAPPDATA 'OpenJibo\Previews'
    New-Item -ItemType Directory -Path $previewRoot -Force -ErrorAction Stop | Out-Null
    $previewDir = Join-Path $previewRoot $previewProject
    $previewArgs = @('--directory', $previewDir, '--project', $previewProject, '--port', "$previewPort")

    $prepareResult = py -3 -I -B scripts/cloud/prepare-published-starter.py --channel preview --version runtime-preview-41768412801 --cpu-profile portable --destination $previewDir --download-with-gh
    if ($LASTEXITCODE -ne 0) { throw 'Preview preparation failed. Read the error above.' }
    $prepared = ($prepareResult -join "`n") | ConvertFrom-Json -ErrorAction Stop
    if ($prepared.provenance_verified -ne $true -or $prepared.docker_started -ne $false) {
        throw 'Expected verified provenance before checking the installation.'
    }

    $checkResult = py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs
    if ($LASTEXITCODE -ne 0) { throw 'Preview preflight failed. Read the error above.' }
    $checked = ($checkResult -join "`n") | ConvertFrom-Json -ErrorAction Stop
    if ($checked.checked -ne $true -or $checked.docker_started -ne $false) {
        throw 'Expected a successful preflight before starting the preview.'
    }
    $previewChecked = $true
    $checked
}
```

Preparation verifies the pinned ZIP and its attestation before extraction.
Preflight checks the host, installation files, Docker project, and loopback port.
Read the README in the prepared folder before starting.

## Start and verify

```powershell
& {
    if ($previewChecked -ne $true) { throw 'Complete Prepare and check in this window first.' }
    py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --start
    if ($LASTEXITCODE -ne 0) { throw 'Startup failed. Keep the installation files and volumes.' }
    Write-Output "Installation folder: $previewDir"
    Write-Output "Open http://127.0.0.1:$previewPort/health on this computer."
}
```

Expect `"health_passed": true` from the launcher and `"ok": true` at the health URL.
Keep the original directory, project name, and port for later use. The launcher
sets up the private environment, pins the image, and disables Azure Speech for
this loopback test. The folder inherits Windows access controls. Keep the
installation and backups private.

When you're ready to use a Jibo, [choose your next setup step](platform-setup-guide.md#after-the-local-server-preview).

## Stop and resume

Run status, stop, and resume separately as needed. If you closed PowerShell,
open it again in the checkout's `OpenJibo` directory and paste this first. Enter
the exact installation folder and the original port when prompted.

```powershell
. {
    $previewArgs = @()
    $previewDir = Read-Host 'Original installation folder'
    $previewPort = Read-Host 'Original loopback port'
    $previewFolder = Get-Item -LiteralPath $previewDir -ErrorAction Stop
    if (-not $previewFolder.PSIsContainer -or $previewPort -notmatch '^[0-9]{2,5}$') {
        throw 'Enter the original preview folder and loopback port.'
    }
    $previewArgs = @('--directory', $previewFolder.FullName, '--project', $previewFolder.Name, '--port', $previewPort)
}
```

```powershell
py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --status
```

```powershell
py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --stop
```

```powershell
py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --resume
```

After stopping, expect `"stopped": true` and `"running": false` for each service.
Stop keeps the files and volumes. Resume requires a completed original
migration and waits for the API to pass health again.
[Capture a backup](self-hosted-recovery.md#capture) while PostgreSQL is running,
then [verify and restore into a separate project](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation).
Preserve files and volumes after a failed start. The fresh launcher refuses
existing project resources.

## Opt-in AVX2 on Windows

Use Windows x86-64 with a local Docker Desktop Linux engine and the exact
`runtime-preview-41768412801` signed AVX2 starter. If you have not already run
the portable preview, cache its pinned image in Docker Desktop:

```powershell
docker --context desktop-linux pull ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a
```

From `OpenJibo`, create a fresh project and select an unused loopback port.
Run the following block. Keep the directory, project and port for future commands.

```powershell
$previewProject = 'openjibo-preview-avx2-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$previewRoot = Join-Path $env:LOCALAPPDATA 'OpenJibo\Previews'
New-Item -ItemType Directory -Path $previewRoot -Force -ErrorAction Stop | Out-Null
$previewDir = Join-Path $previewRoot $previewProject
$previewPort = 8100
$previewArgs = @('--directory', $previewDir, '--project', $previewProject, '--port', "$previewPort")
py -3 -I -B scripts/cloud/prepare-published-starter.py --channel preview --version runtime-preview-41768412801 --cpu-profile avx2 --destination $previewDir --download-with-gh
if ($LASTEXITCODE -ne 0) { throw 'Signed AVX2 preparation failed.' }
py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --avx2-docker-desktop
if ($LASTEXITCODE -ne 0) { throw 'AVX2 preflight failed.' }
py -3 -I -B scripts/cloud/launch-published-starter.py @previewArgs --avx2-docker-desktop --start
if ($LASTEXITCODE -ne 0) { throw 'AVX2 startup failed. Keep the installation files and volumes.' }
```

The read-only check reports `avx2_cpu_probe: required-before-start`. Startup
probes the actual Docker Desktop Linux engine using a disposable, network-disabled
container from the cached portable image. The launcher initializes the AVX2
installation only after the probe passes. Expect `avx2_cpu_probe: passed` and
`health_passed: true`. For repeat startup, use `--resume --avx2-docker-desktop`
with the original `$previewArgs`. The same CPU probe runs before resume.

## Keep the ZIP and attestation

The guided commands keep the prepared installation. If you also want the
original ZIP and attestation for a later rehearsal, download them into a
separate folder. Run this in the same PowerShell window:

```powershell
$downloads = Join-Path $previewRoot ($previewProject + '-release')
New-Item -ItemType Directory -Path $downloads -ErrorAction Stop | Out-Null
gh release download runtime-preview-41768412801 --repo transcendentsoftware-jd/JiboExperiments --dir $downloads --pattern starter-portable-preview.zip --pattern starter-portable-attestation.json
if ($LASTEXITCODE -ne 0) { throw 'The release files could not be downloaded.' }
```

To rehearse from those retained files, use a new installation destination and
pass the files to the same preparer with `--bundle` and `--attestation` in place of
`--download-with-gh`.

When stopping a rehearsal, name the services explicitly so Compose stops
services started from a profile. Use the original installation directory,
project, and both Compose files:

```powershell
Set-Location C:\Jibo\transfer-preview
docker compose --env-file .env -p openjibo-transfer-preview -f docker-compose.yml -f preview-launch.compose.yaml stop --timeout 45 api migrate postgres
docker ps --filter label=com.docker.compose.project=openjibo-transfer-preview
```

Expect no running containers for that project. The environment and volumes
remain available for restart or recovery.

## Recorded Windows acceptance

The exact portable image and signed ZIP passed 38 parent checks on Windows with
Docker Desktop's Linux amd64 daemon. Each installation used fresh named volumes
and loopback port 19997. Tests included three synthetic robot identities and
primary selection, 20 real HTTP/WebSocket account/ownership scenarios, actual
API/PostgreSQL container replacement, full backup verification, separate-volume
restore and six retained-state checks after restart and again after restore.

The shipped-library audit compared canonical IDs, creation timestamps, loop
associations, primary selection, ownership/legacy generations, all stable
encrypted fields and the current owner's original command secret with the
backup. Three encrypted private record generations remained present while only
the current generation appeared via the API. Expected last-seen metadata advanced
after restored Home Assistant reconnect. Binary API-volume bytes and a personal
memory fixture were restored too.

Seven recorded synthetic local-Whisper turns passed with Azure Speech disabled:
three initially, one after restart and three after restore. Node 24's native
WebSocket client used a test EventEmitter adapter and the supported hub-token
URL path; the Linux tests separately exercised the header adapter. These are
fixture observations, not a microphone, physical playback or performance SLA.
No real calendar feed or external Home Assistant server was contacted.

The [Windows portable upgrade rehearsal](preview-upgrade-recovery-20261103.md#windows-portable-signed-upgrade-and-recovery)
also passed recovery from signed `runtime-preview-41757874916` to
`runtime-preview-41768412801`. Keep the original backup when changing versions.

### AVX2 runtime compatibility rehearsal

On Windows x86-64 with Docker Desktop 29.10.1 and a WSL2 Linux amd64 daemon,
all 36 virtual processors exposed the AVX2 build's required flags. The
published portable and AVX2 images each migrated two disposable PostgreSQL
databases and passed three authenticated synthetic Ogg/Opus speech turns.
All six turns matched the expected phrase, returned the cloud-version
instruction and emitted an end-of-turn response. The API logs confirmed local
Whisper for every turn with Azure Speech disabled. The rehearsal used internal
Docker networks and removed its temporary resources.

The AVX2 starter passed signed preparation on the same Windows host. Its archive
SHA-256 was `6124c5876c6f3fb4230ddea4c7a3129c16ede5d63bfb8fb87d255959006f9e50`
and its runtime digest was
`sha256:0751de785ba77dd15725ba76ec5cee6c83624b1946c03eab6c212f64205abe92`.
The first fixture exercised the pinned runtime directly. A subsequent
[launcher rehearsal](#avx2-launch-and-recovery-rehearsal) exercised the same
image through signed preparation, startup, stop and resume, and separate restore.

The local `windows-docker-desktop-avx2-qualification.zip` has the CPU check,
signed preparation receipt, synthetic input and per-turn results. Its SHA-256
is `8f1abbc390fc48b733072442116a84bd2ddcf4fce7d463536dac7c9f73e4fabf`.

### AVX2 launch and recovery rehearsal

The opt-in launcher passed signed preparation, read-only preflight, fresh start,
stop and resume on Windows. Resume kept the original environment, named volumes,
and successful migration container. The backup restored both databases and the
API volume into a distinct project. Recovery writes survived replacement of the
recovered API and a database restart while the original markers stayed unchanged.
One authenticated synthetic speech turn passed with local Whisper after fresh
start, after resume and in the restored installation.

These checks cover a fresh installation and same-release recovery with the
exact signed AVX2 preview. Physical robots and cross-version recovery have
their own tests.

The local `windows-docker-desktop-avx2-launch-recovery.zip` contains the
redacted receipt and fixture driver. Its SHA-256 is
`a7acb43a0fffd068713c97db94712412d4cf13246e157c95f5812897387d37bc`.

### Portable acceptance notes

The original Linux-only guard and a pre-mutation harness report-key mistake were
retained before the Windows feature run. Later read-only checks also retained a
low-disk refusal and a transient Docker command timeout. Only rebuildable output
from explicitly owned worktrees was removed to recover disk space; keys, backups
and Docker volumes were retained. Final source checks passed without initializing
an environment. This is not a claim that every harness attempt passed first time.

All new Windows services are stopped with their private environment, volumes
and backups retained. No physical Jibo or production cloud was changed. AVX2 on
Windows, macOS/ARM/emulation, physical OOBE/repeat deployment and general
version-pair upgrade compatibility remain separate gates.

The December 2 rehearsal used the GitHub CLI download path above. The public
ZIP and attestation verified, and the pinned image passed fresh loopback health.
Synthetic markers in both PostgreSQL databases and the API volume survived an
API container replacement. The verified backup restored into a separate
project with its own volumes, and both projects retained the markers after
restart. Their services were stopped explicitly with backups and volumes retained.
