#!/usr/bin/env python3
"""Package the plugin and write its manifest entry. Standard library only.

  release.py package VERSION            build dist/adafin-VERSION.zip and print its MD5
  release.py manifest VERSION ZIP URL   add that zip to manifest.json (replacing the same version)
"""

import argparse
import datetime
import hashlib
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ElementTree
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "Jellyfin.Plugin.Adafin"
ASSEMBLY = "Jellyfin.Plugin.Adafin.dll"
MANIFEST = ROOT / "manifest.json"
REPOSITORY = "https://github.com/adaresa/jellyfin-plugin-adafin"
GUID = "07f9d51f-020f-4b90-84b3-8e575fec0bea"
NAME = "Adafin"
DESCRIPTION = "Server features for the Adafin app, each with its own switch: Home feeds, manhwa and comics from Books libraries, phone notifications, requests through Seerr and a Continue Watching rule."
VERSION_PATTERN = re.compile(r"^\d+\.\d+\.\d+\.\d+$")


def target_abi():
    props = ElementTree.parse(ROOT / "Directory.Build.props")
    return props.find(".//JellyfinAbi").text


def md5(path):
    with open(path, "rb") as source:
        return hashlib.file_digest(source, "md5").hexdigest()


def package(version, output):
    subprocess.run(["dotnet", "build", str(PROJECT), "-c", "Release", f"-p:Version={version}"], check=True)
    built = PROJECT / "bin/Release/net10.0" / ASSEMBLY
    # meta.json lets a manual install (unzipping into the plugins folder) load without a repository.
    meta = {
        "guid": GUID,
        "name": NAME,
        "description": DESCRIPTION,
        "overview": DESCRIPTION,
        "owner": "adaresa",
        "category": "General",
        "version": version,
        "targetAbi": target_abi(),
        "changelog": f"{REPOSITORY}/releases/tag/{version}",
        "timestamp": datetime.datetime.now(datetime.UTC).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "status": "Active",
        "autoUpdate": True,
        "assemblies": [ASSEMBLY],
    }
    output.mkdir(parents=True, exist_ok=True)
    artifact = output / f"adafin-{version}.zip"
    with zipfile.ZipFile(artifact, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.write(built, ASSEMBLY)
        archive.writestr("meta.json", json.dumps(meta, indent=2) + "\n")
    print(f"artifact={artifact}")
    print(f"md5={md5(artifact)}")


def manifest(version, artifact, url):
    repositories = json.loads(MANIFEST.read_text(encoding="utf-8"))
    plugin = next(entry for entry in repositories if entry["guid"] == GUID)
    # The catalog's text follows meta.json's, so neither drifts from DESCRIPTION.
    plugin["description"] = plugin["overview"] = DESCRIPTION
    abi = target_abi()
    checksum = md5(artifact)
    if any(v["version"] == version and v["targetAbi"] == abi and v["checksum"] == checksum for v in plugin["versions"]):
        print(f"manifest: {version} is already listed")
    else:
        entry = {
            "version": version,
            "changelog": f"See {REPOSITORY}/releases/tag/{version}",
            "targetAbi": abi,
            "sourceUrl": url,
            "checksum": checksum,
            "timestamp": datetime.datetime.now(datetime.UTC).strftime("%Y-%m-%dT%H:%M:%SZ"),
        }
        # A rerun replaces its own entry; newest first, as Jellyfin lists them.
        versions = [v for v in plugin["versions"] if not (v["version"] == version and v["targetAbi"] == abi)]
        plugin["versions"] = sorted([entry, *versions], key=lambda v: tuple(map(int, v["version"].split("."))), reverse=True)
        print(f"manifest: {version} -> {url}")
    MANIFEST.write_text(json.dumps(repositories, indent=2) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    pack = commands.add_parser("package")
    pack.add_argument("version")
    pack.add_argument("--output", type=Path, default=ROOT / "dist")
    entry = commands.add_parser("manifest")
    entry.add_argument("version")
    entry.add_argument("zip", type=Path)
    entry.add_argument("url")
    args = parser.parse_args()
    if not VERSION_PATTERN.match(args.version):
        sys.exit(f"version must look like 1.2.3.4, not {args.version!r}")
    if args.command == "package":
        package(args.version, args.output)
    else:
        manifest(args.version, args.zip, args.url)


if __name__ == "__main__":
    main()
