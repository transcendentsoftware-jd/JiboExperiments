# Try the offline conversion review

Use the [published Jibo Revival offline-review prerelease](https://github.com/Jibo-Revival-Group/JiboAutoMod/releases/tag/offline-review-2026.11.05-preview.2)
to try the guided review on Windows, Linux or macOS. This is a separate download
from the self-hosted server. The bundled demo needs Python 3.9 or newer and a
writable folder; it needs no robot, Docker, USB driver, Python packages or network
connection after download. Python must already be installed.

## Download and check

Download the [review ZIP](https://github.com/Jibo-Revival-Group/JiboAutoMod/releases/download/offline-review-2026.11.05-preview.2/JiboRevival-Offline-Review.zip).
The same release provides the [checksum](https://github.com/Jibo-Revival-Group/JiboAutoMod/releases/download/offline-review-2026.11.05-preview.2/JiboRevival-Offline-Review.zip.sha256)
and [release manifest](https://github.com/Jibo-Revival-Group/JiboAutoMod/releases/download/offline-review-2026.11.05-preview.2/release-manifest.json)
for a separate integrity check. The ZIP is 4,646,449 bytes. Its SHA-256 is

```text
7bde6ff97c13d24abd9d4ef62c590c8aca28aa8053ad53aac528816faffa8ed3
```

From the folder containing the downloaded ZIP, run the block for your OS.
It checks the archive before extracting, creates a fresh output directory,
and generates a local review without starting a server.

```powershell
# Windows PowerShell
& {
    $ErrorActionPreference = 'Stop'
    $zip = 'JiboRevival-Offline-Review.zip'
    $expected = '7bde6ff97c13d24abd9d4ef62c590c8aca28aa8053ad53aac528816faffa8ed3'
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ine $expected) {
        throw 'Archive checksum mismatch. Download the ZIP again from the release.'
    }
    $output = New-Item -ItemType Directory -Path ('openjibo-conversion-demo-' + [guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $zip -DestinationPath $output.FullName
    Push-Location -LiteralPath $output.FullName
    try {
        if (Get-Command py -ErrorAction SilentlyContinue) {
            py -3 -I -B demo_review.py
        } else {
            python -I -B demo_review.py
        }
        if ($LASTEXITCODE -ne 0) { throw 'The offline demo failed.' }
    } finally {
        Pop-Location
    }
}
```

```bash
# Linux or macOS
(
  set -eu
  zip=JiboRevival-Offline-Review.zip
  expected=7bde6ff97c13d24abd9d4ef62c590c8aca28aa8053ad53aac528816faffa8ed3
  actual=$(python3 -I -B -c 'import hashlib, pathlib, sys; print(hashlib.sha256(pathlib.Path(sys.argv[1]).read_bytes()).hexdigest())' "$zip")
  if [ "$actual" != "$expected" ]; then
    printf '%s\n' 'Archive checksum mismatch. Download the ZIP again from the release.' >&2
    exit 1
  fi
  output=$(mktemp -d ./openjibo-conversion-demo.XXXXXX)
  python3 -I -B -m zipfile -e "$zip" "$output"
  cd "$output"
  python3 -I -B demo_review.py
)
```

Open the `reviewFile` path printed by the command in your browser. The SHA-256
check verifies archive integrity. The release manifest records the 53 payload
hashes for source `e148736e75a1a22da22bbeea063042acbecf93e8`.

## macOS rehearsal

The published ZIP passed the commands above on native macOS 15 runners using
Python 3.9.25 on Intel and Python 3.12.10 on Apple Silicon. Both generated a
local synthetic review with Apply unavailable and refused a corrupted ZIP
before extraction. Self-hosted server and physical robot tests remain separate.
[Mac rehearsal and receipts](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/52157985044)

## Open the demo

To generate a fresh report after extraction and open it automatically, run the
command from the extracted folder. On Windows, you can also double-click
`Run-Demo.cmd`. If Windows has `python` and no `py` launcher, use `python`
in place of `py -3` in the PowerShell examples below.

```powershell
py -3 -I -B demo_review.py --open
```

On Linux or macOS:

```bash
python3 -I -B demo_review.py --open
```

The extracted `run-demo.sh` is another entry point (`sh run-demo.sh`). Each run
preserves earlier results and creates a new `demo-review-*` folder. If the
browser does not open, open the local `reviewFile` path printed by the command.
Omit `--open` to generate the review without opening a browser.

This release's synthetic v3 review includes matching primary/backup GPT tables
and a protective MBR, recovery-byte comparisons, firewall sector and endpoint
previews, configuration/region checks and component records. Everything is
generated fake data. A matching result says nothing about a physical robot.

## Why Apply is unavailable

The page assembles evidence and exact proposed changes; it cannot execute them.
No device writer or native payload is included in this package. The selected
target in the demo is an example, not a provider enrollment or a recommended
server address. An assembled review does not establish physical identity,
installed release/mount mapping, filesystem integrity, actual restoration,
effective network/TLS behavior, ownership, bounded apply/readback or rollback.

The [easy-button delivery stages](platform-setup-guide.md#conversion-and-device-preparation)
keep those remaining checks explicit. Starting the
[self-hosted runtime](integration-transfer-runtime-preview-20261103.md) is a
separate server installation and does not convert or enroll a robot.

## Try the separate pre-provisioning intake

From the same folder, use the OS-specific Python command above with
`--oobe-intake --open`:

```powershell
py -3 -I -B demo_review.py --oobe-intake --open
```

```bash
python3 -I -B demo_review.py --oobe-intake --open
```

This separate synthetic demo observes blank credential fields without inventing
a region. It does not prove factory/OOBE state or prepare a robot for apply.
The credentialed combined review still requires its original region evidence.

For your own retained inputs, follow the release's pinned
[one-command review instructions](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/e148736e75a1a22da22bbeea063042acbecf93e8/Docs/conversion-review-bundle.md#one-command-request-and-review),
[recovery-table audit](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/e148736e75a1a22da22bbeea063042acbecf93e8/Docs/gpt-recovery-audit.md)
and [pre-provisioning intake contract](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/e148736e75a1a22da22bbeea063042acbecf93e8/Docs/oobe-storage-intake.md).
Keep real backups/reviews private. Do not copy synthetic partition names,
geometry or example targets as a real robot profile.

## Evidence and limits

The published ZIP, checksum and release manifest were checked against GitHub's
asset digests. All 53 payload hashes matched the manifest. Check the
offline review and pre-provisioning intake by opening the generated
`review.html` and `intake.html` respectively. Both demos generated their
expected reports with networking disabled on Linux. Use the
[community host support matrix](https://github.com/Jibo-Revival-Group/JiboAutoMod/blob/Dev/Docs/host-support.md)
before choosing a tool computer for an attended robot conversion.

Physical OOBE and repeat deployment remain separate items in the
[device laboratory plan](oobe-and-repeat-deployment-test-plan.md).
