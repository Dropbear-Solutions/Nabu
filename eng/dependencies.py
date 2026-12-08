#!/usr/bin/env python3
"""NFR-12 (ADR 0072): what Nabu is made of, and whether any of it has a known vulnerability.

    python3 eng/dependencies.py check            # exit 1 when a dependency has a published advisory
    python3 eng/dependencies.py web-sbom OUT     # a CycloneDX SBOM of the libraries served from wwwroot/lib

`check` looks at every kind of dependency Nabu has:

- NuGet packages of every project, transitive ones included (`dotnet list package --vulnerable`);
- the browser extension's npm packages (`npm audit`; run `npm ci` in src/extension first);
- the front-end libraries LibMan copies into wwwroot/lib (libman.json), which no package manager audits, by asking
  OSV (https://osv.dev), the open database GitHub's advisories also feed, about each name and version.

Only names and versions of open-source packages are sent, from CI, never from a Nabu server. `web-sbom` writes the
libman libraries as CycloneDX components with their npm package URLs; the server's and the extension's SBOMs come from
the CycloneDX tools (see release.yml).

An advisory checked and found not to affect Nabu goes into eng/accepted-advisories.json with the reason and a date to
look again; it is then reported but does not fail the check, until that date passes. An accepted advisory that no
longer applies fails the check too, so the list is kept true.
"""

from __future__ import annotations

import argparse
import dataclasses
import datetime
import json
import pathlib
import subprocess
import sys
import urllib.parse
import urllib.request
import uuid

ROOT = pathlib.Path(__file__).resolve().parent.parent
LIBMAN = ROOT / "src" / "Nabu.Web" / "libman.json"
EXTENSION = ROOT / "src" / "extension"
OSV_BATCH = "https://api.osv.dev/v1/querybatch"
NPM_REGISTRY = "https://registry.npmjs.org"
ACCEPTED = ROOT / "eng" / "accepted-advisories.json"


@dataclasses.dataclass(frozen=True)
class Finding:
    """A dependency with a published advisory: the advisory's ID (GHSA-…) and a line saying where."""

    advisory: str
    text: str


def advisory_id(url: str) -> str:
    """The advisory's ID from its address (https://github.com/advisories/GHSA-…), else the address."""
    return url.rstrip("/").rsplit("/", 1)[-1] if url else "unknown"


def web_libraries(libman: pathlib.Path = LIBMAN) -> list[tuple[str, str]]:
    """The (name, version) of each library in libman.json; every one comes from npm (jsdelivr or unpkg)."""
    document = json.loads(libman.read_text(encoding="utf-8"))
    libraries = []
    for entry in document["libraries"]:
        spec = entry["library"]
        name, _, version = spec.rpartition("@")
        if not name or not version:
            raise ValueError(f"{libman.name}: '{spec}' has no version")
        libraries.append((name, version))
    return libraries


def purl(name: str, version: str) -> str:
    """The npm package URL of a library: pkg:npm/%40microsoft/signalr@10.0.11 for a scoped name."""
    if name.startswith("@"):
        scope, _, package = name.partition("/")
        return f"pkg:npm/{urllib.parse.quote(scope)}/{package}@{version}"
    return f"pkg:npm/{name}@{version}"


