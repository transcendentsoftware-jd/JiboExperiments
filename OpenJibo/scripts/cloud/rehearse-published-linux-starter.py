#!/usr/bin/env python3
"""Exercise the exact signed Linux portable preview with synthetic data."""

import argparse
from ipaddress import IPv4Address
import json
import os
from pathlib import Path
import platform
import re
import socket
import subprocess
import sys
import time
from urllib.request import HTTPRedirectHandler, ProxyHandler, build_opener


RELEASE = "runtime-preview-41768412801"
SCRIPTS = Path(__file__).resolve().parent
DATABASES = ("openjibo_state", "openjibo_memory")
MARKER = b"openjibo-release-rehearsal"
RECOVERY_MARKER = b"openjibo-recovered-installation"
MARKER_FILE = "/data/openjibo-release-rehearsal.txt"
QUERY = "SELECT marker FROM public.openjibo_release_rehearsal WHERE id = 1"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("A local preview health check cannot redirect")


def run(args, operation, *, stdin=None, timeout=120, backup_diagnostic=False):
    result = subprocess.run(args, stdin=stdin, capture_output=True, timeout=timeout, check=False)
    if result.returncode:
        message = f"{operation} failed (exit {result.returncode})"
        if backup_diagnostic and len(result.stdout) <= 1024:
            try:
                receipt = json.loads(result.stdout)
            except ValueError:
                receipt = {}
            # The attested backup tool emits fixed, redacted error receipts.
            if isinstance(receipt, dict) and receipt.get("ok") is False and isinstance(receipt.get("error"), str):
                message += f": {receipt['error']}"
        raise ValueError(message)
    return result.stdout.strip()


def python(script, operation, *args, timeout=120, backup_diagnostic=False):
    return run([sys.executable, "-I", "-B", str(script), *map(str, args)], operation,
               timeout=timeout, backup_diagnostic=backup_diagnostic)


def compose(directory, name):
    return ["docker", "compose", "--project-directory", str(directory), "--env-file", str(directory / ".env"),
            "-p", name, "-f", str(directory / "docker-compose.yml"),
            "-f", str(directory / "preview-launch.compose.yaml")]


def resources(project, resource):
    args = {"containers": ["ps", "-aq"], "volumes": ["volume", "ls", "-q"], "networks": ["network", "ls", "-q"]}
    return set(run(["docker", *args[resource], "--filter", f"label=com.docker.compose.project={project}"],
                   f"List test {resource}").splitlines())


def health(stack, port):
    if run(stack + ["port", "api", "8080"], "Read fixture port") != f"127.0.0.1:{port}".encode():
        raise ValueError("The preview API must use its assigned loopback port")
    opener = build_opener(ProxyHandler({}), NoRedirect())
    origin = f"http://127.0.0.1:{port}/health"
    for _ in range(30):
        try:
            with opener.open(origin, timeout=2) as response:
                if response.geturl() == origin and json.loads(response.read(4096)).get("ok") is True:
                    return
        except (ValueError, OSError):
            pass
        time.sleep(2)
    raise ValueError("The fixture API did not pass health")


def query(stack, database, sql):
    return run(stack + ["exec", "-T", "postgres", "psql", "-X", "-A", "-t", "-v", "ON_ERROR_STOP=1",
                        "-U", "openjibo", "-d", database, "-c", sql], "Query synthetic fixture")


def write_markers(stack):
    for database in DATABASES:
        query(stack, database, "CREATE TABLE public.openjibo_release_rehearsal(id int PRIMARY KEY, marker text NOT NULL); "
              "INSERT INTO public.openjibo_release_rehearsal VALUES (1, 'openjibo-release-rehearsal')")
    run(stack + ["exec", "-T", "api", "sh", "-ec",
                 "umask 077; printf %s openjibo-release-rehearsal > /data/openjibo-release-rehearsal.txt"],
        "Write the synthetic volume marker")


def verify_markers(stack, expected=MARKER):
    if (any(query(stack, database, QUERY) != expected for database in DATABASES) or
        run(stack + ["exec", "-T", "api", "cat", MARKER_FILE], "Read the synthetic volume marker") != expected):
        raise ValueError("Synthetic database or volume marker differs")


