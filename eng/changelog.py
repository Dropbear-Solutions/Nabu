#!/usr/bin/env python3
"""OSS-06: release notes from Conventional Commits, and a check that every version number agrees.

Usage:
  python3 eng/changelog.py --version 0.2.0                 print the notes since the previous release tag
  python3 eng/changelog.py --version 0.2.0 --update CHANGELOG.md
                                                           put them at the top of CHANGELOG.md
  python3 eng/changelog.py --check-version 0.2.0           fail unless the code carries this version

Commits are read from git. Features, fixes and performance work are listed (with their scope, for example
"exports"); "!" after the type or a "BREAKING CHANGE:" footer lists the commit under breaking changes too. Other
types (docs, test, ci, build, chore, refactor, style) are left out of the notes.
"""
from __future__ import annotations

import argparse
import datetime
import json
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
SECTIONS = [("feat", "Features"), ("fix", "Fixes"), ("perf", "Performance")]
HEADER = re.compile(r"^(?P<type>[a-z]+)(?:\((?P<scope>[^)]+)\))?(?P<bang>!)?: (?P<subject>.+)$")
SEMVER = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")


def git(*args: str) -> str:
    return subprocess.run(["git", *args], cwd=ROOT, check=True, capture_output=True, text=True).stdout


def parse_version(text: str) -> tuple[int, int, int]:
    match = SEMVER.match(text)
    if not match:
        raise SystemExit(f"'{text}' is not a semantic version (MAJOR.MINOR.PATCH).")
    return tuple(int(part) for part in match.groups())  # type: ignore[return-value]


def previous_tag(version: str) -> str | None:
    """The highest release tag on this branch that is older than the version being released."""
    current = parse_version(version)
    tags = []
    for tag in git("tag", "--merged", "HEAD", "--list", "v*").split():
        if SEMVER.match(tag[1:]) and parse_version(tag[1:]) < current:
            tags.append(tag)
    return max(tags, key=lambda t: parse_version(t[1:]), default=None)


def commits(since: str | None) -> list[dict[str, str]]:
    log = git("log", "--no-merges", "--format=%H%x1f%s%x1f%b%x1e", *([f"{since}..HEAD"] if since else ["HEAD"]))
    entries = []
    for record in log.split("\x1e"):
        if not record.strip():
            continue
        sha, subject, body = (record.strip("\n").split("\x1f") + ["", ""])[:3]
        match = HEADER.match(subject.strip())
        if not match:
            continue
        entries.append({
            "sha": sha[:7],
            "type": match["type"],
            "scope": match["scope"] or "",
            "subject": match["subject"].strip(),
            "breaking": "yes" if match["bang"] or re.search(r"^BREAKING[ -]CHANGE:", body, re.MULTILINE) else "",
        })
    return list(reversed(entries))


def notes(version: str, date: str) -> str:
    since = previous_tag(version)
    entries = commits(since)
    lines = [f"## {version} ({date})", ""]
    breaking = [e for e in entries if e["breaking"]]
    if breaking:
        lines += ["### Breaking changes", ""] + [line(e) for e in breaking] + [""]
    for kind, title in SECTIONS:
        chosen = [e for e in entries if e["type"] == kind]
        if chosen:
            lines += [f"### {title}", ""] + [line(e) for e in chosen] + [""]
    if len(lines) == 2:
        lines += ["No user-facing changes.", ""]
    return "\n".join(lines)


def line(entry: dict[str, str]) -> str:
    scope = f"**{entry['scope']}:** " if entry["scope"] else ""
    return f"- {scope}{entry['subject']} ({entry['sha']})"


def update(path: pathlib.Path, section: str) -> None:
    text = path.read_text(encoding="utf-8") if path.exists() else "# Changelog\n"
    version = section.split("\n", 1)[0].split()[1]
    # Replace an earlier draft of the same version, then put the section above every older one.
    text = re.sub(rf"^## {re.escape(version)} .*?(?=^## |\Z)", "", text, flags=re.MULTILINE | re.DOTALL)
    first = re.search(r"^## ", text, re.MULTILINE)
    text = (text[: first.start()] + section + "\n" + text[first.start():]) if first else (text.rstrip("\n") + "\n\n" + section)
    path.write_text(text, encoding="utf-8")


def check_version(version: str) -> int:
    found = {
        "Directory.Build.props (VersionPrefix)": re.search(r"<VersionPrefix>([^<]+)</VersionPrefix>", (ROOT / "Directory.Build.props").read_text()).group(1),
        "src/extension/package.json (version)": json.loads((ROOT / "src/extension/package.json").read_text())["version"],
    }
    for i, value in enumerate(re.findall(r"^ARG VERSION=(.+)$", (ROOT / "deploy/Dockerfile").read_text(), re.MULTILINE)):
        found[f"deploy/Dockerfile (ARG VERSION, stage {i + 1})"] = value.strip()
    wrong = {place: value for place, value in found.items() if value != version}
    for place, value in wrong.items():
        print(f"::error::{place} is {value}, but the release is {version}.")
    if not wrong:
        print(f"Every version number is {version}.")
    return 1 if wrong else 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--version", help="the version being released, e.g. 0.2.0")
    parser.add_argument("--date", default=datetime.date.today().isoformat())
    parser.add_argument("--update", type=pathlib.Path, help="the changelog file to update instead of printing")
    parser.add_argument("--check-version", dest="check", help="fail unless the code carries this version")
    args = parser.parse_args()
    if args.check:
        parse_version(args.check)
        return check_version(args.check)
    if not args.version:
        parser.error("--version is required")
    parse_version(args.version)
    section = notes(args.version, args.date)
    if args.update:
        update(args.update, section)
    else:
        sys.stdout.write(section)
    return 0


if __name__ == "__main__":
    sys.exit(main())
