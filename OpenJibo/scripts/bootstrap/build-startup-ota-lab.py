#!/usr/bin/env python3
"""Build two deterministic Startup packages for offline OTA lab work."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import subprocess
import time
from zipfile import ZIP_STORED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[3]
BUILDER = Path("OpenJibo/scripts/bootstrap/build-startup-ota-lab.py")
SKILL = Path("OpenJibo/robot/skills/openjibo-startup")
BASELINE = "0.3.0"
CANDIDATE = "0.3.1"
MAX_SAFE_INTEGER = 2**53 - 1
MAX_PACKAGE_BYTES = 4 * 1024 * 1024
MAX_REVIEW_BYTES = 64 * 1024
PAYLOAD = {
    "LICENSE": Path("LICENSE"),
    "index.html": SKILL / "index.html",
    "openjibo-hero.png": SKILL / "openjibo-hero.png",
    "package.json": SKILL / "package.json",
    "startup.js": SKILL / "startup.js",
}


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def json_bytes(value):
    return (json.dumps(value, indent=2, sort_keys=True) + "\n").encode("utf-8")


def zip_bytes(members):
    output = io.BytesIO()
    with ZipFile(output, "w") as archive:
        for name, data in sorted(members.items()):
            entry = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            entry.compress_type = ZIP_STORED
            archive.writestr(entry, data)
    return output.getvalue()


def build(root, read_source=None):
    if read_source is None:
        read_source = lambda path: (root / path).read_bytes()
    source = {}
    for name, relative_path in PAYLOAD.items():
        data = read_source(relative_path)
        if name != "openjibo-hero.png":
            data = data.decode("utf-8").replace("\r\n", "\n").encode("utf-8")
        source[name] = data
    manifest = json.loads(source["package.json"])
    if (manifest.get("name"), manifest.get("version"), manifest.get("license"),
            manifest.get("main"), manifest.get("jibo")) != (
            "openjibo-startup", BASELINE, "MIT", "startup.js", {"main": "index.html"}):
        raise ValueError("Unexpected Startup baseline manifest")

    status = b"<p>Startup skill loaded</p>"
    if source["index.html"].count(status) != 1:
        raise ValueError("Expected exactly one Startup status marker")
    candidate = {
        **source,
        "package.json": json_bytes({**manifest, "version": CANDIDATE}),
        "index.html": source["index.html"].replace(
            status, status + f"<p>OTA lab candidate {CANDIDATE}</p>".encode("utf-8")),
    }

    bundle = {}
    releases = []
    for version, files in ((BASELINE, source), (CANDIDATE, candidate)):
        filename = f"openjibo-startup-{version}.zip"
        package = zip_bytes(files)
        bundle[filename] = package
        releases.append({
            "file": filename,
            "version": version,
            "sha256": sha256(package),
            "sizeBytes": len(package),
            "members": {
                name: {"sha256": sha256(data), "sizeBytes": len(data)}
                for name, data in files.items()
            },
        })
    bundle["lab-inventory.json"] = json_bytes({
        "schema": "openjibo.startup-ota-lab-inventory.v1",
        "scope": "offline-lab",
        "sources": {
            name: {"path": path.as_posix(), "sha256": sha256(source[name])}
            for name, path in PAYLOAD.items()
        },
        "candidateChanges": ["package.json", "index.html"],
        "declaredLicense": "MIT",
        "releaseSignaturesPresent": False,
        "redistributionReviewComplete": False,
        "releases": releases,
    })
    return zip_bytes(bundle)


def verify_source(root, revision, bundle):
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Expected a full Git commit ID")
    git = ["git", "--no-replace-objects", "-C", str(root)]

    def read_git(*args):
        return subprocess.check_output([*git, *args], stderr=subprocess.DEVNULL, timeout=15)

    if read_git("cat-file", "-t", revision).strip() != b"commit":
        raise ValueError("Expected a Git commit")
    paths = [path.as_posix() for path in (*PAYLOAD.values(), BUILDER)]
    records = {}
    for entry in read_git("ls-tree", "-r", "-z", revision, "--", *paths).split(b"\0"):
        if not entry:
            continue
        metadata, name = entry.decode("utf-8").split("\t", 1)
        mode, kind, object_id = metadata.split()
        if name not in paths or kind != "blob" or mode not in ("100644", "100755"):
            raise ValueError("Unexpected Git source entry")
        data = read_git("cat-file", "blob", object_id)
        records[name] = (data, {"gitBlob": object_id, "sha256": sha256(data), "sizeBytes": len(data)})
    if set(records) != set(paths):
        raise ValueError("Missing tracked Startup input")

    def read_source(path):
        return records[path.as_posix()][0]

    script = (root / BUILDER).read_bytes().replace(b"\r\n", b"\n")
    if script != read_source(BUILDER):
        raise ValueError("Checked-out builder differs from the requested revision")
    rebuilt = build(root, read_source)
    if bundle != rebuilt:
        raise ValueError("Bundle differs from the pinned Git source build")
    return {
        "schema": "openjibo.startup-ota-source-verification.v1",
        "sourceRevision": revision,
        "sourceTree": read_git("rev-parse", revision + "^{tree}").decode("ascii").strip(),
        "bundleSha256": sha256(rebuilt),
        "bundleBytes": len(rebuilt),
        "sourceFiles": {name: entry[1] for name, entry in sorted(records.items())},
        "bundleSourceVerified": True,
        "releaseSignaturesPresent": False,
    }


def verify_redistribution_review(raw, expected_digest, source_verification):
    if not re.fullmatch(r"[0-9a-f]{64}", expected_digest) or sha256(raw) != expected_digest:
        raise ValueError("Redistribution review does not match its independently retained SHA-256")

    def unique_object(pairs):
        result = dict(pairs)
        if len(result) != len(pairs):
            raise ValueError("Redistribution review contains duplicate JSON keys")
        return result

    review = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object)
    if (not isinstance(review, dict) or
            set(review) != {"schema", "sourceRevision", "bundleSha256", "files"} or
            review["schema"] != "openjibo.startup-ota-redistribution-review.v1" or
            review["sourceRevision"] != source_verification["sourceRevision"] or
            review["bundleSha256"] != source_verification["bundleSha256"]):
        raise ValueError("Redistribution review targets a different Startup lab build")

    files = review["files"]
    if not isinstance(files, dict) or set(files) != {path.as_posix() for path in PAYLOAD.values()}:
        raise ValueError("Redistribution review must cover exactly the packaged source files")
    for path, decision in files.items():
        if (not isinstance(decision, dict) or
                set(decision) != {"sourceSha256", "license", "evidence", "redistributionApproved"} or
                decision["sourceSha256"] != source_verification["sourceFiles"][path]["sha256"] or
                decision["redistributionApproved"] is not True or
                not all(isinstance(decision[field], str) and decision[field].strip()
                        for field in ("license", "evidence"))):
            raise ValueError("Missing matching redistribution decision for " + path)

    return {
        "schema": "openjibo.startup-ota-redistribution-verification.v1",
        "sourceRevision": source_verification["sourceRevision"],
        "bundleSha256": source_verification["bundleSha256"],
        "redistributionReviewSha256": expected_digest,
        "reviewedFileCount": len(files),
        "redistributionReviewVerified": True,
        "readyToDistribute": False,
    }


def prepare_unsigned_offer(bundle, verification, output, sequence, expires_at_ms):
    if not (type(sequence) is int and 1 <= sequence <= MAX_SAFE_INTEGER):
        raise ValueError("Expected a positive lab sequence representable in JavaScript")
    if not (type(expires_at_ms) is int and time.time_ns() // 1_000_000 < expires_at_ms <= MAX_SAFE_INTEGER):
        raise ValueError("Expected a future Unix expiry in milliseconds")

    # The caller has already compared the complete archive to the pinned build.
    candidate_name = f"openjibo-startup-{CANDIDATE}.zip"
    with ZipFile(io.BytesIO(bundle)) as archive:
        if not 0 < archive.getinfo(candidate_name).file_size <= MAX_PACKAGE_BYTES:
            raise ValueError("Candidate exceeds the Startup lab verifier's package limit")
        candidate = archive.read(candidate_name)
    offer = {
        "schema": "openjibo.startup-ota-lab-offer.v1",
        "channel": "lab",
        "profile": "ssm-3.8.3-int-developer",
        "component": "openjibo-startup",
        "fromVersion": BASELINE,
        "toVersion": CANDIDATE,
        "sequence": sequence,
        "expiresAtMs": expires_at_ms,
        "sizeBytes": len(candidate),
        "sha256": sha256(candidate),
    }
    metadata = json_bytes(offer)
    receipt = {
        "schema": "openjibo.startup-ota-signing-request.v1",
        "sourceVerification": verification,
        "candidateFile": candidate_name,
        "candidateSha256": offer["sha256"],
        "unsignedOfferFile": "offer.json",
        "unsignedOfferSha256": sha256(metadata),
        "readyToDistribute": False,
    }
    output.mkdir(mode=0o700)
    receipt_bytes = json_bytes(receipt)
    for name, raw in ((candidate_name, candidate), ("offer.json", metadata),
                      ("signing-request.json", receipt_bytes)):
        with (output / name).open("xb") as member:
            member.write(raw)
    return {**receipt, "requestSha256": sha256(receipt_bytes)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path, help="New output ZIP, or an existing ZIP to verify")
    parser.add_argument("--verify-source", metavar="COMMIT",
                        help="Rebuild from the specified Git commit and verify an existing unsigned ZIP")
    operation = parser.add_mutually_exclusive_group()
    operation.add_argument("--prepare-offer", type=Path, metavar="DIRECTORY",
                           help="Export a verified lab candidate and exact unsigned offer to a new directory")
    operation.add_argument("--redistribution-review", type=Path, metavar="REVIEW",
                           help="Check a pinned redistribution review for the verified lab bundle")
    parser.add_argument("--redistribution-review-sha256", metavar="DIGEST",
                        help="Independently retained SHA-256 of the redistribution review")
    parser.add_argument("--sequence", type=int, help="Explicit lab sequence for --prepare-offer")
    parser.add_argument("--expires-at-ms", type=int, help="Explicit Unix expiry for --prepare-offer")
    args = parser.parse_args()
    if args.prepare_offer is not None:
        if args.verify_source is None or args.sequence is None or args.expires_at_ms is None:
            parser.error("--prepare-offer requires --verify-source, --sequence and --expires-at-ms")
    elif args.sequence is not None or args.expires_at_ms is not None:
        parser.error("--sequence and --expires-at-ms require --prepare-offer")
    if args.redistribution_review is not None:
        if args.verify_source is None or args.redistribution_review_sha256 is None:
            parser.error("--redistribution-review requires --verify-source and --redistribution-review-sha256")
    elif args.redistribution_review_sha256 is not None:
        parser.error("--redistribution-review-sha256 requires --redistribution-review")
    try:
        if args.verify_source is not None:
            bundle = args.bundle.read_bytes()
            verified = verify_source(ROOT, args.verify_source, bundle)
            result = verified
            if args.prepare_offer is not None:
                result = prepare_unsigned_offer(bundle, verified, args.prepare_offer, args.sequence, args.expires_at_ms)
            elif args.redistribution_review is not None:
                with args.redistribution_review.open("rb") as review:
                    raw = review.read(MAX_REVIEW_BYTES + 1)
                if len(raw) > MAX_REVIEW_BYTES:
                    raise ValueError("Redistribution review exceeds its size limit")
                result = verify_redistribution_review(raw, args.redistribution_review_sha256, verified)
            print(json.dumps(result, sort_keys=True))
            return
        bundle = build(ROOT)
        with args.bundle.open("xb") as output:
            output.write(bundle)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(2, f"OTA lab build failed: {error}\n")
    print(f"Unsigned offline bundle SHA-256 {sha256(bundle)}")


if __name__ == "__main__":
    main()
