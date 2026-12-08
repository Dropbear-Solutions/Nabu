#!/usr/bin/env python3
"""OSS-08: whether the browser extension's packages are ready for the Chrome Web Store, Microsoft Edge Add-ons and
Firefox Add-ons (addons.mozilla.org).

    python3 eng/stores.py check src/extension/dist [--version 1.0.0]

`check` opens each package (nabu-extension-{chrome,edge,firefox}-VERSION.zip) and fails when a store would refuse it,
or when its reviewers would ask something docs/extension-stores.md does not answer:

- manifest.json at the root, manifest version 3, a version of one to four whole numbers (the release tag's, when
  given);
- the name and description, read from _locales when they are messages, within Chrome's limits (75 and 132
  characters), and a default_locale whose messages file exists;
- icons of 16, 32, 48 and 128 pixels, each a PNG file of that size;
- nothing a store refuses: no "key", no "update_url", no script from another site in the content security policy or
  in a page;
- for Firefox: an add-on ID, a minimum version, and the data it declares it collects (required of new add-ons);
- every permission and host permission explained in docs/extension-stores.md.

Nothing is sent anywhere.
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import re
import struct
import sys
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
STORE_DOC = ROOT / "docs" / "extension-stores.md"
BROWSERS = ("chrome", "edge", "firefox")
ICON_SIZES = (16, 32, 48, 128)
MAX_NAME = 75
MAX_DESCRIPTION = 132
VERSION = re.compile(r"^(0|[1-9]\d{0,4})(\.(0|[1-9]\d{0,4})){0,3}$")
MESSAGE = re.compile(r"^__MSG_(\w+)__$")
REMOTE_SCRIPT = re.compile(r"<script[^>]+src\s*=\s*[\"']?(https?:)?//", re.IGNORECASE)
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def packages(dist: pathlib.Path) -> dict[str, pathlib.Path]:
    """The newest package of each browser in dist, by name."""
    found: dict[str, pathlib.Path] = {}
    for browser in BROWSERS:
        candidates = sorted(dist.glob(f"nabu-extension-{browser}-*.zip"))
        if candidates:
            found[browser] = candidates[-1]
    return found


def documented_permissions(doc: pathlib.Path = STORE_DOC) -> set[str]:
    """The permissions docs/extension-stores.md explains: the first column of its permissions table, in backticks."""
    if not doc.exists():
        return set()
    names: set[str] = set()
    for line in doc.read_text(encoding="utf-8").splitlines():
        match = re.match(r"^\|\s*`([^`]+)`\s*\|", line)
        if match:
            names.add(match.group(1))
    return names


def png_size(data: bytes) -> tuple[int, int] | None:
    """Width and height from a PNG's IHDR chunk, or None when it is not a PNG."""
    if len(data) < 24 or not data.startswith(PNG_SIGNATURE) or data[12:16] != b"IHDR":
        return None
    return struct.unpack(">II", data[16:24])


def resolve(value: str, messages: dict) -> str | None:
    """A manifest string, with __MSG_name__ looked up in the default locale's messages."""
    match = MESSAGE.match(value or "")
    if not match:
        return value
    entry = next((v for k, v in messages.items() if k.lower() == match.group(1).lower()), None)
    return entry.get("message") if isinstance(entry, dict) else None


def check_package(browser: str, path: pathlib.Path, version: str | None, explained: set[str]) -> list[str]:
    """What would stop a store taking this package; empty when nothing would."""
    problems: list[str] = []

    def problem(text: str) -> None:
        problems.append(f"{path.name}: {text}")

    with zipfile.ZipFile(path) as archive:
        names = set(archive.namelist())
        if "manifest.json" not in names:
            problem("there is no manifest.json at the root of the package")
            return problems

        manifest = json.loads(archive.read("manifest.json"))
        if manifest.get("manifest_version") != 3:
            problem("the manifest is not version 3")

        found_version = str(manifest.get("version", ""))
        if not VERSION.match(found_version):
            problem(f"version {found_version!r} is not one to four whole numbers")
        elif version is not None and found_version != version:
            problem(f"version {found_version} is not the release's ({version})")

        messages: dict = {}
        locale = manifest.get("default_locale")
        if locale:
            messages_path = f"_locales/{locale}/messages.json"
            if messages_path not in names:
                problem(f"default_locale is {locale!r} but {messages_path} is missing")
            else:
                messages = json.loads(archive.read(messages_path))

        for field, limit in (("name", MAX_NAME), ("description", MAX_DESCRIPTION)):
            text = resolve(manifest.get(field, ""), messages)
            if not text:
                problem(f"the {field} is missing (or its message is not in the default locale)")
            elif len(text) > limit:
                problem(f"the {field} has {len(text)} characters; stores allow {limit}")

        icons = manifest.get("icons", {})
        for size in ICON_SIZES:
            icon = icons.get(str(size))
            if not icon:
                problem(f"there is no {size}-pixel icon")
            elif icon not in names:
                problem(f"the {size}-pixel icon {icon} is not in the package")
            elif png_size(archive.read(icon)) != (size, size):
                problem(f"the {size}-pixel icon {icon} is not a {size}x{size} PNG")

        for field in ("key", "update_url"):
            if field in manifest:
                problem(f"the manifest has {field!r}, which store packages must not have")

        policy = manifest.get("content_security_policy", {})
        policies = policy.values() if isinstance(policy, dict) else [policy]
        if any(re.search(r"script-src[^;]*(https?:|\*)", p or "") for p in policies):
            problem("the content security policy lets scripts load from other sites")

        for name in names:
            if name.endswith(".html") and REMOTE_SCRIPT.search(archive.read(name).decode("utf-8", errors="replace")):
                problem(f"{name} loads a script from another site")

        if browser == "firefox":
            gecko = manifest.get("browser_specific_settings", {}).get("gecko", {})
            if not gecko.get("id"):
                problem("Firefox needs an add-on ID (browser_specific_settings.gecko.id)")
            if not gecko.get("strict_min_version"):
                problem("Firefox needs a minimum version (browser_specific_settings.gecko.strict_min_version)")
            if not gecko.get("data_collection_permissions", {}).get("required"):
                problem("Firefox needs the data the add-on collects (browser_specific_settings.gecko.data_collection_permissions)")

        asked = [*manifest.get("permissions", []), *manifest.get("host_permissions", []), *manifest.get("optional_host_permissions", [])]
        for permission in asked:
            if permission not in explained:
                problem(f"permission {permission!r} is not explained in docs/extension-stores.md")

    return problems


def check(dist: pathlib.Path, version: str | None, doc: pathlib.Path = STORE_DOC) -> list[str]:
    found = packages(dist)
    problems = [f"no {browser} package in {dist}" for browser in BROWSERS if browser not in found]
    explained = documented_permissions(doc)
    for browser, path in found.items():
        problems.extend(check_package(browser, path, version, explained))
    return problems


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    commands = parser.add_subparsers(dest="command", required=True)
    check_command = commands.add_parser("check", help="check the packages in a folder")
    check_command.add_argument("dist", type=pathlib.Path)
    check_command.add_argument("--version", help="the version every package must have (the release tag without v)")
    arguments = parser.parse_args(argv)

    problems = check(arguments.dist, arguments.version)
    for problem in problems:
        print(f"::error::{problem}" if "GITHUB_ACTIONS" in os.environ else problem)
    if not problems:
        print(f"The {', '.join(BROWSERS)} packages in {arguments.dist} are ready for their stores.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