def write_recovery_markers(stack):
    for database in DATABASES:
        query(stack, database, "UPDATE public.openjibo_release_rehearsal "
              f"SET marker = '{RECOVERY_MARKER.decode()}' WHERE id = 1")
    run(stack + ["exec", "-T", "api", "sh", "-ec", 'umask 077; printf %s "$1" > "$2"',
                 "write-recovery-marker", RECOVERY_MARKER.decode(), MARKER_FILE],
        "Write a distinct recovery volume marker")


def attached_data_volumes(stack):
    volumes = set()
    for service, destination in (("postgres", "/var/lib/postgresql/data"), ("api", "/data")):
        container = run(stack + ["ps", "--all", "--quiet", service], "Read fixture container")
        if not re.fullmatch(rb"[0-9a-f]{12,64}", container):
            raise ValueError("Expected a single dedicated fixture container")
        mounts = json.loads(run(["docker", "inspect", "--format", "{{json .Mounts}}", container.decode()],
                                "Inspect fixture volumes"))
        entries = [entry for entry in mounts if entry.get("Destination") == destination]
        if len(entries) != 1 or entries[0].get("Type") != "volume" or not entries[0].get("Name"):
            raise ValueError("Expected exactly one named data volume per fixture service")
        volumes.add(entries[0]["Name"])
    if len(volumes) != 2:
        raise ValueError("Fixture database and API volumes must be distinct")
    return volumes


def verify_separate_volumes(source_stack, target_stack):
    if attached_data_volumes(source_stack) & attached_data_volumes(target_stack):
        raise ValueError("Recovery would reuse a source data volume")


def verify_conversion_target(stack, work, planner, revision):
    container = run(stack + ["ps", "-q", "api"], "Read the fixture API identity").decode()
    if not container:
        raise ValueError("No dedicated fixture API container")
    bridge = run(["docker", "inspect", "--format",
                  "{{range .NetworkSettings.Networks}}{{println .IPAddress}}{{end}}", container],
                 "Read the fixture bridge address").decode()
    origin = f"http://{IPv4Address(bridge)}:8080"
    evidence = work / "conversion-target"
    checker = SCRIPTS.parents[1] / "tests/check_self_hosted_readiness.py"
    python(checker, "Verify the published runtime target with AutoMod", "--live-origin", origin,
           "--target-origin", origin, "--automod-planner", planner, "--output", evidence,
           "--source-revision", revision)
    result = json.loads((evidence / "proof.json").read_bytes())
    if (result.get("autoModPlanChecked") is not True or result.get("targetContractChecked") is not True or
        result.get("targetTransferVerified") is not True or
        result.get("robotAcceptanceVerified") is not False or result.get("readyForApply") is not False):
        raise ValueError("The published runtime did not produce the expected handoff receipt")


