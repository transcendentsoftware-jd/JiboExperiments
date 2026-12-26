#!/usr/bin/env python3
"""Build the offline Welcome 0.2.10 RC1 VM preview from public source."""

import argparse
from hashlib import sha256
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


SOURCE = Path(__file__).resolve().parent
TEXT_FILES = (
    "README.md", "index.html", "touch.css", "vm-preview.js", "wifi-form.js", "wifi-setup.js",
)


def build(output):
    files = {
        name: (SOURCE / name).read_bytes().replace(b"\r\n", b"\n")
        for name in TEXT_FILES
    }
    files["openjibo-hero.png"] = (SOURCE.parent / "openjibo-startup" / "openjibo-hero.png").read_bytes()
    files["SHA256SUMS"] = "".join(
        f"{sha256(data).hexdigest()}  {name}\n" for name, data in sorted(files.items())
    ).encode("ascii")

    with ZipFile(output, "x") as archive:
        for name, data in sorted(files.items()):
            entry = ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED, compresslevel=6)

    return sha256(output.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="Path to a new ZIP file")
    args = parser.parse_args()
    try:
        digest = build(args.output)
    except OSError as error:
        parser.exit(1, f"Cannot build preview: {error.strerror}\n")
    print(f"{digest}  {args.output.name}")


if __name__ == "__main__":
    main()
