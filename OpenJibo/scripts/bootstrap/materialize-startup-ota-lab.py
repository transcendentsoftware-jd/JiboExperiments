#!/usr/bin/env python3
"""Materialize an already-verified Startup ZIP in a detached host fixture."""

import argparse
from hashlib import sha256
from io import BytesIO
import json
import os
from pathlib import Path
import stat
import sys
import tempfile
from zipfile import BadZipFile, ZIP_STORED, ZipFile


MEMBERS = {"LICENSE", "index.html", "openjibo-hero.png", "package.json", "startup.js"}
LIMIT = 4 * 1024 * 1024


class InstalledStartupMismatch(ValueError):
    """A published lab release no longer matches its verified package."""


def directory(path):
    if path.resolve() != path or not path.is_dir():
        raise ValueError("Expected a detached directory without symlinks")


def read_regular(path):
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_size > LIMIT:
        raise ValueError("Unexpected file in the lab store")
    return path.read_bytes()


def inspect_package(data, version):
    if len(data) > LIMIT or version not in ("0.3.0", "0.3.1"):
        raise ValueError("Unexpected Startup lab package")
    with ZipFile(BytesIO(data)) as package:
        entries = package.infolist()
        if len(entries) != len(MEMBERS) or {item.filename for item in entries} != MEMBERS:
            raise ValueError("Unexpected Startup archive members")
        if sum(item.file_size for item in entries) > LIMIT or any(
            item.compress_type != ZIP_STORED or item.flag_bits & 1 or
            not stat.S_ISREG(item.external_attr >> 16) for item in entries
        ):
            raise ValueError("Unsupported Startup archive entry")
        files = {item.filename: package.read(item) for item in entries}
    manifest = json.loads(files["package.json"])
    if (manifest["name"], manifest["version"], manifest["main"], manifest["jibo"]) != (
        "openjibo-startup", version, "startup.js", {"main": "index.html"}
    ):
        raise ValueError("Startup archive manifest does not match the selected release")
    return files


def verify_files(release, files):
    directory(release)
    try:
        matches = {child.name for child in release.iterdir()} == MEMBERS and all(
            read_regular(release / name) == data for name, data in files.items()
        )
    except ValueError as error:
        raise InstalledStartupMismatch("Installed Startup file has an unexpected type or size") from error
    if not matches:
        raise InstalledStartupMismatch("Installed Startup files differ from the verified package")


def sync_directory(path):
    if os.name == "posix":
        fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def write(stream, data):
    with stream:
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())


def materialize(root, version, data, check_only=False):
    root = root.absolute()
    directory(root)
    if root == root.parent:
        raise ValueError("Use a detached lab root")
    files = inspect_package(data, version)
    digest = sha256(data).hexdigest()
    releases = root / "releases"
    release = releases / digest
    selection = root / "selected.json"
    receipt = {"version": version, "packageSha256": digest, "relativeDirectory": f"releases/{digest}"}
    encoded = (json.dumps(receipt, sort_keys=True) + "\n").encode()
    if not check_only:
        releases.mkdir(exist_ok=True)
        directory(releases)
        if not os.path.lexists(release):
            with tempfile.TemporaryDirectory(dir=releases) as scratch:
                staged = Path(scratch) / digest
                staged.mkdir()
                for name, payload in files.items():
                    write((staged / name).open("xb"), payload)
                verify_files(staged, files)
                sync_directory(staged)
                staged.rename(release)
                sync_directory(releases)
        verify_files(release, files)
        if os.path.lexists(selection) and read_regular(selection) == encoded:
            return receipt
        fd, temporary = tempfile.mkstemp(dir=root)
        try:
            write(os.fdopen(fd, "wb"), encoded)
            os.replace(temporary, selection)
            sync_directory(root)
        finally:
            Path(temporary).unlink(missing_ok=True)
    directory(releases)
    verify_files(release, files)
    if read_regular(selection) != encoded:
        raise ValueError("Startup selection differs from the verified release")
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("install", "verify"))
    parser.add_argument("root", type=Path)
    parser.add_argument("version")
    args = parser.parse_args()
    try:
        receipt = materialize(args.root, args.version, sys.stdin.buffer.read(LIMIT + 1), args.action == "verify")
        print(json.dumps(receipt, sort_keys=True))
    except InstalledStartupMismatch:
        parser.exit(3, "Installed Startup files differ from the verified package.\n")
    except (OSError, ValueError, KeyError, TypeError, BadZipFile):
        parser.exit(1, "The detached Startup installation could not be verified.\n")


if __name__ == "__main__":
    main()