def restore(source, target, backup, source_stack, stack, port, env, source_port=19987):
    target.mkdir(mode=0o700)
    retained = (backup / "configuration.env").read_bytes()
    if retained != env:
        raise ValueError("Backup environment differs from the original")
    (target / ".env").write_bytes(retained)
    (target / ".env").chmod(0o600)
    for name in ("docker-compose.yml", "scripts/cloud/postgres-init/01-create-databases.sh"):
        path = target / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes((source / name).read_bytes())
    # PostgreSQL reads this bind mount as its own unprivileged user.
    initializer = target / "scripts/cloud/postgres-init/01-create-databases.sh"
    initializer.parent.chmod(0o755)
    initializer.chmod(0o755)
    override = (source / "preview-launch.compose.yaml").read_text()
    source_binding = f"127.0.0.1:{source_port}:8080"
    if override.count(source_binding) != 1:
        raise ValueError("Unexpected original preview port")
    (target / "preview-launch.compose.yaml").write_text(override.replace(source_binding, f"127.0.0.1:{port}:8080"))

    run(stack + ["create", "--no-build", "postgres", "api"], "Create stopped recovery containers")
    verify_separate_volumes(source_stack, stack)
    run(stack + ["up", "-d", "--no-build", "--no-recreate", "--wait", "postgres"], "Start the new recovery database")
    for database, member in zip(DATABASES, ("state.dump", "memory.dump")):
        if query(stack, database, "SELECT to_regclass('public.openjibo_release_rehearsal') IS NULL") != b"t":
            raise ValueError("Expected a dedicated fresh recovery database")
        with (backup / member).open("rb") as data:
            run(stack + ["exec", "-T", "postgres", "pg_restore", "--exit-on-error", "--no-owner", "--no-acl",
                         "-U", "openjibo", "-d", database], "Restore the synthetic database", stdin=data)
    with (backup / "api-data.tar").open("rb") as data:
        run(stack + ["run", "--rm", "--no-deps", "-T", "--entrypoint", "tar", "api", "-xpf", "-", "-C", "/data"],
            "Restore the synthetic API volume", stdin=data)
    run(stack + ["up", "-d", "--no-build", "--no-recreate", "migrate", "api"], "Start the recovered preview")
    health(stack, port)
    verify_markers(stack)
    write_recovery_markers(stack)
    run(stack + ["stop", "--timeout", "45", "api", "postgres"], "Stop both recovery services")
    run(stack + ["up", "-d", "--no-build", "--wait", "postgres"], "Restart the recovered database")
    run(stack + ["up", "-d", "--no-deps", "--no-build", "--force-recreate", "api"], "Replace the recovered API")
    health(stack, port)
    verify_separate_volumes(source_stack, stack)
    verify_markers(stack, RECOVERY_MARKER)


