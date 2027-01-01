#!/usr/bin/env python3
"""Build a checkout-free, preview self-hosted starter archive (stdlib only)."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
from typing import Optional
import zipfile


IMAGE_PATTERN = re.compile(
    r"(?:localhost(?::[0-9]+)?|[a-z0-9]+(?:[.-][a-z0-9]+)*(?::[0-9]+)?)"
    r"(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)+@sha256:[0-9a-f]{64}\Z"
)
SOURCES = (
    ("OpenJibo/scripts/cloud/backup-self-hosted.py", "scripts/cloud/backup-self-hosted.py"),
    ("OpenJibo/docs/self-hosted-recovery.md", "docs/self-hosted-recovery.md"),
    ("OpenJibo/docker-compose.yml", "docker-compose.yml"),
    ("OpenJibo/.env.example", ".env.example"),
    ("OpenJibo/scripts/cloud/Initialize-OpenJiboComposeEnv.ps1", "scripts/cloud/Initialize-OpenJiboComposeEnv.ps1"),
    ("OpenJibo/scripts/cloud/initialize-openjibo-compose-env.sh", "scripts/cloud/initialize-openjibo-compose-env.sh"),
    ("OpenJibo/scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1", "scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1"),
    ("OpenJibo/scripts/cloud/invoke-openjibo-self-hosted-stack.sh", "scripts/cloud/invoke-openjibo-self-hosted-stack.sh"),
    ("OpenJibo/scripts/cloud/postgres-init/01-create-databases.sh", "scripts/cloud/postgres-init/01-create-databases.sh"),
    ("LICENSE", "LICENSE"),
)
BUILD_BLOCK = (
    "    build:\n"
    "      context: .\n"
    "      dockerfile: Dockerfile\n"
    "      args:\n"
    "        ENABLE_LOCAL_WHISPER: ${OPENJIBO_ENABLE_LOCAL_WHISPER:-true}\n"
    "        WHISPER_MODEL: ${OPENJIBO_WHISPER_MODEL:-base.en}\n"
    "        # portable = any x86 CPU (slowest); avx = SSE4.2+AVX (e.g. Xeon E5-2600 v1/v2);\n"
    "        # avx2 = fastest, needs AVX2/FMA. In Proxmox set the VM CPU type to \"host\".\n"
    "        WHISPER_CPU_PROFILE: ${OPENJIBO_WHISPER_CPU_PROFILE:-portable}\n"
    "        WHISPER_BUILD_JOBS: ${OPENJIBO_WHISPER_BUILD_JOBS:-2}\n"
)
IMAGE_LINE = "    image: ${OPENJIBO_RUNTIME_IMAGE:-openjibo-cloud:self-hosted}\n"
API_PORTS = '    ports:\n      - "8080:8080"\n'
# Retain the reviewed legacy input so its starter can still be reproduced.
POSTGRES_PORTS_BY_COMPOSE_SHA256 = {
    "cbadc3c1b6aabb0f49d4a49551512cea0e85ad2f9a9b16a04e705e4e4818a212": '    ports:\n      - "5432:5432"\n',
    "33cb4d3f6737d2b01f6968b8ccf40d13cb1ca931107fd4e41720f93f56818cf5": '    ports:\n      - "127.0.0.1:5432:5432"\n',
    "b6a0039a503f7f873c0ce7a87e33570d36ad385ad8689404366170e9276a382d": '    ports:\n      - "127.0.0.1:5432:5432"\n',
}


def _source_bytes(root: Path, relative: str) -> bytes:
    """Read only an explicitly listed regular file, rejecting symlink components."""
    current = root
    for component in Path(relative).parts:
        current = current / component
        mode = current.lstat().st_mode
        if stat.S_ISLNK(mode):
            raise ValueError(f"Symlink source is not permitted: {relative}")
    if not stat.S_ISREG(current.stat().st_mode):
        raise ValueError(f"Source is not a regular file: {relative}")
    return current.read_bytes()


def _text(data: bytes) -> str:
    return data.decode("utf-8").replace("\r\n", "\n").replace("\r", "\n")


def transform_compose(compose: str, image: str, runtime_platform: Optional[str] = None) -> str:
    if not IMAGE_PATTERN.fullmatch(image):
        raise ValueError("--image must be a lowercase digest-pinned registry/repository reference")
    postgres_ports = POSTGRES_PORTS_BY_COMPOSE_SHA256.get(hashlib.sha256(compose.encode("utf-8")).hexdigest())
    if postgres_ports is None:
        raise ValueError("Source Compose changed; review and update starter bundle contract")
    if not compose.endswith("\n"):
        raise ValueError("Unexpected Compose structure: missing final newline")
    # The transformation is intentionally tied to the reviewed Compose contract.
    if not compose.startswith("services:\n") or compose.count("\nvolumes:\n") != 1:
        raise ValueError("Unexpected Compose top-level structure")
    headings = re.findall(r"^  ([a-z][a-z0-9-]*):$", compose, flags=re.MULTILINE)
    if headings != ["migrate", "api", "postgres", "smoke", "api-data", "postgres-data"]:
        raise ValueError("Unexpected Compose service/volume structure")
    if compose.count(BUILD_BLOCK) != 2 or compose.count(IMAGE_LINE) != 2:
        raise ValueError("Unexpected Compose build/image structure")
    if compose.count(postgres_ports) != 1 or compose.count(API_PORTS) != 1:
        raise ValueError("Unexpected Compose ports structure")
    # Confirm the blocks are in their expected services before modifying them.
    service = dict(re.findall(
        r"^  (migrate|api|postgres|smoke):\n(.*?)(?=^  [a-z][a-z0-9-]*:\n|^volumes:\n)",
        compose, flags=re.MULTILINE | re.DOTALL,
    ))
    if len(service) != 4 or any(BUILD_BLOCK[4:] not in service[name] for name in ("migrate", "api")):
        raise ValueError("Unexpected Compose service build placement")
    if postgres_ports[4:] not in service["postgres"]:
        raise ValueError("Unexpected PostgreSQL port placement")
    if API_PORTS[4:] not in service["api"]:
        raise ValueError("Unexpected API port placement")
    if compose.count("${OPENJIBO_POSTGRES_PASSWORD}") != 3:
        raise ValueError("Unexpected PostgreSQL password structure")
    image_declaration = f"    image: {image}\n"
    if runtime_platform == "linux/arm64":
        image_declaration += "    platform: linux/arm64\n"
    elif runtime_platform is not None:
        raise ValueError("Unsupported starter runtime platform")
    rendered = compose.replace(BUILD_BLOCK, "").replace(IMAGE_LINE, image_declaration)
    rendered = rendered.replace(postgres_ports, "")
    rendered = rendered.replace(API_PORTS, '    ports:\n      - "127.0.0.1:8080:8080"\n')
    rendered = rendered.replace("${OPENJIBO_POSTGRES_PASSWORD}", "${OPENJIBO_POSTGRES_PASSWORD:?Set OPENJIBO_POSTGRES_PASSWORD in .env}")
    if re.search(r"^\s+build:\s*$", rendered, flags=re.MULTILINE):
        raise ValueError("Unexpected remaining Compose build directive")
    return rendered


def _readme(image: str, runtime_platform: Optional[str]) -> str:
    platform = ""
    prerequisites = """Docker with Compose v2; Bash plus OpenSSL for the Bash path, or
