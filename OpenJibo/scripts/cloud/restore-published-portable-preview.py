#!/usr/bin/env python3
"""Restore a verified portable preview backup into fresh local volumes."""

import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path, PurePosixPath
import platform
import shutil
import socket
import subprocess
import tarfile


spec = importlib.util.spec_from_file_location(
    "upgrade_stage", Path(__file__).with_name("stage-published-portable-upgrade.py"))
stage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stage)
launcher = stage.launcher
backup = stage.backup
migration = stage.migration
COMPOSE = stage.COMPOSE
OVERRIDE = stage.OVERRIDE
ARCHIVE = "api-data.tar"
DUMPS = {"openjibo_state": "state.dump", "openjibo_memory": "memory.dump"}


def check_volume_archive(path):
    seen = set()
    with tarfile.open(path, "r:") as archive:
        for member in archive:
            raw = member.name
            name = PurePosixPath(raw)
            if (not raw or "\\" in raw or "\0" in raw or name.is_absolute() or ".." in name.parts
                    or not (member.isdir() or member.isfile()) or member.sparse is not None
                    or (name == PurePosixPath(".") and not member.isdir()) or name in seen):
                raise ValueError("API volume archive has an unsupported or unsafe member")
            seen.add(name)
    if not seen:
        raise ValueError("API volume archive is empty")


def checked_backup(directory, expected, source, original_port, image):
    verified = backup.verify(directory, expected)
    if verified["integrationCoverage"]["separateRetentionReviewRequired"]:
        raise ValueError("Use manual recovery to review and restore separately retained integration data")
    manifest_bytes = (directory / "manifest.json").read_bytes()
    if hashlib.sha256(manifest_bytes).hexdigest() != expected:
        raise ValueError("Backup manifest changed during recovery verification")
    manifest = json.loads(manifest_bytes, object_pairs_hook=backup.unique_object)
    if (manifest.get("applicationWritersObservedStopped") is not True
            or manifest.get("externalWritersStoppedAcknowledged") is not True):
        raise ValueError("Use a quiesced preview backup")

    def configuration(name):
        with (directory / name).open("rb") as stream:
            data = stream.read(backup.RUNTIME_LIMIT + 1)
        observed = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        if len(data) > backup.RUNTIME_LIMIT or observed != manifest["files"][name]:
            raise ValueError("Backup configuration changed during recovery verification")
        return data

    runtime = json.loads(configuration(backup.RUNTIME_FILE), object_pairs_hook=backup.unique_object)
    if any(runtime["containers"][service]["imageReference"] != image for service in ("api", "migrate")):
        raise ValueError("Use the original signed preview matching the backup")
    override = launcher.preview_override(original_port).encode()
    candidates = (override, override.replace(b"\n", b"\r\n"))
    compose_inputs = backup.compose_inputs([source / COMPOSE])
    if not any(runtime["composeInputs"] == compose_inputs + [
            {"filename": OVERRIDE, "sha256": hashlib.sha256(content).hexdigest()}] for content in candidates):
        raise ValueError("The original Compose package or loopback port does not match the backup")
    check_volume_archive(directory / ARCHIVE)
    return configuration("configuration.env"), runtime, manifest["files"], verified["integrationCoverage"]


def check_new_project(command, project, names):
    label = f"label=com.docker.compose.project={project}"
    for operation in (("ps", "-aq"), ("volume", "ls", "-q"), ("network", "ls", "-q")):
        if command(*operation, "--filter", label).strip():
            raise ValueError("The recovery project already has Docker resources")
    volumes = command("volume", "ls", "--format", "{{.Name}}").decode().splitlines()
    networks = command("network", "ls", "--format", "{{.Name}}").decode().splitlines()
    if set(names.values()) & set(volumes) or project + "_default" in networks:
        raise ValueError("A recovery volume or network name is already in use")
    # A manually named container can collide even if it has no Compose labels.
    containers = command("ps", "--all", "--format", "{{.Names}}").decode().splitlines()
    if any(f"{project}-{service}-1" in containers for service in ("api", "migrate", "postgres")):
        raise ValueError("A recovery container name is already in use")


