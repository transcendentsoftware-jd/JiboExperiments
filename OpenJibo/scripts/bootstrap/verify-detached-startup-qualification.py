#!/usr/bin/env python3
"""Summarize detached Startup qualification from private, retained receipts."""

import argparse
import json
from pathlib import Path
import runpy


def read_object(path, tools, description):
    text = tools["read_receipt"](path, 8192, description)
    record = json.loads(text, object_pairs_hook=tools["unique_object"])
    tools["require"](type(record) is dict, f"Expected a {description} JSON object")
    return record


def verify(args):
    tools = runpy.run_path(str(Path(__file__).with_name("verify-startup-crash-receipt.py")))
    require = tools["require"]
    recovery = args.recovery_directory
    launch = read_object(recovery / "pre-recovery-identifiers.private.json", tools, "launch")
    gate = read_object(recovery / "gate.private.json", tools, "gate")
    rollback = read_object(recovery / "final-rollback.private.json", tools, "rollback")
    boot = tools["read_receipt"](recovery / "recovery-boot-id", 64, "Recovery boot ID").strip()
    require(gate.get("aliasRemoved") is True, "Expected the exact alias retirement receipt")
    result = tools["verify_cold_boot"](
        gate, rollback, launch.get("sequence"), launch.get("bootId"), launch.get("launchId"),
        boot, require_renderer_exit=True,
    )

    replay = read_object(args.replay_receipt, tools, "approval replay")
    for field in ("consumedApprovalRefused", "journalUnchanged", "outsideMaintenance",
                  "clockSimulatedInsideApprovalWindow"):
        require(replay.get(field) is True, f"Approval replay receipt must confirm {field}")
    require(replay.get("journalPhase") == "baseline" and
            type(replay.get("sequenceFloor")) is int and replay["sequenceFloor"] == result["sequence"],
            "Approval replay receipt does not preserve the baseline sequence")

    discovery = read_object(args.discovery_receipt, tools, "discovery")
    for field in ("ordinarySkillDiscoveredBefore", "fencedRegistryEmpty",
                  "ordinarySkillDiscoveredAfter", "ordinaryManifestUnchanged"):
        require(discovery.get(field) is True, f"Discovery receipt must confirm {field}")
    require(discovery.get("skillLaunched") is False, "Expected a discovery-only test")
    return {
        **result,
        "evidenceScope": "detached-separate-checks",
        "consumedApprovalRefusedOutsideMaintenance": True,
        "unrelatedSkillPreserved": True,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--recovery-directory", type=Path, required=True)
    parser.add_argument("--replay-receipt", type=Path, required=True)
    parser.add_argument("--discovery-receipt", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = verify(args)
    except (OSError, UnicodeError, json.JSONDecodeError, RecursionError):
        parser.exit(1, "Qualification refused. A private receipt is unreadable or invalid.\n")
    except ValueError as error:
        parser.exit(1, f"Qualification refused. {error}.\n")
    print(json.dumps(result))


if __name__ == "__main__":
    main()
