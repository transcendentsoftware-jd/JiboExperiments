#!/usr/bin/env python3
"""Exercise the extracted Welcome preview in a disposable Chromium profile."""

import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


FIXTURE = Path(__file__).with_suffix(".js")
ASSETS = ("touch.css", "openjibo-hero.png", "wifi-setup.js", "wifi-form.js", "vm-preview.js")
RESULT = re.compile(r'<html\b[^>]*\bdata-welcome-test="([a-z0-9-]+)"')


def run(browser, preview):
    with tempfile.TemporaryDirectory(prefix="welcome-browser-") as directory:
        root = Path(directory)
        source = (preview / "index.html").read_text(encoding="utf-8")
        if source.count("</body>") != 1:
            raise ValueError("Unexpected preview document")
        shutil.copyfile(FIXTURE, root / FIXTURE.name)
        for name in ASSETS:
            shutil.copyfile(preview / name, root / name)
        for scenario in ("fresh", "restart"):
            page = root / f"{scenario}.html"
            script = f'<script src="{FIXTURE.name}" data-scenario="{scenario}"></script>'
            page.write_text(source.replace("</body>", f"{script}\n</body>"), encoding="utf-8")
            result = subprocess.run([
                browser, "--headless=new", "--dump-dom", "--virtual-time-budget=20000",
                "--window-size=1281,850", "--no-first-run", "--no-default-browser-check",
                "--disable-background-networking", "--disable-default-apps",
                "--host-resolver-rules=MAP * ~NOTFOUND",
                f"--user-data-dir={root / scenario}", page.as_uri(),
            ], capture_output=True, timeout=55)
            match = RESULT.search(result.stdout.decode("utf-8", errors="replace"))
            phase = match[1] if match else "no-browser-receipt"
            if result.returncode or phase != "passed":
                raise ValueError(f"{scenario} browser check stopped at {phase} (exit {result.returncode})")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--browser", required=True)
    parser.add_argument("--preview", type=Path, required=True)
    args = parser.parse_args()
    try:
        run(args.browser, args.preview)
    except (OSError, ValueError, subprocess.TimeoutExpired) as error:
        parser.exit(1, f"{error}\n")
    print(json.dumps({"packagedWelcomeBrowserFlowPassed": True,
                      "startupRecoveryRehearsalPassed": True, "input": "dom-events"}))


if __name__ == "__main__":
    main()