def _post_json(url: str, body: object) -> dict:
    request = urllib.request.Request(url, data=json.dumps(body).encode(), headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.load(response)


def _get_json(url: str) -> dict:
    with urllib.request.urlopen(url, timeout=60) as response:
        return json.load(response)


def osv_findings(libraries: list[tuple[str, str]], post=_post_json) -> list[Finding]:
    """One finding per advisory OSV knows for a library at its version."""
    queries = [{"package": {"ecosystem": "npm", "name": name}, "version": version} for name, version in libraries]
    results = post(OSV_BATCH, {"queries": queries}).get("results", [])
    findings = []
    for (name, version), result in zip(libraries, results):
        for vuln in result.get("vulns", []):
            findings.append(Finding(vuln["id"], f"wwwroot/lib {name} {version}: https://osv.dev/vulnerability/{vuln['id']}"))
    return findings


def nuget_findings(run=subprocess.run) -> list[Finding]:
    """One finding per vulnerable NuGet package and advisory, from `dotnet list package --vulnerable --include-transitive`."""
    result = run(
        ["dotnet", "list", str(ROOT / "Nabu.sln"), "package", "--vulnerable", "--include-transitive", "--format", "json", "--output-version", "1"],
        capture_output=True, text=True, check=False)
    if result.returncode != 0:
        raise RuntimeError(f"dotnet list package failed:\n{result.stdout}\n{result.stderr}")
    findings = []
    for project in json.loads(result.stdout).get("projects", []):
        for framework in project.get("frameworks", []):
            for package in framework.get("topLevelPackages", []) + framework.get("transitivePackages", []):
                for vuln in package.get("vulnerabilities", []):
                    url = vuln.get("advisoryurl", "")
                    findings.append(Finding(
                        advisory_id(url),
                        f"NuGet {package['id']} {package.get('resolvedVersion', '?')} ({vuln.get('severity', '?')}): {url}"))
    return sorted(set(findings), key=lambda f: f.text)


def npm_findings(run=subprocess.run) -> list[Finding]:
    """One finding per advisory of the extension's packages, from `npm audit --json`."""
    result = run(["npm", "audit", "--json"], cwd=EXTENSION, capture_output=True, text=True, check=False)
    try:
        report = json.loads(result.stdout or "{}")
    except json.JSONDecodeError as error:
        raise RuntimeError(f"npm audit gave no report:\n{result.stdout}\n{result.stderr}") from error
    if "error" in report:
        raise RuntimeError(f"npm audit failed: {report['error']}")
    findings = []
    for name, vuln in sorted(report.get("vulnerabilities", {}).items()):
        # "via" names advisories, or the packages through which this one is affected (reported under their own name).
        for via in vuln.get("via", []):
            if isinstance(via, dict):
                url = via.get("url", "")
                findings.append(Finding(advisory_id(url), f"npm {name} {vuln.get('range', '')} ({vuln.get('severity', '?')}): {url}"))
    return findings


def judge(findings: list[Finding], accepted: dict[str, dict], today: datetime.date) -> tuple[list[str], list[str]]:
    """What fails the check, and what was accepted: each finding not accepted, each acceptance past its review date,
    and each accepted advisory that no longer applies."""
    failures, notes = [], []
    found = {f.advisory for f in findings}
    for finding in findings:
        entry = accepted.get(finding.advisory)
        if entry is None:
            failures.append(finding.text)
        elif datetime.date.fromisoformat(entry["review"]) < today:
            failures.append(f"{finding.text} (accepted until {entry['review']}: review it again)")
        else:
            notes.append(f"{finding.text} (accepted until {entry['review']}: {entry['reason']})")
    for advisory in sorted(set(accepted) - found):
        failures.append(f"{advisory} is in {ACCEPTED.name} but no dependency has it any more: remove it")
    return failures, notes


def web_sbom(libraries: list[tuple[str, str]], version: str, licences: dict[str, str | None]) -> dict:
    """A CycloneDX 1.6 document for the libraries in wwwroot/lib."""
    components = []
    for name, library_version in libraries:
        component = {
            "type": "library",
            "bom-ref": purl(name, library_version),
            "name": name,
            "version": library_version,
            "purl": purl(name, library_version),
        }
        if licence := licences.get(f"{name}@{library_version}"):
            component["licenses"] = [{"license": {"id": licence}}]
        components.append(component)
    return {
        "bomFormat": "CycloneDX",
        "specVersion": "1.6",
        "serialNumber": f"urn:uuid:{uuid.uuid4()}",
        "version": 1,
        "metadata": {
            "timestamp": datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z"),
            "component": {"type": "application", "name": "Nabu web libraries", "version": version},
        },
        "components": components,
    }


def npm_licence(name: str, version: str, get=_get_json) -> str | None:
    """The SPDX licence the npm registry gives for a package version, if it gives one."""
    try:
        licence = get(f"{NPM_REGISTRY}/{urllib.parse.quote(name, safe='@')}/{version}").get("license")
    except OSError:
        return None
    return licence if isinstance(licence, str) else None


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check", help="fail when a dependency has a known vulnerability")
    sbom = commands.add_parser("web-sbom", help="write a CycloneDX SBOM of the libraries in wwwroot/lib")
    sbom.add_argument("output", type=pathlib.Path)
    sbom.add_argument("--version", default="0.0.0", help="Nabu's version, for the SBOM's metadata")
    args = parser.parse_args(argv)

    if args.command == "web-sbom":
        libraries = web_libraries()
        licences = {f"{name}@{version}": npm_licence(name, version) for name, version in libraries}
        args.output.write_text(json.dumps(web_sbom(libraries, args.version, licences), indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {len(libraries)} libraries to {args.output}")
        return 0

    accepted = {k: v for k, v in json.loads(ACCEPTED.read_text(encoding="utf-8")).items() if not k.startswith("_")}
    findings = osv_findings(web_libraries()) + nuget_findings() + npm_findings()
    failures, notes = judge(findings, accepted, datetime.date.today())
    for note in notes:
        print("Accepted: " + note)
    for failure in failures:
        print("FAIL: " + failure)
    print(f"{len(findings)} advisor{'y' if len(findings) == 1 else 'ies'} found, {len(notes)} accepted, {len(failures)} to deal with.")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
