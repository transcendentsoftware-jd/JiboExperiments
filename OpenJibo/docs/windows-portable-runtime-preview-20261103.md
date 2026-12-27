# Portable preview on Windows Docker Desktop

The fresh preview launcher supports Windows x86_64 with a local Docker Desktop
Linux daemon. It uses the signed starter's existing PowerShell initializer;
Bash and OpenSSL are not Windows launcher prerequisites. Native Linux launch
behavior remains available. AVX2 retains its confirmed native Linux requirement;
select portable on Windows.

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

Open PowerShell in the `OpenJibo` directory of a trusted, current checkout.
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
The fixture exercised the pinned runtime directly. The current public launcher
still refuses AVX2 on Windows. Startup through an AVX2-capable launcher,
restart persistence and separate-volume restore are open under
[HOST-WIN-AVX2](oobe-and-repeat-deployment-test-plan.md#host-win-avx2--windows-docker-desktop).

The local `windows-docker-desktop-avx2-qualification.zip` has the CPU check,
signed preparation receipt, synthetic input and per-turn results. Its SHA-256
is `8f1abbc390fc48b733072442116a84bd2ddcf4fce7d463536dac7c9f73e4fabf`.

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