def verify_recovery_configuration(command, stack, runtime):
    rendered = json.loads(command(*stack, "config", "--format", "json"),
                          object_pairs_hook=backup.unique_object)
    for service in ("api", "migrate", "postgres"):
        original = runtime["containers"][service]
        planned = rendered["services"][service]
        observed = backup.environment({"Config": {"Env": original["environment"]}})
        if (planned["image"] != original["imageReference"]
                or any(not isinstance(value, str) or observed.get(key) != value
                       for key, value in planned["environment"].items())):
            raise ValueError(f"Recovery Compose settings differ from the backed-up {service} container")


def restore_member(command, directory, name, records, *operation):
    path = directory / name
    backup.regular(path)
    with path.open("rb") as stream:
        digest = hashlib.sha256()
        size = 0
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
            size += len(chunk)
        if records[name] != {"bytes": size, "sha256": digest.hexdigest()}:
            raise ValueError("A backup payload changed before restore")
        stream.seek(0)
        command(*operation, stdin=stream, timeout=600)


def restore(args):
    launcher.parameters(args.original_project, args.original_port)
    launcher.parameters(args.project, args.port)
    if args.original_project == args.project or args.original_port == args.port:
        raise ValueError("Choose a separate recovery project and loopback port")
    source = launcher.checked_files(stage.plain_directory(args.starter))
    directory = stage.plain_directory(args.backup)
    output = stage.plain_directory(Path(args.output).parent) / Path(args.output).name
    if any(output == item or item in output.parents for item in (source, directory)) or output.exists() or output.is_symlink():
        raise ValueError("Choose a new private output directory beside the starter and backup")
    version, image = launcher.manifest_identity((source / "MANIFEST.json").read_bytes())
    if image not in (launcher.PORTAL_IMAGE, launcher.PRIVACY_IMAGE):
        raise ValueError("Recovery supports the reviewed signed portable preview pair")
    settings, runtime, records, integration = checked_backup(directory, args.expected_manifest_sha256, source, args.original_port, image)

    system = platform.system()
    if system not in ("Linux", "Windows") or platform.machine().lower() not in ("x86_64", "amd64"):
        raise ValueError("Use native Linux x86-64 or Windows Docker Desktop")
    if args.sudo_docker and (system != "Linux" or os.geteuid() == 0):
        raise ValueError("Use --sudo-docker from a normal Linux user account")
    docker = ["sudo", "-n", "docker"] if args.sudo_docker else ["docker"]
    env = launcher.clean_environment()
    docker += ["--host", launcher.local_docker_endpoint(docker, env, system)]
    server = launcher.run(docker + ["info", "--format", "{{.OSType}}/{{.Architecture}}/{{.OperatingSystem}}"], env)
    if not server.startswith("linux/x86_64/") or (system == "Windows" and "docker desktop" not in server.lower()):
        raise ValueError("Use the local Linux x86-64 engine")

    def command(*parts, output=subprocess.PIPE, stdin=None, timeout=45):
        return subprocess.run(docker + list(parts), stdout=output, stdin=stdin, stderr=subprocess.DEVNULL,
                              env=env, timeout=timeout, check=True).stdout

    image_id = migration.image_id(image, command)
    postgres = runtime["containers"]["postgres"]
    if (any(runtime["containers"][name]["imageId"] != image_id for name in ("api", "migrate"))
            or postgres["imageReference"] != "postgres:16-alpine"
            or migration.image_id(postgres["imageReference"], command) != postgres["imageId"]):
        raise ValueError("The cached original runtime or PostgreSQL image differs from the backup")

    names = {"api": args.project + "_api-data", "postgres": args.project + "_postgres-data"}
    check_new_project(command, args.project, names)
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", args.port))

    output.mkdir(mode=0o700)
    shutil.copytree(source, output, dirs_exist_ok=True)
    launcher.checked_files(output)
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    with os.fdopen(os.open(output / ".env", flags, 0o600), "wb") as stream:
        stream.write(settings)
    with (output / OVERRIDE).open("x", encoding="utf-8") as stream:
        stream.write(launcher.preview_override(args.port))
    stack = ["compose", "--project-directory", str(output), "--project-name", args.project,
             "--env-file", str(output / ".env"), "-f", str(output / COMPOSE),
             "-f", str(output / OVERRIDE), "--profile", "self-hosted"]
    plan = {"project": args.project, "port": args.port, "candidateImage": image, "candidateImageId": image_id,
            "postgresImageId": postgres["imageId"], "volumes": names}

    def inspect_layout():
        items = launcher.preview_containers(docker, env, output, args.project, image)
        for service, target in (("api", "/data"), ("postgres", "/var/lib/postgresql/data")):
            if service not in items:
                raise ValueError("A dedicated recovery container is missing")
            container = backup.inspect_container(docker, items[service].id)
            if backup.named_volume(container, target) != names[service]:
                raise ValueError("The recovery container does not use its own volume")
            labels = json.loads(command("volume", "inspect", "--format", "{{json .Labels}}", names[service]))
            if labels.get("com.docker.compose.project") != args.project:
                raise ValueError("The recovery volume belongs to another project")
        return items

    verify_recovery_configuration(command, stack, runtime)
    with (output / ".restore-attempt.json").open("x", encoding="utf-8") as stream:
        json.dump({"project": args.project, "backupManifestSha256": args.expected_manifest_sha256}, stream)
    try:
        command(*stack, "create", "--no-build", "--pull", "never", "postgres", "api", timeout=120)
        created = inspect_layout()
        if any(item.running for item in created.values()):
            raise ValueError("The new recovery containers should be stopped")
        command(*stack, "up", "-d", "--no-build", "--no-recreate", "--pull", "never", "--wait", "postgres", timeout=120)
        database = inspect_layout()["postgres"]
        if database.id != created["postgres"].id or database.health != "healthy":
            raise ValueError("The dedicated recovery database is not healthy")
        for name, member in DUMPS.items():
            query = ("SELECT NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c "
                     "JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace "
                     "WHERE n.nspname NOT LIKE 'pg_%' AND n.nspname <> 'information_schema')")
            if command("exec", database.id, "psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-U",
                       "openjibo", "-d", name, "-c", query).strip() != b"t":
                raise ValueError("The recovery database is not empty")
            restore_member(command, directory, member, records, "exec", "-i", database.id,
                           "pg_restore", "--single-transaction", "--exit-on-error", "--no-owner",
                           "--no-acl", "-U", "openjibo", "-d", name)
        inspect_layout()
        restore_member(command, directory, ARCHIVE, records, "run", "--rm", "-i", "--pull", "never",
                       "--network", "none", "--read-only", "--mount", f"type=volume,source={names['api']},target=/data",
                       "--entrypoint", "/bin/tar", image_id, "-xpf", "-", "-C", "/data")
        command(*stack, "up", "-d", "--no-build", "--no-recreate", "--pull", "never",
                "migrate", "api", timeout=240)
        launcher.wait_health(args.port)
        stage.verify_applied(plan, output, docker, env)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError, backup.BackupError):
        try:
            recovered = launcher.preview_containers(docker, env, output, args.project, image)
            for item in recovered.values():
                if item.running:
                    command("stop", "--time", "45", item.id, timeout=60)
        except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
            raise ValueError("Recovery is incomplete. Inspect the isolated recovery project's service state") from None
        raise

    receipt = {"restored": True, "healthPassed": True, "separateVolumesVerified": True,
               "version": version, "image": image, "backupManifestSha256": args.expected_manifest_sha256,
               "project": args.project, "port": args.port, "integrationCoverage": integration}
    with (output / "restore-result.json").open("x", encoding="utf-8") as stream:
        json.dump(receipt, stream, indent=2)
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("starter", "backup", "output"):
        parser.add_argument("--" + name, required=True, type=Path)
    parser.add_argument("--expected-manifest-sha256", required=True)
    parser.add_argument("--original-project", required=True)
    parser.add_argument("--original-port", required=True, type=int)
    parser.add_argument("--project", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--sudo-docker", action="store_true")
    try:
        print(json.dumps(restore(parser.parse_args()), sort_keys=True))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError, tarfile.TarError, backup.BackupError) as error:
        detail = (str(error) if type(error) in (ValueError, launcher.LaunchCheckError, backup.BackupError)
                  else "Check the verified backup, fresh recovery project and local Docker engine")
        parser.exit(1, f"Preview recovery stopped. {detail}\n")


if __name__ == "__main__":
    main()
