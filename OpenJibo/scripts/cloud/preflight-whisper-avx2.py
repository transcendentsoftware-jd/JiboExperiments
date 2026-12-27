#!/usr/bin/env python3
"""Check CPU prerequisites on native Linux or an explicit Docker Desktop probe."""
import argparse
import json
import platform
from pathlib import Path
import subprocess

REQUIRED = frozenset({"sse4_2", "avx", "avx2", "fma", "f16c", "bmi2"})
DESKTOP_ENDPOINT = "npipe:////./pipe/dockerDesktopLinuxEngine"
PROBE_IMAGE_ID = "sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a"
PROBE_IMAGE = f"ghcr.io/transcendent-software-llc/openjibo-runtime@{PROBE_IMAGE_ID}"


def assess(system, machine, cpuinfo):
    processors = []
    for block in cpuinfo.strip().split("\n\n"):
        fields = dict(line.split(":", 1) for line in block.splitlines() if ":" in line)
        fields = {key.strip(): value.strip() for key, value in fields.items()}
        if "processor" in fields:
            processors.append(set(fields.get("flags", "").split()))
    common = set.intersection(*processors) if processors else set()
    missing = sorted(REQUIRED - common)
    supported = system == "Linux" and machine == "x86_64" and bool(processors) and not missing
    return {
        "purpose": "read_only_local_cpu_capability_check",
        "avx2_cpu_prerequisites_passed": supported,
        "logical_processors_checked": len(processors),
        "missing_flags": missing,
        "scope": "Local CPU flags only. Not proof of remote Docker daemon capabilities, image compatibility, or speech accuracy. No image selected or modified.",
    }


def desktop_command(*args):
    return subprocess.run(["docker", "--host", DESKTOP_ENDPOINT, *args], check=True,
                          capture_output=True, text=True, encoding="utf-8", timeout=20).stdout.strip()


def assess_desktop(system, machine, command=desktop_command):
    if system != "Windows" or machine.lower() not in ("amd64", "x86_64"):
        raise ValueError("The Docker Desktop probe requires Windows x86-64")
    server = json.loads(command("info", "--format", "{{json .}}"))
    if (not isinstance(server, dict) or server.get("OperatingSystem") != "Docker Desktop"
            or server.get("OSType") != "linux" or server.get("Architecture") != "x86_64"):
        raise ValueError("Expected the local Docker Desktop Linux x86-64 engine")
    if command("image", "inspect", "--format", "{{.Id}}", "--", PROBE_IMAGE) != PROBE_IMAGE_ID:
        raise ValueError("The expected portable probe image is unavailable")
    cpuinfo = command("run", "--rm", "--pull", "never", "--network", "none", "--read-only",
                      "--entrypoint", "/bin/cat", PROBE_IMAGE_ID, "/proc/cpuinfo")
    result = assess("Linux", "x86_64", cpuinfo)
    result.update(purpose="docker_desktop_guest_cpu_capability_check", probe_image=PROBE_IMAGE,
                  scope="CPU flags from a disposable offline container. Launcher and runtime acceptance are separate checks.")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--docker-desktop", action="store_true",
                        help="On Windows, run an offline CPU probe using the cached portable preview")
    args = parser.parse_args()
    if args.docker_desktop:
        try:
            result = assess_desktop(platform.system(), platform.machine())
        except (OSError, subprocess.SubprocessError, ValueError) as error:
            detail = str(error) if type(error) is ValueError else "Docker command or response failed"
            parser.exit(1, f"Docker Desktop CPU probe stopped. {detail}\n")
        print(json.dumps(result))
        return 0 if result["avx2_cpu_prerequisites_passed"] else 1
    try:
        cpuinfo = Path("/proc/cpuinfo").read_text(encoding="utf-8")
    except OSError:
        cpuinfo = ""
    result = assess(platform.system(), platform.machine(), cpuinfo)
    print(json.dumps(result))
    return 0 if result["avx2_cpu_prerequisites_passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
