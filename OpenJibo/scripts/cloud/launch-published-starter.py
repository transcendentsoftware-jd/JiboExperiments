#!/usr/bin/env python3
"""Check, launch, inspect, stop, or resume a preview on Linux or Windows Docker Desktop."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import platform
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time
from typing import NamedTuple
import urllib.request

MANIFEST_SHA256 = "d68cf6afee940d77e59b862da3566f94fbc163c6619f4c1f62f9b4870da3a02e"
IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:08b3e27362f47373696158ec619d9ac21e44e7bcf5995bce049b6dbac70d970b"
SIGNED_MANIFEST_SHA256 = "c9ceaedd1339721a7fa1a32b64990623633a2abc2617ed6242be973079f38b86"
SIGNED_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:6bb69fd68d2c4863feaf17fd90319125ed1534f8cf728a4070ce04ee116c6010"
AUDIO_MANIFEST_SHA256 = "e0b04a517ce103ad0615b21cbcc51cc8ac4602db81fb796976ad3f0069bd2381"
AUDIO_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e1b2aa06fc1f69bd498c5394388636331ba646abf2f39ca66ddcb6c0ee2697a9"
AUDIO_AVX2_MANIFEST_SHA256 = "e6471f6b249a2f2e5a11ca249a6a6d6ed4a15cc33ee533fce5b6a33cc2104718"
AUDIO_AVX2_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:5e051559692710205532ec27866d4eb5810e9e69685bfa8c6d3676948f7afb7c"
GUARDED_MANIFEST_SHA256 = "287973b7e409ede338b0044dee79b7a3f846fea6219b6e3fd497c30e3fc4eb7b"
GUARDED_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:f8f475c3ca78fb89e2a78b18e989e39dfb4e51dbe70c323bf3a4f7895eb98468"
GUARDED_AVX2_MANIFEST_SHA256 = "25045af1b2d7342b1862eaef04470b1e2d49e81b0524a9942cf9ba6c42b39c80"
GUARDED_AVX2_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e40b84cce0428fd75d2c2c938af587286253bee56caecd098b0d3e127c578881"
DURABLE_MANIFEST_SHA256 = "3ba01263fd60b185e42451c114d642697a4311af2e44656adaa87852ea936d8d"
DURABLE_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:be8d1d08825de31f910c7dab78d2f3c779a5b2f8735f6bed83298173a8d12169"
DURABLE_AVX2_MANIFEST_SHA256 = "6886a6fc9d561ff3b11f000024ffe8f470a4a4617f402a1dc52987f6d1a3ffb5"
DURABLE_AVX2_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:964fc94249f91f9d78dbf6dba2e8bb8c7740de1019772a70e1f01acdec9cf24f"

PORTAL_MANIFEST_SHA256 = "145774383d9c56e543de4f1d1642f2d7e1bc7a62515f8c348b65e7b2d5a5c2f1"
PORTAL_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:7a6b86f60204c18e97fe870c68f26cb94c52a9c143738b840b937d0fc5956758"
PORTAL_AVX2_MANIFEST_SHA256 = "4f4983b9c840e292478ab95b895a6899b02a86e373ab51ba0e2373e3abdc95e8"
PORTAL_AVX2_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:c33cc7c29ff23366fd1cb75d34f86145783246a4911509207f143225198dfc8a"

PRIVACY_MANIFEST_SHA256 = "be0bcd741718d2b4bc7bddec64bac3ddb262bbbefc6abcac113760c7b7026ed4"
PRIVACY_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a"
PRIVACY_AVX2_MANIFEST_SHA256 = "5a2ee392d24973e238213d57ab042c86d94965892a3cbb65fc245c95137955bc"
PRIVACY_AVX2_IMAGE = "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:0751de785ba77dd15725ba76ec5cee6c83624b1946c03eab6c212f64205abe92"
AVX2_IMAGES = (AUDIO_AVX2_IMAGE, GUARDED_AVX2_IMAGE, DURABLE_AVX2_IMAGE, PORTAL_AVX2_IMAGE, PRIVACY_AVX2_IMAGE)


def manifest_identity(raw):
    approved = {
        MANIFEST_SHA256: ("runtime-preview-36863178102", IMAGE),
        SIGNED_MANIFEST_SHA256: ("runtime-preview-37540893708", SIGNED_IMAGE),
        AUDIO_MANIFEST_SHA256: ("runtime-preview-38139481435", AUDIO_IMAGE),
        AUDIO_AVX2_MANIFEST_SHA256: ("runtime-preview-38139481435", AUDIO_AVX2_IMAGE),
        GUARDED_MANIFEST_SHA256: ("runtime-preview-38165346370", GUARDED_IMAGE),
        GUARDED_AVX2_MANIFEST_SHA256: ("runtime-preview-38165346370", GUARDED_AVX2_IMAGE),
        PRIVACY_MANIFEST_SHA256: ("runtime-preview-41768412801", PRIVACY_IMAGE),
        PRIVACY_AVX2_MANIFEST_SHA256: ("runtime-preview-41768412801", PRIVACY_AVX2_IMAGE),
        PORTAL_MANIFEST_SHA256: ("runtime-preview-41757874916", PORTAL_IMAGE),
        PORTAL_AVX2_MANIFEST_SHA256: ("runtime-preview-41757874916", PORTAL_AVX2_IMAGE),
        DURABLE_MANIFEST_SHA256: ("runtime-preview-41729015780", DURABLE_IMAGE),
        DURABLE_AVX2_MANIFEST_SHA256: ("runtime-preview-41729015780", DURABLE_AVX2_IMAGE),
    }
    identity = approved.get(hashlib.sha256(raw).hexdigest())
    if identity is None:
        raise ValueError("Manifest does not match a reviewed published preview")
    return identity


class LaunchCheckError(ValueError):
    """A curated prerequisite message that contains no caller secrets."""


def clean_environment():
    # Do not let caller variables select a different daemon, Compose file,
    # image, project, password, profile or secret value.
    return {key: value for key, value in os.environ.items()
            if not key.startswith(("COMPOSE_", "OPENJIBO_", "OpenJibo__", "DOCKER_"))}


def run(command, env, timeout=15):
    result = subprocess.run(command, env=env, capture_output=True, text=True,
                            timeout=timeout, check=False)
    if result.returncode:
        raise ValueError("Command failed; inspect Docker access or startup separately")
    return result.stdout.strip()


def checked_files(directory, launched=False, additional_files=()):
    directory = Path(directory).absolute()
    if not directory.is_dir() or any(p.is_symlink() for p in (directory, *directory.parents)):
        raise ValueError("Prepared directory must not contain symlink ancestors")
    manifest = directory / "MANIFEST.json"
    if manifest.is_symlink() or not manifest.is_file() or manifest.stat().st_size > 512 * 1024:
        raise ValueError("Invalid manifest file")
    raw = manifest.read_bytes()
    _, image = manifest_identity(raw)
    record = json.loads(raw)
    if record["runtime_image"] != image:
        raise ValueError("Unexpected image identity")
    expected = set(record["sha256"]) | {"MANIFEST.json"} | set(additional_files)
    found = set()
    for entry in directory.rglob("*"):
        if entry.is_symlink():
            raise ValueError("Symlink in prepared directory")
        if not entry.is_dir():
            if not entry.is_file():
                raise ValueError("Non-regular prepared file")
            found.add(entry.relative_to(directory).as_posix())
    if launched:
        expected.update((".env", ".preview-launch.lock", "preview-launch.compose.yaml"))
    if found != expected and launched:
        raise LaunchCheckError("Use the original preview directory with its generated launch files")
    if found != expected:
        raise LaunchCheckError("Fresh prepared directory required; existing environment or extra files refused")
    for name, digest in record["sha256"].items():
        path = directory / name
        if path.stat().st_size > 512 * 1024 or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise ValueError("Prepared file no longer matches the verified bundle")
    return directory


def parameters(project, port):
    if not re.fullmatch(r"openjibo-[a-z0-9][a-z0-9-]{0,47}", project):
        raise ValueError("Project must be a bounded lowercase openjibo-* name")
    if not 1024 <= port <= 65535:
        raise ValueError("Choose an unprivileged TCP port")


def windows_memory_available():
    import ctypes
    class MemoryStatus(ctypes.Structure):
        _fields_ = [("length", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [
            (name, ctypes.c_uint64) for name in ("total_phys", "avail_phys", "total_page", "avail_page",
                                               "total_virtual", "avail_virtual", "avail_extended")]
    status = MemoryStatus()
    status.length = ctypes.sizeof(status)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
        raise ValueError("Windows available memory could not be inspected")
    return status.avail_phys


def local_docker_endpoint(docker, env, system):
    endpoint = run(docker + ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], env)
    prefix = "npipe:////./pipe/" if system == "Windows" else "unix:///"
    if (not endpoint.lower().startswith(prefix) or len(endpoint) <= len(prefix)
            or any(ord(char) < 32 for char in endpoint)):
        raise LaunchCheckError("Select a local Docker context for this preview")
    return endpoint


def windows_preflight(docker, env):
    info = json.loads(run(docker + ["info", "--format", "{{json .}}"], env))
    if not isinstance(info, dict):
        raise ValueError("Invalid Docker Desktop server response")
    issues = []
    if info.get("OSType") != "linux":
        issues.append("docker_server_not_linux")
    if "docker desktop" not in str(info.get("OperatingSystem", "")).lower():
        issues.append("windows_docker_desktop_required")
    return {"preflight_passed": not issues, "issues": issues,
            "compose_version": run(docker + ["compose", "version", "--short"], env),
            "docker_server": {"architecture": info.get("Architecture", ""),
                              "memory_total_bytes": info.get("MemTotal", 0)},
            "host": {"memory_available_bytes": windows_memory_available()}}


def collect_preflight(docker, env, endpoint):
    if platform.system() == "Windows":
        return windows_preflight(docker, env)
    spec = importlib.util.spec_from_file_location("launcher_preflight", Path(__file__).with_name("preflight-native-linux-starter.py"))
    preflight = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(preflight)

    def preflight_command(args):
        try:
            return run(docker + args[1:], env, timeout=8), None
        except (OSError, ValueError, subprocess.TimeoutExpired):
            return None, "command_failed"

    preflight._command = preflight_command
    return preflight.collect_report(pinned_endpoint=endpoint)


def load_avx2_preflight():
    spec = importlib.util.spec_from_file_location("launcher_cpu", Path(__file__).with_name("preflight-whisper-avx2.py"))
    cpu = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(cpu)
    return cpu


def check_avx2_daemon(endpoint, confirmed_local):
    if not confirmed_local:
        raise ValueError("AVX2 needs explicit confirmation that Docker runs on this native Linux host")
    if endpoint != "unix:///var/run/docker.sock":
        raise ValueError("AVX2 launcher only supports the confirmed local system Docker socket")
    cpu = load_avx2_preflight()
    report = cpu.assess(platform.system(), platform.machine(), Path("/proc/cpuinfo").read_text())
    if not report["avx2_cpu_prerequisites_passed"]:
        raise ValueError("Local processors do not all support the AVX2 image prerequisites")


def check_desktop_avx2_selection(image, endpoint):
    if image != PRIVACY_AVX2_IMAGE:
        raise LaunchCheckError("Windows AVX2 opt-in requires runtime-preview-41768412801")
    if endpoint.lower() != load_avx2_preflight().DESKTOP_ENDPOINT.lower():
        raise LaunchCheckError("Windows AVX2 requires the local Docker Desktop Linux engine pipe")


def probe_desktop_avx2(docker, env):
    cpu = load_avx2_preflight()

    def command(*args):
        return run(docker + list(args), env, timeout=30)

    try:
        result = cpu.assess_desktop(platform.system(), platform.machine(), command)
    except (OSError, ValueError, subprocess.TimeoutExpired):
        raise LaunchCheckError("Windows AVX2 CPU probe failed. Check Docker Desktop and the cached portable preview") from None
    if not result["avx2_cpu_prerequisites_passed"]:
        raise LaunchCheckError("Docker Desktop does not expose every instruction required by the AVX2 preview")


def check(directory, project, port, docker, env, avx2_local_daemon=False, avx2_docker_desktop=False):
    parameters(project, port)
    directory = checked_files(directory)
    version, image = manifest_identity((directory / "MANIFEST.json").read_bytes())
    system = platform.system()
    if system not in ("Linux", "Windows") or platform.machine().lower() not in ("x86_64", "amd64"):
        raise LaunchCheckError("Launcher requires native x86_64 Linux or Windows with Linux Docker Desktop")
    avx2_image = image in AVX2_IMAGES
    desktop_avx2 = system == "Windows" and avx2_image
    if desktop_avx2 and not avx2_docker_desktop:
        raise LaunchCheckError("AVX2 requires a confirmed native Linux daemon or explicit --avx2-docker-desktop on Windows")
    if avx2_docker_desktop and not desktop_avx2:
        raise LaunchCheckError("--avx2-docker-desktop requires a Windows host and an AVX2 preview")
    binaries = ("docker", "powershell.exe") if system == "Windows" else ("docker", "bash", "openssl")
    for binary in binaries:
        if not shutil.which(binary):
            raise LaunchCheckError("Required executable missing")
    endpoint = local_docker_endpoint(docker, env, system)
    if desktop_avx2:
        check_desktop_avx2_selection(image, endpoint)
    pinned_docker = docker + ["--host", endpoint]
    report = collect_preflight(pinned_docker, env, endpoint)
    if not report["preflight_passed"]:
        raise ValueError("Host preflight failed: " + ",".join(report["issues"]))
    if avx2_image and not desktop_avx2:
        check_avx2_daemon(endpoint, avx2_local_daemon)
    server = report["docker_server"]
    if server["architecture"].lower() not in ("x86_64", "amd64"):
        raise ValueError("Docker daemon architecture is not x86_64")
    compose_version = re.fullmatch(r"v?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?", report["compose_version"])
    if not compose_version or tuple(map(int, compose_version.groups())) < (2, 24, 4):
        raise ValueError("Docker Compose 2.24.4 or newer is required")
    if server["memory_total_bytes"] < 4 * 1024**3 or report["host"]["memory_available_bytes"] < 1024**3:
        raise LaunchCheckError("Need at least 4 GiB daemon RAM and 1 GiB available host RAM")
    if shutil.disk_usage(directory).free < 3 * 1024**3:
        raise LaunchCheckError("Need at least 3 GiB free in the prepared directory filesystem")
    for resource, args in (("containers", ["ps", "-aq"]), ("volumes", ["volume", "ls", "-q"]), ("networks", ["network", "ls", "-q"])):
        if run(pinned_docker + args + ["--filter", f"label=com.docker.compose.project={project}"], env):
            raise ValueError("Project already has " + resource)
    volumes = run(pinned_docker + ["volume", "ls", "--format", "{{.Name}}"], env).splitlines()
    networks = run(pinned_docker + ["network", "ls", "--format", "{{.Name}}"], env).splitlines()
    if any(name in volumes for name in (project + "_api-data", project + "_postgres-data")) or project + "_default" in networks:
        raise ValueError("Project resource names already exist, even without labels")
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", port))
    result = {"checked": True, "project": project, "port": port,
              "version": version, "runtime_image": image, "docker_started": False,
              "scope": "Prerequisites and current conflicts only; no capacity or physical-robot certification."}
    if desktop_avx2:
        result["avx2_cpu_probe"] = "required-before-start"
    return directory, result, pinned_docker


class NoHealthRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("Local health redirects are not permitted")


def wait_health(port):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoHealthRedirect())
    for _ in range(30):
        try:
            with opener.open(f"http://127.0.0.1:{port}/health", timeout=2) as response:
                health = json.loads(response.read(4096))
            if isinstance(health, dict) and health.get("ok") is True:
                return
        except (OSError, ValueError):
            pass
        time.sleep(2)
    raise ValueError("Health deadline exceeded; retain files and volumes")


def preview_override(port):
    return (f'services:\n  api:\n    ports: !override\n      - "127.0.0.1:{port}:8080"\n'
            '    environment:\n      OpenJibo__Stt__EnableAzureSpeech: "false"\n'
            '      OpenJibo__Stt__WhisperThreads: "4"\n')


def start(directory, project, port, docker, env, avx2_local_daemon=False, avx2_docker_desktop=False):
    # Recheck immediately before any mutation. Failed attempts are retained and
    # cannot be silently reinitialized or upgraded by this fresh-only launcher.
    directory, report, pinned_docker = check(directory, project, port, docker, env,
                                             avx2_local_daemon, avx2_docker_desktop)
    if avx2_docker_desktop:
        probe_desktop_avx2(pinned_docker, env)
        report["avx2_cpu_probe"] = "passed"
    lock = directory / ".preview-launch.lock"
    with lock.open("x") as stream:
        stream.write("Fresh launch attempted; preserve environment and volumes.\n")
    init_env = dict(env, OPENJIBO_POSTGRES_PASSWORD=secrets.token_hex(32))
    if platform.system() == "Windows":
        run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
             str(directory / "scripts/cloud/Initialize-OpenJiboComposeEnv.ps1"), "-RepoRoot", str(directory)], init_env)
    else:
        run(["bash", str(directory / "scripts/cloud/initialize-openjibo-compose-env.sh")], init_env)
    (directory / ".env").chmod(0o600)
    override = directory / "preview-launch.compose.yaml"
    with override.open("x") as stream:
        stream.write(preview_override(port))
    compose = pinned_docker + ["compose", "--project-directory", str(directory),
                        "--env-file", str(directory / ".env"), "-p", project,
                        "-f", str(directory / "docker-compose.yml"), "-f", str(override)]
    run(compose + ["--profile", "self-hosted", "config", "--quiet"], env)
    run(compose + ["up", "-d", "--no-build", "postgres", "migrate", "api"], env, timeout=900)
    wait_health(port)
    return dict(report, docker_started=True, health_passed=True,
                scope="Health passed; socket/audio acceptance still required. Preserve the private .env and all volumes.")


class PreviewContainer(NamedTuple):
    id: str
    running: bool
    status: str
    exit_code: int
    health: object
    api_bindings: object


def preview_containers(docker, env, directory, project, image):
    ids = run(docker + ["ps", "--all", "--quiet", "--no-trunc", "--filter",
                        f"label=com.docker.compose.project={project}"], env).splitlines()
    if not ids:
        return {}
    if len(ids) > 3 or len(set(ids)) != len(ids) or any(not re.fullmatch(r"[0-9a-f]{64}", value) for value in ids):
        raise LaunchCheckError("Unexpected containers share the requested Compose project")
    # Select non-secret fields. Inspect by full ID so a replaced container cannot become a stop target.
    template = ('[{{json .Id}},{{json .State.Running}},{{json .Config.Image}},'
                '{{json (index .Config.Labels "com.docker.compose.project")}},'
                '{{json (index .Config.Labels "com.docker.compose.service")}},'
                '{{json (index .Config.Labels "com.docker.compose.oneoff")}},'
                '{{json (index .Config.Labels "com.docker.compose.project.working_dir")}},'
                '{{json (index .Config.Labels "com.docker.compose.project.config_files")}},'
                '{{json .State.Status}},{{json .State.ExitCode}},'
                '{{with index .State "Health"}}{{json .Status}}{{else}}null{{end}},'
                '{{with index .HostConfig "PortBindings"}}{{json (index . "8080/tcp")}}{{else}}null{{end}}]')
    rows = run(docker + ["inspect", "--type", "container", "--format", template, *ids], env).splitlines()

    def normalize(path):
        return os.path.normcase(os.path.normpath(path)) if isinstance(path, str) else None

    expected_config = normalize(",".join(str(directory / name) for name in
                                         ("docker-compose.yml", "preview-launch.compose.yaml")))
    result = {}
    seen = set()
    for row in rows:
        (container_id, running, container_image, label, service, oneoff, working_dir, config,
         status, exit_code, health, api_bindings) = json.loads(row)
        if (container_id not in ids or container_id in seen or type(running) is not bool
                or not isinstance(status, str) or type(exit_code) is not int
                or label != project or service not in ("api", "migrate", "postgres") or service in result
                or oneoff != "False"
                or normalize(working_dir) != normalize(str(directory)) or normalize(config) != expected_config
                or (service in ("api", "migrate") and container_image != image)):
            raise LaunchCheckError("Compose container identity differs from the requested preview installation")
        seen.add(container_id)
        result[service] = PreviewContainer(container_id, running, status, exit_code, health, api_bindings)
    if seen != set(ids):
        raise LaunchCheckError("Compose container membership changed during inspection")
    return result


def resume_preview(docker, env, port, containers, readback):
    if set(containers) != {"api", "migrate", "postgres"}:
        raise LaunchCheckError("Resume requires all three containers from an existing preview")
    migrate = containers["migrate"]
    if migrate.running or migrate.status != "exited" or migrate.exit_code != 0:
        raise LaunchCheckError("Resume requires a completed successful preview migration")
    api = containers["api"]
    if api.api_bindings != [{"HostIp": "127.0.0.1", "HostPort": str(port)}]:
        raise LaunchCheckError("The existing API port binding differs from the original loopback port")
    database = containers["postgres"]
    if not database.running:
        run(docker + ["start", database.id], env, timeout=60)
    deadline = time.monotonic() + 60
    while True:
        state = readback()
        if state["migrate"] != migrate:
            raise LaunchCheckError("The existing migration state changed while resuming the preview")
        database = state["postgres"]
        if database.running and database.health == "healthy":
            break
        if not database.running or time.monotonic() >= deadline:
            raise LaunchCheckError("Database readiness could not be verified; inspect the existing preview")
        time.sleep(1)
    if not state["api"].running:
        run(docker + ["start", api.id], env, timeout=60)
    wait_health(port)
    state = readback()
    if (state["migrate"] != migrate or not state["api"].running or
            not state["postgres"].running or state["postgres"].health != "healthy"):
        raise LaunchCheckError("Preview services changed while verifying the resumed installation")
    return state


def preview_lifecycle(directory, project, port, docker, env, stop=False, resume=False,
                      avx2_local_daemon=False, avx2_docker_desktop=False):
    parameters(project, port)
    directory = checked_files(directory, launched=True)
    version, image = manifest_identity((directory / "MANIFEST.json").read_bytes())
    override = directory / "preview-launch.compose.yaml"
    if override.stat().st_size > 4096 or override.read_text(encoding="utf-8") != preview_override(port):
        raise LaunchCheckError("Use the original preview port and launch override")
    system = platform.system()
    if system not in ("Linux", "Windows"):
        raise LaunchCheckError("Preview lifecycle commands require Linux or Windows Docker Desktop")
    endpoint = local_docker_endpoint(docker, env, system)
    pinned_docker = docker + ["--host", endpoint]
    server = run(pinned_docker + ["info", "--format", "{{.OSType}}/{{.OperatingSystem}}"], env)
    if not server.startswith("linux/") or (system == "Windows" and "docker desktop" not in server.lower()):
        raise LaunchCheckError("Preview lifecycle commands require the local Linux Docker engine")
    containers = preview_containers(pinned_docker, env, directory, project, image)
    if not containers:
        raise LaunchCheckError("No containers match this preview project; check the original project name")
    original_ids = {name: entry.id for name, entry in containers.items()}

    def readback():
        state = preview_containers(pinned_docker, env, directory, project, image)
        if {name: entry.id for name, entry in state.items()} != original_ids:
            raise LaunchCheckError("Compose container membership changed during the preview command")
        return state

    if stop:
        for service in ("api", "migrate", "postgres"):
            if service in containers and containers[service].running:
                run(pinned_docker + ["stop", "--time", "45", containers[service].id], env, timeout=60)
        containers = readback()
        if any(entry.running for entry in containers.values()):
            raise LaunchCheckError("A preview container is still running")
    elif resume:
        if (platform.machine().lower() not in ("x86_64", "amd64") or
                run(pinned_docker + ["info", "--format", "{{.Architecture}}"], env).lower() not in ("x86_64", "amd64")):
            raise LaunchCheckError("Preview resume requires an x86_64 host and Linux Docker engine")
        if avx2_docker_desktop and (system != "Windows" or image not in AVX2_IMAGES):
            raise LaunchCheckError("--avx2-docker-desktop requires a Windows host and an AVX2 preview")
        if image in AVX2_IMAGES:
            if system == "Windows":
                if not avx2_docker_desktop:
                    raise LaunchCheckError("Windows AVX2 resume requires --avx2-docker-desktop")
                check_desktop_avx2_selection(image, endpoint)
                probe_desktop_avx2(pinned_docker, env)
            else:
                if endpoint != "unix:///var/run/docker.sock":
                    raise LaunchCheckError("AVX2 resume requires the confirmed native Linux daemon")
                check_avx2_daemon(endpoint, avx2_local_daemon)
        containers = resume_preview(pinned_docker, env, port, containers, readback)
    result = {"project": project, "port": port, "version": version,
              "stopped": not any(entry.running for entry in containers.values()),
              "services": {name: {"running": entry.running} for name, entry in sorted(containers.items())}}
    if resume:
        result["health_passed"] = True
        if avx2_docker_desktop:
            result["avx2_cpu_probe"] = "passed"
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", required=True, type=Path)
    parser.add_argument("--project", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--sudo-docker", action="store_true", help="Use preauthorized sudo -n for Docker only; do not run Python as root")
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--start", action="store_true", help="Explicitly initialize secrets and launch; default is read-only check")
    action.add_argument("--status", action="store_true", help="Report services in this existing preview")
    action.add_argument("--stop", action="store_true", help="Stop services in this preview and keep the installation")
    action.add_argument("--resume", action="store_true", help="Resume the existing preview and verify health")
    avx2 = parser.add_mutually_exclusive_group()
    avx2.add_argument("--avx2-local-daemon", action="store_true",
                      help="Confirm the AVX2 preview uses this same native Linux host")
    avx2.add_argument("--avx2-docker-desktop", action="store_true",
                      help="Opt in to the Windows AVX2 preview and probe the local Linux engine before start or resume")
    args = parser.parse_args()
    docker = ["sudo", "-n", "docker"] if args.sudo_docker else ["docker"]
    try:
        if hasattr(os, "geteuid") and os.geteuid() == 0:
            raise ValueError("Run Python as your normal user; use --sudo-docker for Docker access")
        env = clean_environment()
        if args.status or args.stop or args.resume:
            result = preview_lifecycle(args.directory, args.project, args.port, docker, env,
                                       stop=args.stop, resume=args.resume, avx2_local_daemon=args.avx2_local_daemon,
                                       avx2_docker_desktop=args.avx2_docker_desktop)
        else:
            operation = start if args.start else check
            result = operation(args.directory, args.project, args.port, docker, env,
                               args.avx2_local_daemon, args.avx2_docker_desktop)
            if not args.start:
                _, result, _ = result
        print(json.dumps(result, sort_keys=True))
        return 0
    except (OSError, ValueError, subprocess.TimeoutExpired) as error:
        if isinstance(error, LaunchCheckError):
            detail = str(error)
        elif args.status or args.stop or args.resume:
            detail = "Check Docker access and the original preview directory, project and port"
        else:
            detail = "Check prerequisites, unchanged prepared files, unused project/port and Docker access"
        print(f"Preview command failed ({type(error).__name__}): {detail}. Any created files/volumes are retained; never delete keys to retry.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
