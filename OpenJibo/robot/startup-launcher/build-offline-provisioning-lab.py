#!/usr/bin/env python3
"""Rebuild the detached Ubuntu provisioning lab ZIP from reviewed sources."""
import argparse
import hashlib
import io
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


LAB = Path(__file__).resolve().parent
MEMBERS = {
    "LICENSE": LAB.parents[2] / "LICENSE",
    "OFFLINE-PROVISIONING.md": LAB / "OFFLINE-PROVISIONING.md",
    "offline_provisioning.py": LAB / "offline_provisioning.py",
    "test_offline_provisioning.py": LAB / "test_offline_provisioning.py",
}
MEMBERS.update({
    f"route-binding/{name}": LAB.parent / "route-binding" / name
    for name in ("README.md", "client.js", "websocket.js", "inputs.js", "check-routes.js", "session.js")
})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New ZIP in an existing directory")
    args = parser.parse_args()
    buffer = io.BytesIO()
    with ZipFile(buffer, "w") as archive:
        for name, source in MEMBERS.items():
            data = source.read_bytes().decode("utf-8").replace("\r\n", "\n").encode("utf-8")
            entry = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, ZIP_DEFLATED, compresslevel=6)
    payload = buffer.getvalue()
    with args.output.open("xb") as output:
        output.write(payload)
    print(hashlib.sha256(payload).hexdigest())


if __name__ == "__main__":
    main()
