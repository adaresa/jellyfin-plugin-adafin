#!/usr/bin/env python3
"""Build the Adafin app for browsers and pack it into the plugin. Standard library only; needs git and Bun.

  web_app.py build          build the adafin-app commit web-app.json names, then pack it
  web_app.py pack FOLDER    pack a build made elsewhere (adafin-app: bun scripts/web-build.ts FOLDER)
"""

import argparse
import gzip
import json
import os
import subprocess
import tempfile
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TARGET = ROOT / "Jellyfin.Plugin.Adafin/Web/adafin-web-app.zip"
# Images, woff2 and media are compressed already.
COMPRESSIBLE = {".html", ".js", ".css", ".json", ".svg", ".ttf", ".wasm"}
# Expo's own list of its output.
LEFT_OUT = {"metadata.json"}


def pack(folder):
    if not (folder / "index.html").is_file():
        raise SystemExit(f"{folder} has no index.html")
    files = sorted(path for path in folder.rglob("*") if path.is_file())
    with zipfile.ZipFile(TARGET, "w", compression=zipfile.ZIP_STORED) as archive:
        for path in files:
            name = path.relative_to(folder).as_posix()
            if name in LEFT_OUT:
                continue
            content = path.read_bytes()
            if path.suffix in COMPRESSIBLE:
                name, content = name + ".gz", gzip.compress(content, 9, mtime=0)
            # A fixed date, so the same build packs to the same bytes.
            archive.writestr(zipfile.ZipInfo(name, (2020, 1, 1, 0, 0, 0)), content)
    print(f"{TARGET.relative_to(ROOT)}: {len(files)} files, {TARGET.stat().st_size / 1e6:.1f} MB")


def build():
    source = json.loads((ROOT / "web-app.json").read_text(encoding="utf-8"))
    with tempfile.TemporaryDirectory() as folder:
        # The app shows the commit it was built from. GitHub's variables name this repository's commit,
        # and an earlier build's cache in the usual temporary folder names an older one.
        environment = {name: value for name, value in os.environ.items() if not name.startswith("GITHUB_")}
        environment |= {"EXPO_PUBLIC_GIT_BRANCH": "main", "TMPDIR": folder}
        app, output = Path(folder) / "app", Path(folder) / "web"

        def run(*command):
            subprocess.run(command, cwd=app, env=environment, check=True)

        app.mkdir()
        run("git", "init", "--quiet")
        run("git", "fetch", "--quiet", "--depth=1", source["repository"], source["commit"])
        run("git", "checkout", "--quiet", "FETCH_HEAD")
        run("bun", "install", "--frozen-lockfile")
        run("bun", "scripts/web-build.ts", str(output))
        pack(output)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("build")
    commands.add_parser("pack").add_argument("folder", type=Path)
    arguments = parser.parse_args()
    if arguments.command == "pack":
        pack(arguments.folder)
    else:
        build()


if __name__ == "__main__":
    main()