def rehearse(work, planner=None, revision=None):
    original, recovery, backup = (work / name for name in ("install", "restore", "backup"))
    base_name, restore_name = "openjibo-linux-preview-check", "openjibo-linux-preview-restore"
    for project in (base_name, restore_name):
        if any(resources(project, kind) for kind in ("containers", "volumes", "networks")):
            raise ValueError("A dedicated rehearsal project already exists")
    prepared = json.loads(python(SCRIPTS / "prepare-published-starter.py", "Attest the public portable bundle",
                                 "--channel", "preview", "--version", RELEASE, "--cpu-profile", "portable",
                                 "--destination", original, "--download-with-gh", timeout=150))
    if prepared.get("provenance_verified") is not True or prepared.get("version") != RELEASE:
        raise ValueError("The expected signed release was not verified")
    launch = SCRIPTS / "launch-published-starter.py"
    launch_args = ("--directory", original, "--project", base_name, "--port", "19987")
    python(launch, "Check owner prerequisites", *launch_args)
    source_stack, target_stack = compose(original, base_name), compose(recovery, restore_name)
    try:
        python(launch, "Launch the portable preview", *launch_args, "--start", timeout=1000)
        health(source_stack, 19987)
        if planner:
            verify_conversion_target(source_stack, work, planner, revision)
            print("Signed preview target passed AutoMod planning with recovery blockers intact.", flush=True)
        write_markers(source_stack)
        env = (original / ".env").read_bytes()
        container = run(source_stack + ["ps", "-q", "api"], "Read original API identity")
        run(source_stack + ["up", "-d", "--no-deps", "--no-build", "--force-recreate", "api"], "Replace the original API")
        health(source_stack, 19987)
        if run(source_stack + ["ps", "-q", "api"], "Read replaced API identity") == container:
            raise ValueError("The API container was not replaced")
        verify_markers(source_stack)
        print("Fresh startup and API replacement passed with all synthetic markers.", flush=True)
        run(source_stack + ["stop", "--timeout", "45", "api", "migrate"], "Quiesce original writers")
        backup_tool = original / "scripts/cloud/backup-self-hosted.py"
        captured = json.loads(python(
            backup_tool, "Capture both databases and API volume", "capture", "--directory", original,
            "--project-name", base_name, "--env-file", original / ".env", "--compose-file",
            original / "docker-compose.yml", "--compose-file", original / "preview-launch.compose.yaml",
            "--writers-stopped", "--output", backup, timeout=240, backup_diagnostic=True,
        ))
        python(backup_tool, "Verify backup bytes", "verify", "--backup", backup,
               "--expected-manifest-sha256", captured["manifestSha256"], backup_diagnostic=True)
        restore(original, recovery, backup, source_stack, target_stack, 19988, env)
        source_volumes = resources(base_name, "volumes")
        recovery_volumes = resources(restore_name, "volumes")
        if len(source_volumes) != 2 or len(recovery_volumes) != 2 or source_volumes & recovery_volumes:
            raise ValueError("The restore did not use two independent volumes")
        run(source_stack + ["up", "-d", "--no-deps", "--no-build", "api"], "Restart the original fixture API")
        health(source_stack, 19987)
        verify_markers(source_stack)
        if (original / ".env").read_bytes() != env:
            raise ValueError("Original environment changed")
    finally:
        stop_failed = False
        for directory, stack in ((recovery, target_stack), (original, source_stack)):
            if not (directory / "preview-launch.compose.yaml").is_file():
                continue
            try:
                run(stack + ["stop", "--timeout", "45", "api", "migrate", "postgres"], "Stop the rehearsal")
            except (ValueError, subprocess.TimeoutExpired):
                stop_failed = True
        if stop_failed:
            raise ValueError("Could not stop all rehearsal services")
    for project in (base_name, restore_name):
        if run(["docker", "ps", "-q", "--filter", f"label=com.docker.compose.project={project}"], "Check stop"):
            raise ValueError("A rehearsal container is still running")
    return {"release": RELEASE, "runtimeImage": prepared["runtime_image"], "archiveSha256": prepared["archive_sha256"],
            "host": {"os": platform.system(), "architecture": platform.machine(),
                     "dockerServerVersion": run(["docker", "version", "--format", "{{.Server.Version}}"],
                                                "Read Docker version").decode(),
                     "composeVersion": run(["docker", "compose", "version", "--short"], "Read Compose version").decode()},
            "signedProvenanceVerified": True, "freshLoopbackHealthPassed": True,
            "conversionTargetHandoffVerified": planner is not None,
            "replacementPersistedSyntheticMarkers": True, "backupBytesVerified": True,
            "separateRestoreAndReplacementVerified": True,
            "recoveryVolumesVerifiedBeforeRestore": True, "recoveryRestartPersistedDistinctMarkers": True,
            "sourceMarkersUnchanged": True, "projectsStopped": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--work", required=True, type=Path, help="New private fixture directory")
    parser.add_argument("--receipt", required=True, type=Path, help="New redacted JSON output")
    parser.add_argument("--automod-planner", type=Path, help="Reviewed AutoMod planner for the fixture handoff")
    parser.add_argument("--source-revision")
    args = parser.parse_args()
    if bool(args.automod_planner) != bool(args.source_revision):
        parser.error("--automod-planner and --source-revision must be supplied together")
    try:
        if platform.system() != "Linux" or platform.machine() != "x86_64":
            raise ValueError("Requires Linux x86_64")
        endpoint = "unix:///var/run/docker.sock"
        if (os.environ.get("DOCKER_HOST") not in (None, "", endpoint) or
            run(["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"],
                "Check Docker locality") != endpoint.encode()):
            raise ValueError("Requires the local system Docker daemon")
        if args.receipt.exists() or args.receipt.is_symlink():
            raise ValueError("Receipt already exists")
        for port in (19987, 19988):
            with socket.socket() as listener:
                listener.bind(("127.0.0.1", port))
        args.work.mkdir(mode=0o700)
        os.umask(0o077)
        planner = args.automod_planner.resolve(strict=True) if args.automod_planner else None
        report = rehearse(args.work.resolve(), planner, args.source_revision)
        with args.receipt.open("x", encoding="utf-8") as output:
            json.dump(report, output, indent=2)
            output.write("\n")
        print("Signed Linux preview installation, replacement, and separate restore passed.")
    except (OSError, ValueError, KeyError, subprocess.TimeoutExpired) as error:
        print(f"Linux preview rehearsal stopped: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
