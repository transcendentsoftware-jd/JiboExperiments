#!/usr/bin/env python3
"""Collect an OTA preflight receipt over the previously verified study SSH connection."""

import argparse
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time


EXPECTED = {
    "mode": "int-developer",
    "ssmVersion": "3.8.3",
    "electronPackageVersion": "1.0.1",
    "waitingEntrySha256": "5dcad186368b4034ae18d7a1276a3170dc721dccb4e7eb914d22c7df15305888",
    "skillEntrySha256": "758343d9f4d44cf67e18557cce0c945c7fdd88b80360e263dfcde5ac8e7cb8fc",
    "writerHelperSha256": "cd598f9ac7cd925e90981e5aed1da46b26c0172bd77cfe1687d5757ca9046154",
    "writerHelperExecutable": "true",
    "registrationSlot": "absent",
}
NATIVE_FIELDS = {
    "nativeBootEntrySha256": r"(?:[a-f0-9]{64}|unverified)",
    "nativeBootEntryExecutable": r"(?:true|false)",
    "nativeManagerSha256": r"(?:[a-f0-9]{64}|unverified)",
    "nativeManagerLibrarySha256": r"(?:[a-f0-9]{64}|unverified)",
    "nativeDiscoveryConfigShapeRecognized": r"(?:true|false)",
    "mountNamespaceVisible": r"(?:true|false)",
    "mountToolsInPath": r"(?:true|false)",
}


def parse_snapshot(stdout, native_inventory=False):
    if len(stdout) > 4096:
        raise ValueError("Unexpected study output")
    snapshot = {}
    for line in stdout.decode("ascii").splitlines():
        name, sep, value = line.partition("=")
        if not sep or name in snapshot or not re.fullmatch(r"[a-zA-Z0-9.-]{1,80}", value):
            raise ValueError("Unexpected study output")
        snapshot[name] = value
    expected = set(EXPECTED) | {"scope", "deviceUtcEpoch", "writesPerformed"}
    if native_inventory:
        expected.update(NATIVE_FIELDS)
    if set(snapshot) != expected:
        raise ValueError("The study snapshot is incomplete")
    if (snapshot["scope"] != "study-observation" or snapshot["writesPerformed"] != "false" or
            not re.fullmatch(r"[0-9]{1,12}", snapshot["deviceUtcEpoch"])):
        raise ValueError("Unexpected study snapshot scope or clock")
    if native_inventory and any(
        not re.fullmatch(pattern, snapshot[name]) for name, pattern in NATIVE_FIELDS.items()
    ):
        raise ValueError("Unexpected native maintenance inventory")
    return snapshot


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("study_ssh_target", help="Previously verified study Jibo target, in user@host form")
    parser.add_argument("--known-hosts", type=Path, default=Path.home() / ".ssh" / "known_hosts")
    parser.add_argument("--native-inventory", action="store_true",
                        help="Also record native maintenance metadata for private review")
    args = parser.parse_args()
    if not re.fullmatch(r"[a-zA-Z_][a-zA-Z0-9_-]*@[a-zA-Z0-9][a-zA-Z0-9.:-]*", args.study_ssh_target):
        parser.error("Supply the verified study Jibo SSH target in user@host form.")

    try:
        known_hosts = args.known_hosts.expanduser().resolve(strict=True)
        if not known_hosts.is_file():
            raise ValueError("Expected the verified study Jibo known_hosts file")
        script = Path(__file__).with_name("study-startup-ota-preflight.sh").read_bytes().replace(b"\r\n", b"\n")
        command = ["ssh", "-F", "/dev/null", "-T", "-o", "StrictHostKeyChecking=yes",
                   "-o", "UpdateHostKeys=no", "-o", f"UserKnownHostsFile={known_hosts}",
                   "-o", "GlobalKnownHostsFile=/dev/null",
                   "-o", "ForwardAgent=no", "-o", "ClearAllForwardings=yes",
                   "-o", "ConnectTimeout=8", "--", args.study_ssh_target,
                   "sh -s -- --native-inventory" if args.native_inventory else "sh -s"]
        begin_monotonic = time.monotonic()
        before = time.time()
        outcome = subprocess.run(command, input=script, stdout=subprocess.PIPE, timeout=90, check=True)
        after = time.time()
        elapsed = time.monotonic() - begin_monotonic
        snapshot = parse_snapshot(outcome.stdout, args.native_inventory)
        comparisons = {key: snapshot[key] == expected for key, expected in EXPECTED.items()}
        device = int(snapshot["deviceUtcEpoch"])
        offset = None
        if after >= before and abs(after - before - elapsed) < 0.5:
            # The device clock has whole-second resolution. Authentication and
            # round-trip delay can widen the interval, so do not claim a match.
            offset = [device - after, device + 1 - before]
        receipt = {"snapshot": snapshot, "stockProfileChecks": comparisons,
                   "hostUtcBefore": before, "hostUtcAfter": after,
                   "possibleDeviceMinusHostSeconds": offset}
        with tempfile.NamedTemporaryFile(
            mode="w", encoding="utf-8", prefix="openjibo-study-ota-preflight.", suffix=".json",
            dir=Path.home(), delete=False
        ) as output:
            json.dump(receipt, output, indent=2)
            output.write("\n")
        print(f"Private preflight receipt: {output.name}")
        if args.native_inventory:
            print("Native inventory collected for review. Maintenance boot is still unqualified.")
        mismatches = [field for field, matched in comparisons.items() if not matched]
        if mismatches:
            parser.exit(1, "Fields to review: " + ", ".join(mismatches) + "\n")
        print("All reviewed stock profile fields matched. Review the clock interval before accepting an offer.")
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"Study preflight stopped: {error}\n")


if __name__ == "__main__":
    main()
