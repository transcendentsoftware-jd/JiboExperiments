#!/usr/bin/env python3
"""Build the self-contained preview tools ZIP from an exact source commit."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[3]
TOOLS = (
    "backup-self-hosted.py",
    "inspect-openjibo-host.py",
    "launch-published-starter.py",
    "preflight-native-linux-starter.py",
    "preflight-whisper-avx2.py",
    "prepare-published-starter.py",
    "prepare-self-hosted-readiness.py",
    "restore-published-portable-preview.py",
    "stage-published-portable-upgrade.py",
    "verify-openjibo-starter-bundle.py",
    "verify-runtime-migration-upgrade.py",
    "verify-starter-provenance.py",
)
SOURCES = {"LICENSE": "LICENSE", "README.md": "OpenJibo/docs/standalone-preview-tools.md",
           **{f"scripts/cloud/{name}": f"OpenJibo/scripts/cloud/{name}" for name in TOOLS}}


def git(root, *args):
    return subprocess.run(["git", "-C", str(root), *args], capture_output=True, check=True,
                          timeout=20).stdout


def build(root, revision, output):
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Supply a full Git commit ID")
    if git(root, "cat-file", "-t", revision).strip() != b"commit":
        raise ValueError("Supply a Git commit object")
    if output.suffix.lower() != ".zip" or output.exists() or output.is_symlink():
        raise ValueError("Choose a new ZIP path")

    entries = {}
    for name, source in SOURCES.items():
        recorded = git(root, "ls-tree", "-z", revision, "--", source).partition(b"\t")[0].split()
        if len(recorded) != 3 or recorded[0] not in (b"100644", b"100755") or recorded[1] != b"blob":
            raise ValueError(f"Expected a committed regular file for {name}")
        size = int(git(root, "cat-file", "-s", f"{revision}:{source}"))
        if not 0 < size <= 512 * 1024:
            raise ValueError(f"Unexpected committed size for {name}")
        entries[name] = git(root, "cat-file", "blob", f"{revision}:{source}")
    entries["MANIFEST.json"] = (json.dumps({
        "schema": "openjibo.preview-tools.v1", "sourceRevision": revision,
        "sha256": {name: hashlib.sha256(data).hexdigest() for name, data in entries.items()},
    }, indent=2, sort_keys=True) + "\n").encode()

    descriptor, staged = tempfile.mkstemp(prefix=".openjibo-preview-tools-", dir=output.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            with zipfile.ZipFile(stream, "w") as archive:
                for name, data in sorted(entries.items()):
                    info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
                    info.create_system = 3
                    info.external_attr = (stat.S_IFREG | 0o644) << 16
                    archive.writestr(info, data)
            stream.flush()
            os.fsync(stream.fileno())
        archive_sha256 = hashlib.sha256(Path(staged).read_bytes()).hexdigest()
        # Windows rename fails if the destination already exists. On POSIX,
        # hard-link the completed file to preserve the same no-overwrite rule.
        if os.name == "nt":
            os.rename(staged, output)
        else:
            os.link(staged, output)
    finally:
        Path(staged).unlink(missing_ok=True)
    return {"sourceRevision": revision, "archiveSha256": archive_sha256}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        print(json.dumps(build(ROOT, args.commit, args.output), sort_keys=True))
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        detail = str(error) if type(error) is ValueError else "Check the commit and use a new ZIP in a writable directory"
        parser.exit(1, f"Preview tools build stopped. {detail}.\n")


if __name__ == "__main__":
    main()