PowerShell for the Windows path."""
    initialize = """`./scripts/cloud/initialize-openjibo-compose-env.sh` (Bash) or
   `.\\scripts\\cloud\\Initialize-OpenJiboComposeEnv.ps1` (PowerShell)"""
    start = """Bash: `./start.sh`

   PowerShell: `.\\Start.ps1`"""
    if runtime_platform == "linux/arm64":
        platform = """Runtime platform: `linux/arm64`. Use a Linux ARM64 host and a Linux ARM64
Docker engine. Compose pins the OpenJibo runtime services to ARM64.

"""
        prerequisites = "Bash, OpenSSL, and Docker with Compose v2 on Linux ARM64."
        initialize = "`bash scripts/cloud/initialize-openjibo-compose-env.sh`"
        start = "`bash start.sh`"
    return f"""# OpenJibo self-hosted starter preview

{platform}This is a fresh-install preview bundle. It is not an official signed release,
verified image, updater, or upgrade/restore procedure. The OpenJibo runtime
image is pinned to `{image}`. A digest identifies bytes but does not prove
provenance. Verify the image source, architecture, and included speech model
before using it. PostgreSQL (`postgres:16-alpine`) and the optional smoke image
(`curlimages/curl:8.10.1`) remain tag-based dependencies. The archive itself
contains no container images and Docker will need network access to pull them.
The included MIT license covers this project's files; third-party image and
dependency license notices and an SBOM have not been certified for this preview.

