#!/usr/bin/env python3
"""Compare shipped SQL bytes with an explicitly selected preview. Never start an image."""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile


MIGRATIONS = "/app/migrations/Migrations/PostgreSql"
IMAGE_ID = re.compile(r"sha256:[a-f0-9]{64}")
CONTAINER_ID = re.compile(r"[a-f0-9]{64}")
SCRIPT_NAME = re.compile(r"PostgreSql/([0-9][a-zA-Z0-9_.-]*\.sql)")
MAX_ARCHIVE = 8 * 1024 * 1024
MAX_SCRIPT = 512 * 1024
MAX_SCRIPTS = 256


def release_identity(release, profile):
    spec = importlib.util.spec_from_file_location(
        "published_starter", Path(__file__).with_name("prepare-published-starter.py"))
    starter = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(starter)
    return starter.release_identity(release, profile)


def read_scripts(stream):
    size = stream.seek(0, 2)
    if not 0 < size <= MAX_ARCHIVE:
        raise ValueError("Unexpected migration archive size")
    stream.seek(0)
    scripts = {}
    seen = set()
    with tarfile.open(fileobj=stream, mode="r:") as archive:
        for index, member in enumerate(archive):
            if index > MAX_SCRIPTS:
                raise ValueError("Too many archive entries")
            if index == 0 and member.isdir() and member.name == "PostgreSql":
                continue
            match = SCRIPT_NAME.fullmatch(member.name)
            if not match or not member.isfile() or member.sparse is not None:
                raise ValueError("Unexpected archive member")
            name = match[1]
            if name.casefold() in seen or not 0 < member.size <= MAX_SCRIPT:
                raise ValueError("Duplicate migration or invalid script size")
            seen.add(name.casefold())
            with archive.extractfile(member) as file:
                data = file.read(MAX_SCRIPT + 1)
            if len(data) != member.size:
                raise ValueError("Truncated migration")
            scripts[name] = data
    if not scripts:
        raise ValueError("Missing migration scripts")
    return scripts


def docker(*args, output=subprocess.PIPE, timeout=30):
    return subprocess.run(["docker", *args], stdout=output, stderr=subprocess.DEVNULL,
                          check=True, timeout=timeout).stdout


def image_id(image, command=None):
    command = command or docker
    value = command("image", "inspect", "--format", "{{.Id}}", "--", image).decode("ascii").strip()
    if not IMAGE_ID.fullmatch(value):
        raise ValueError("Unexpected image identity")
    return value


def copy_scripts(image, command=None):
    command = command or docker
    container = command("create", "--pull", "never", "--network", "none", image).decode("ascii").strip()
    if not CONTAINER_ID.fullmatch(container):
        raise ValueError("Unexpected inspection container identity")
    try:
        with tempfile.TemporaryFile() as stream:
            command("cp", f"{container}:{MIGRATIONS}", "-", output=stream, timeout=60)
            return read_scripts(stream)
    finally:
        command("rm", "--volumes", container, output=subprocess.DEVNULL)


def compare(baseline, candidate):
    missing = sorted(baseline.keys() - candidate.keys())
    changed = sorted(name for name in baseline.keys() & candidate.keys() if baseline[name] != candidate[name])
    noncanonical = sorted(name for name, data in candidate.items() if b"\r\n" in data)
    return {
        "compatible": not (missing or changed or noncanonical),
        "preservedCount": len(baseline) - len(missing) - len(changed),
        "added": sorted(candidate.keys() - baseline.keys()),
        "missing": missing,
        "changed": changed,
        "noncanonical": noncanonical,
        "candidateScriptSha256": {name: hashlib.sha256(data).hexdigest()
                                  for name, data in sorted(candidate.items())},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-release", required=True)
    parser.add_argument("--cpu-profile", choices=("portable", "avx2"), required=True)
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--pull-baseline", action="store_true")
    args = parser.parse_args()
    try:
        baseline = release_identity(args.baseline_release, args.cpu_profile)
        reference = baseline["runtime_image"]
        if args.pull_baseline:
            docker("pull", "--platform", "linux/amd64", reference, output=subprocess.DEVNULL, timeout=300)
        baseline_id = image_id(reference)
        candidate_id = image_id(args.candidate)
        result = compare(copy_scripts(baseline_id), copy_scripts(candidate_id))
        result.update(baselineRelease=args.baseline_release, baselineImage=reference,
                      cpuProfile=args.cpu_profile, candidateImageId=candidate_id)
        print(json.dumps(result, indent=2, sort_keys=True))
        if not result["compatible"]:
            parser.exit(2, "Candidate migration bytes differ from the expected upgrade baseline.\n")
    except (OSError, ValueError, tarfile.TarError, subprocess.SubprocessError):
        parser.exit(1, "Could not compare the candidate and baseline migration archives.\n")


if __name__ == "__main__":
    main()
