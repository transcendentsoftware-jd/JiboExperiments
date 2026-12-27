#!/usr/bin/env python3
"""Stage or explicitly apply the rehearsed portable preview upgrade."""

import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import platform
import re
import shutil
import stat
import subprocess
import tarfile


def load(filename):
    path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(path.stem, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


launcher = load("launch-published-starter.py")
backup = load("backup-self-hosted.py")
migration = load("verify-runtime-migration-upgrade.py")

COMPOSE = "docker-compose.yml"
OVERRIDE = "preview-launch.compose.yaml"
LEGACY_FILE = "/app/api/App_Data/user-integrations.json"
PLAN = "upgrade-plan.json"
ATTEMPT = ".upgrade-apply-attempt.json"
RESULT = "upgrade-result.json"


def plain_directory(path):
    full = Path(path).absolute()
    for entry in (full, *full.parents):
        metadata = entry.lstat()
        if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Use a regular directory without symlink or junction ancestors")
    if not full.is_dir():
        raise ValueError("Use a regular directory")
    return full.resolve(strict=True)


def validate_layout(source, target, port):
    old_version, old_image = launcher.manifest_identity((source / "MANIFEST.json").read_bytes())
    new_version, new_image = launcher.manifest_identity((target / "MANIFEST.json").read_bytes())
    if (old_image, new_image) != (launcher.PORTAL_IMAGE, launcher.PRIVACY_IMAGE):
        raise ValueError("Choose the rehearsed portable upgrade from 41757874916 to 41768412801")
    old_compose = (source / COMPOSE).read_bytes()
    if old_compose.count(old_image.encode()) != 2 or (
            old_compose.replace(old_image.encode(), new_image.encode()) != (target / COMPOSE).read_bytes()):
        raise ValueError("Compose settings differ beyond the reviewed runtime images")
    with (source / OVERRIDE).open("rb") as stream:
        override = stream.read(4097)
    if len(override) > 4096 or override.replace(b"\r\n", b"\n") != launcher.preview_override(port).encode():
        raise ValueError("Use the original preview loopback port and launch override")
    return old_version, old_image, new_version, new_image, override


def retained_inputs(source, directory, expected):
    backup.verify(directory, expected)
    raw = (directory / "manifest.json").read_bytes()
    if hashlib.sha256(raw).hexdigest() != expected:
        raise ValueError("Backup manifest changed during staging")
    manifest = json.loads(raw, object_pairs_hook=backup.unique_object)
    if (manifest.get("applicationWritersObservedStopped") is not True
            or manifest.get("externalWritersStoppedAcknowledged") is not True):
        raise ValueError("A quiesced backup is required")

    def verified_member(name):
        with (directory / name).open("rb") as stream:
            value = stream.read(backup.RUNTIME_LIMIT + 1)
        record = manifest["files"][name]
        if (len(value) > backup.RUNTIME_LIMIT or len(value) != record["bytes"]
                or hashlib.sha256(value).hexdigest() != record["sha256"]):
            raise ValueError("Retained private configuration changed during staging")
        return value

    settings = verified_member("configuration.env")
    with (source / ".env").open("rb") as stream:
        if stream.read(backup.RUNTIME_LIMIT + 1) != settings:
            raise ValueError("Use the source environment captured in the verified backup")
    runtime = json.loads(verified_member(backup.RUNTIME_FILE), object_pairs_hook=backup.unique_object)
    if runtime["composeInputs"] != backup.compose_inputs([source / COMPOSE, source / OVERRIDE]):
        raise ValueError("Original Compose inputs differ from the verified backup")
    return settings, runtime


def check_integration_state(docker, env, api):
    settings = backup.environment(api)
    configured = [value for key, value in settings.items()
                  if key.replace("__", ":").lower() == "openjibo:userintegrations:persistencepath"]
    if configured == ["/data/user-integrations.json"]:
        return "standard-volume-path-configured"
    if configured and configured != [""]:
        raise ValueError("Review the configured integration path before staging")
    inspection = subprocess.run(
        docker + ["cp", f"{api['Id']}:{LEGACY_FILE}", "-"], env=env,
        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=15)
    missing = re.fullmatch(
        rb"(?:Error response from daemon: )?Could not find the file " +
        re.escape(LEGACY_FILE.encode()) + rb" in container " +
        re.escape(api["Id"].encode()) + rb"[\r\n]*", inspection.stderr)
    if inspection.returncode != 1 or not missing:
        raise ValueError("Review and preserve the legacy integration file before staging")
    return "legacy-default-file-absent"


def review(args, source, target, output):
    backup_dir = plain_directory(args.backup)
    old_version, old_image, new_version, new_image, override = validate_layout(source, target, args.port)
    settings, runtime = retained_inputs(source, backup_dir, args.expected_manifest_sha256)

    system = platform.system()
    if system not in ("Linux", "Windows") or platform.machine().lower() not in ("x86_64", "amd64"):
        raise ValueError("Use native Linux x86-64 or Windows Docker Desktop")
    docker = ["sudo", "-n", "docker"] if args.sudo_docker and system == "Linux" else ["docker"]
    if args.sudo_docker and (system != "Linux" or os.geteuid() == 0):
        raise ValueError("Use --sudo-docker from a normal Linux user account")
    env = launcher.clean_environment()
    endpoint = launcher.local_docker_endpoint(docker, env, system)
    docker += ["--host", endpoint]
    server = launcher.run(docker + ["info", "--format", "{{.OSType}}/{{.Architecture}}/{{.OperatingSystem}}"], env)
    if not server.startswith("linux/x86_64/") or (system == "Windows" and "docker desktop" not in server.lower()):
        raise ValueError("Use a local Linux x86-64 engine")
    source_compose = docker + ["compose", "--project-directory", str(source), "--project-name", args.project,
                               "--env-file", str(source / ".env"), "-f", str(source / COMPOSE),
                               "-f", str(source / OVERRIDE), "--profile", "self-hosted"]
    containers = backup.observe(docker, source_compose, args.project)
    observed = {name: {"imageId": item["Image"], "imageReference": item["Config"]["Image"],
                       "environment": item["Config"]["Env"]} for name, item in containers.items()}
    if observed != runtime["containers"] or any(observed[name]["imageReference"] != old_image
                                               for name in ("api", "migrate")):
        raise ValueError("The stopped source services and backup runtime configuration differ")
    # Verify the working directory, Compose files, and project labels of the source.
    original = launcher.preview_containers(docker, env, source, args.project, old_image)
    if {name: item.id for name, item in original.items()} != {name: item["Id"] for name, item in containers.items()}:
        raise ValueError("Original preview container identities changed")
    integration_status = check_integration_state(docker, env, containers["api"])

    def command(*parts, output=subprocess.PIPE, timeout=30):
        return subprocess.run(docker + list(parts), stdout=output, stderr=subprocess.DEVNULL,
                              env=env, timeout=timeout, check=True).stdout

    old_id = migration.image_id(old_image, command)
    new_id = migration.image_id(new_image, command)
    postgres = observed["postgres"]
    if any(observed[name]["imageId"] != old_id for name in ("api", "migrate")) or (
            migration.image_id(postgres["imageReference"], command) != postgres["imageId"]):
        raise ValueError("The original runtime or PostgreSQL image identity has changed")
    comparison = migration.compare(migration.copy_scripts(old_id, command), migration.copy_scripts(new_id, command))
    if not comparison["compatible"]:
        raise ValueError("Historical migration files differ or the new image has noncanonical SQL")
    if backup.identity(containers) != backup.identity(backup.observe(docker, source_compose, args.project)):
        raise ValueError("The source services changed during staging")
    for name, expected in ((".env", settings), (OVERRIDE, override)):
        with (source / name).open("rb") as stream:
            if stream.read(len(expected) + 1) != expected:
                raise ValueError("Original files changed during staging")
    compose = docker + ["compose", "--project-directory", str(output), "--project-name", args.project,
                        "--env-file", str(output / ".env"), "-f", str(output / COMPOSE),
                        "-f", str(output / OVERRIDE), "--profile", "self-hosted"]
    plan = {
        "schema": "openjibo.portable-preview-upgrade-stage.v2",
        "sourceVersion": old_version, "sourceImage": old_image, "sourceImageId": old_id,
        "candidateVersion": new_version, "candidateImage": new_image, "candidateImageId": new_id,
        "postgresImageId": postgres["imageId"], "postgresImageReference": postgres["imageReference"],
        "project": args.project, "port": args.port, "backupManifestSha256": args.expected_manifest_sha256,
        "integrationFileStatus": integration_status,
        "historicalMigrationCount": comparison["preservedCount"], "addedMigrations": comparison["added"],
        "composeCommand": compose, "volumes": {
            "api": backup.named_volume(containers["api"], "/data"),
            "postgres": backup.named_volume(containers["postgres"], "/var/lib/postgresql/data"),
        },
        "sourceCheckpoint": {
            name: {"containerId": item["Id"], "restartCount": item["RestartCount"],
                   "startedAt": item["State"].get("StartedAt"), "finishedAt": item["State"].get("FinishedAt")}
            for name, item in containers.items()
        },
        "servicesStarted": False,
    }
    return plan, settings, override, docker, env


def stage(args):
    launcher.parameters(args.project, args.port)
    source = launcher.checked_files(plain_directory(args.source), launched=True)
    target = launcher.checked_files(plain_directory(args.candidate))
    backup_dir = plain_directory(args.backup)
    output = plain_directory(Path(args.output).parent) / Path(args.output).name
    if any(output == path or path in output.parents for path in (source, target, backup_dir)):
        raise ValueError("Choose a new staging directory beside the verified source, candidate and backup")
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new staging directory")
    plan, settings, override, _, env = review(args, source, target, output)
    launcher.checked_files(target)
    # The plan is written last. Its presence is the marker for a complete stage.
    output.mkdir(mode=0o700)
    shutil.copytree(target, output, dirs_exist_ok=True)
    launcher.checked_files(output)
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    with os.fdopen(os.open(output / ".env", flags, 0o600), "wb") as stream:
        stream.write(settings)
    with (output / OVERRIDE).open("xb") as stream:
        stream.write(override)
    launcher.run(plan["composeCommand"] + ["--profile", "self-hosted", "config", "--quiet"], env)
    with (output / PLAN).open("x", encoding="utf-8") as stream:
        json.dump(plan, stream, indent=2)
    return {"staged": True, "servicesStarted": False,
            **{key: plan[key] for key in ("sourceVersion", "candidateVersion", "historicalMigrationCount",
                                          "addedMigrations", "integrationFileStatus")}}


def verify_applied(plan, output, docker, env):
    containers = launcher.preview_containers(docker, env, output, plan["project"], plan["candidateImage"])
    if set(containers) != {"api", "migrate", "postgres"}:
        raise ValueError("Expected the three upgraded preview services")
    api, migrate, postgres = (containers[name] for name in ("api", "migrate", "postgres"))
    if (not api.running or not postgres.running or postgres.health != "healthy"
            or migrate.running or migrate.status != "exited" or migrate.exit_code != 0
            or api.api_bindings != [{"HostIp": "127.0.0.1", "HostPort": str(plan["port"])}]):
        raise ValueError("Upgraded services did not reach the expected healthy loopback state")
    for service, expected_image, volume_path in (
        ("api", plan["candidateImageId"], "/data"),
        ("migrate", plan["candidateImageId"], "/data"),
        ("postgres", plan["postgresImageId"], "/var/lib/postgresql/data"),
    ):
        item = backup.inspect_container(docker, containers[service].id)
        expected_volume = plan["volumes"]["api" if service == "migrate" else service]
        if item["Image"] != expected_image or backup.named_volume(item, volume_path) != expected_volume:
            raise ValueError("The upgraded image or mounted volume differs from the reviewed plan")


def apply_staged(args):
    launcher.parameters(args.project, args.port)
    source = launcher.checked_files(plain_directory(args.source), launched=True)
    output = plain_directory(args.output)
    if (output / ATTEMPT).exists() or (output / ATTEMPT).is_symlink():
        raise ValueError("An apply was already attempted. Inspect its outcome before making further changes")
    launcher.checked_files(output, additional_files=(".env", OVERRIDE, PLAN))
    with (output / PLAN).open("rb") as stream:
        raw = stream.read(16385)
    if len(raw) > 16384:
        raise ValueError("The staged plan exceeds the review limit")
    recorded = json.loads(raw, object_pairs_hook=backup.unique_object)
    lock = source.parent / f".{args.project}.portable-upgrade.lock"
    with lock.open("x", encoding="utf-8") as stream:
        stream.write("Portable preview upgrade in progress.\n")
    try:
        plan, settings, override, docker, env = review(args, source, output, output)
        if recorded != plan:
            raise ValueError("The staged plan or original services changed. Prepare a new stage before applying")
        for name, expected in ((".env", settings), (OVERRIDE, override), (PLAN, raw)):
            with (output / name).open("rb") as stream:
                if stream.read(len(expected) + 1) != expected:
                    raise ValueError("The staged files no longer match the verified plan")
        launcher.checked_files(output, additional_files=(".env", OVERRIDE, PLAN))
        compose = plan["composeCommand"]
        launcher.run(compose + ["--profile", "self-hosted", "config", "--quiet"], env)
        with (output / ATTEMPT).open("x", encoding="utf-8") as stream:
            json.dump({"planSha256": hashlib.sha256(raw).hexdigest(), "project": args.project}, stream)
        launcher.run(compose + ["up", "-d", "--no-build", "--pull", "never", "postgres", "migrate", "api"],
                     env, timeout=900)
        launcher.wait_health(args.port)
        verify_applied(plan, output, docker, env)
        result = {"applied": True, "healthPassed": True, "originalVolumesVerified": True,
                  "sourceVersion": plan["sourceVersion"], "candidateVersion": plan["candidateVersion"],
                  "candidateImage": plan["candidateImage"], "backupManifestSha256": plan["backupManifestSha256"]}
        with (output / RESULT).open("x", encoding="utf-8") as stream:
            json.dump(result, stream, indent=2)
        return result
    finally:
        lock.unlink()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for item in ("source", "backup", "output"):
        parser.add_argument("--" + item, type=Path, required=True)
    parser.add_argument("--candidate", type=Path, help="Freshly prepared signed candidate for staging")
    parser.add_argument("--apply", action="store_true", help="Apply an existing stage after rechecking it")
    parser.add_argument("--expected-manifest-sha256", required=True)
    parser.add_argument("--project", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--sudo-docker", action="store_true")
    args = parser.parse_args()
    if args.apply == bool(args.candidate):
        parser.error("Supply --candidate to stage or --apply to use the existing stage")
    try:
        result = apply_staged(args) if args.apply else stage(args)
        print(json.dumps(result, sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError,
            tarfile.TarError, backup.BackupError) as error:
        detail = (str(error) if type(error) in (ValueError, launcher.LaunchCheckError, backup.BackupError)
                  else "Check the original preview, backup, and Docker engine")
        operation = "apply" if args.apply else "staging"
        parser.exit(1, f"Upgrade {operation} stopped. {detail}\n")


if __name__ == "__main__":
    main()