The included `scripts/cloud/backup-self-hosted.py` captures and verifies private
recovery packets with Python 3.9+. Follow `docs/self-hosted-recovery.md` before
an upgrade; rehearse restore into a separate project. It does not perform
automatic restoration or establish upgrade compatibility.

Prerequisites: {prerequisites} Extract the archive to a new directory.

1. Run {initialize} from the
   extracted directory. This creates `.env` with fresh encryption keys. Do not
   hand-copy `.env.example` to `.env`: its encryption values are samples, and
   the initializer preserves an existing `.env` rather than replacing them.
2. Edit `.env` and set `OPENJIBO_POSTGRES_PASSWORD` to a strong, unique password.
   Preserve `.env` securely: changing its encryption keys later can make stored
   data unreadable. Match the prebuilt image's Whisper/model variant to the
   runtime settings you select.
3. Start with the reviewed image explicitly using the bundled entrypoint:

   {start}

The entrypoints call the included launchers with the reviewed image digest.
The API binds only to 127.0.0.1:8080 on the host, and PostgreSQL has no host
port mapping. For a physical robot on your LAN, deliberately change the API
port binding and firewall it for trusted clients; never expose this HTTP
preview publicly. The launcher checks Compose configuration, pulls a missing
pinned image, and applies migrations before the API starts. Do not use this
preview bundle on an existing installation: existing volumes and `.env` require
a release-specific backup, migration, and restore plan. PostgreSQL initialization
only acts on a fresh database volume.
Never use `docker compose down -v` on data you wish to retain.

