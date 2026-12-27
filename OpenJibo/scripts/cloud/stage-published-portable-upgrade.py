#!/usr/bin/env python3
"""Stage the rehearsed portable upgrade from a quiesced preview and verified backup."""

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
    launcher.checked_files(target)

    compose = docker + ["compose", "--project-directory", str(output), "--project-name", args.project,
                        "--env-file", str(output / ".env"), "-f", str(output / COMPOSE),
                        "-f", str(output / OVERRIDE), "--profile", "self-hosted"]
    plan = {
        "schema": "openjibo.portable-preview-upgrade-stage.v1",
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
        "servicesStarted": False,
    }
    # The plan is written last. Its presence is the marker for a complete stage.
    output.mkdir(mode=0o700)
    shutil.copytree(target, output, dirs_exist_ok=True)
    launcher.checked_files(output)
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    with os.fdopen(os.open(output / ".env", flags, 0o600), "wb") as stream:
        stream.write(settings)
    with (output / OVERRIDE).open("xb") as stream:
        stream.write(override)
    launcher.run(compose + ["config", "--quiet"], env)
    with (output / "upgrade-plan.json").open("x", encoding="utf-8") as stream:
        json.dump(plan, stream, indent=2)
    return {"staged": True, "servicesStarted": False, "sourceVersion": old_version,
            "candidateVersion": new_version, "historicalMigrationCount": comparison["preservedCount"],
            "addedMigrations": comparison["added"], "integrationFileStatus": integration_status}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for item in ("source", "candidate", "backup", "output"):
        parser.add_argument("--" + item, type=Path, required=True)
    parser.add_argument("--expected-manifest-sha256", required=True)
    parser.add_argument("--project", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--sudo-docker", action="store_true")
    args = parser.parse_args()
    try:
        print(json.dumps(stage(args), sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError,
            tarfile.TarError, backup.BackupError) as error:
        detail = (str(error) if type(error) in (ValueError, launcher.LaunchCheckError, backup.BackupError)
                  else "Check the original preview, backup, and Docker engine")
        parser.exit(1, f"Upgrade staging stopped. {detail}\n")


if __name__ == "__main__":
    main()