`MANIFEST.json` records SHA-256 values for every other archive member. It helps
check archive integrity; it is not a signature or proof of image authenticity.
"""


def build_payload(root: Path, image: str, cpu_profile: str = "portable",
                  *, runtime_platform: Optional[str] = None) -> dict[str, bytes]:
    if cpu_profile not in ("portable", "avx2"):
        raise ValueError("CPU profile must be portable or avx2")
    if runtime_platform == "linux/arm64" and cpu_profile != "portable":
        raise ValueError("Linux ARM64 requires the portable CPU profile")
    if not IMAGE_PATTERN.fullmatch(image):
        raise ValueError("--image must be a lowercase digest-pinned registry/repository reference")
    if root.is_symlink():
        raise ValueError("Source root may not be a symlink")
    entries = {target: _source_bytes(root, source) for source, target in SOURCES}
    entries = {name: _text(data).encode("utf-8") for name, data in entries.items()}
    entries["docker-compose.yml"] = transform_compose(_text(entries["docker-compose.yml"]), image, runtime_platform).encode("utf-8")
    entries["README.md"] = _readme(image, runtime_platform).encode("utf-8")
    entries["CPU-PROFILE.json"] = (json.dumps({
        "schema": 1, "profile": cpu_profile,
        "required_x86_flags": ["avx", "avx2", "bmi2", "f16c", "fma", "sse4_2"] if cpu_profile == "avx2" else [],
        "scope": "Publisher-declared CPU profile; verify against image build evidence and the actual Docker runtime host.",
    }, sort_keys=True, indent=2) + "\n").encode("utf-8")
    x86_requirements = "" if runtime_platform == "linux/arm64" else (
        "An AVX2 image requires x86_64 with AVX, AVX2, BMI2, F16C, FMA and SSE4.2\n"
        "on the Docker runtime host. Do not infer capabilities from a remote client.\n"
    )
    entries["README.md"] += (f"\nCPU profile: `{cpu_profile}`. See `CPU-PROFILE.json`.\n"
        f"{x86_requirements}"
        "Profile metadata is a publisher declaration, not image verification.\n").encode("utf-8")
    entries["start.sh"] = (
        '#!/usr/bin/env bash\nset -euo pipefail\n'
        'script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"\n'
        f'exec bash "$script_dir/scripts/cloud/invoke-openjibo-self-hosted-stack.sh" --run-migration --image \'{image}\'\n'
    ).encode("utf-8")
    entries["Start.ps1"] = (
        '$ErrorActionPreference = "Stop"\n'
        f'& (Join-Path $PSScriptRoot "scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1") -RunMigration -Image \'{image}\'\n'
        'if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\n'
    ).encode("utf-8")
    if runtime_platform == "linux/arm64":
        guard = (
            'if [[ $(uname -s) != Linux || ! $(uname -m) =~ ^(aarch64|arm64)$ ]] ||\n'
            "   [[ $(docker version --format '{{.Server.Os}}/{{.Server.Arch}}') != linux/arm64 ]]; then\n"
            '  echo "This starter requires Linux ARM64 and a Linux ARM64 Docker engine." >&2\n'
            '  exit 2\n'
            'fi\n'
        ).encode("utf-8")
        header = b'#!/usr/bin/env bash\nset -euo pipefail\n'
        entries["start.sh"] = entries["start.sh"].replace(header, header + guard, 1)
        entries["Start.ps1"] = b'throw "Use start.sh on Linux ARM64 for this starter."\n'
    checksums = {name: hashlib.sha256(data).hexdigest() for name, data in sorted(entries.items())}
    manifest = {"schema": 1, "runtime_image": image, "sha256": checksums}
    if runtime_platform == "linux/arm64":
        manifest.update(schema=2, runtime_platform=runtime_platform)
    entries["MANIFEST.json"] = (json.dumps(manifest, sort_keys=True, indent=2) + "\n").encode("utf-8")
    return entries


def write_bundle(root: Path, image: str, output: Path, cpu_profile: str = "portable",
                 *, runtime_platform: Optional[str] = None) -> None:
    if output.suffix.lower() != ".zip" or output.name.lower() in {".env", ".env.example"}:
        raise ValueError("--output must name a .zip file")
    if output.exists() or output.is_symlink():
        raise FileExistsError(f"Output already exists: {output}")
    entries = build_payload(root, image, cpu_profile, runtime_platform=runtime_platform)
    output.parent.mkdir(parents=True, exist_ok=True)
    descriptor, staged = tempfile.mkstemp(prefix=".openjibo-starter-", suffix=".zip", dir=output.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            with zipfile.ZipFile(stream, "w", compression=zipfile.ZIP_STORED) as archive:
                for name, data in sorted(entries.items()):
                    info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
                    info.compress_type = zipfile.ZIP_STORED
                    info.create_system = 3
                    permission = 0o755 if name.endswith(".sh") else 0o644
                    info.external_attr = (stat.S_IFREG | permission) << 16
                    archive.writestr(info, data)
            stream.flush()
            os.fsync(stream.fileno())
        # Hard-link installation is atomic and fails if another process created output.
        os.link(staged, output)
    finally:
        Path(staged).unlink(missing_ok=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--cpu-profile", choices=("portable", "avx2"), default="portable")
    parser.add_argument("--runtime-platform", choices=("linux/arm64",),
                        help="Build the platform-pinned ARM64 candidate format.")
    args = parser.parse_args()
    try:
        write_bundle(Path(__file__).resolve().parents[3], args.image, args.output, args.cpu_profile,
                     runtime_platform=args.runtime_platform)
    except (OSError, UnicodeError, ValueError) as error:
        print(f"starter bundle: {error}", file=sys.stderr)
        return 1
    print(args.output)
    return 0


if __name__ == "__main__":
    sys.exit(main())
