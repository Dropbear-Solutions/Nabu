"""Tests of eng/dependencies.py (NFR-12, ADR 0072). Run with: python3 -m unittest discover -s eng -p 'test_*.py'"""

import datetime
import json
import pathlib
import subprocess
import tempfile
import unittest

import dependencies as d

TODAY = datetime.date(2026, 12, 8)


def completed(stdout: str, returncode: int = 0) -> subprocess.CompletedProcess:
    return subprocess.CompletedProcess(args=[], returncode=returncode, stdout=stdout, stderr="")


class WebLibrariesTests(unittest.TestCase):
    def test_libman_libraries_are_read_with_their_versions_scoped_names_included(self):
        with tempfile.TemporaryDirectory() as folder:
            libman = pathlib.Path(folder) / "libman.json"
            libman.write_text(json.dumps({"libraries": [{"library": "jquery@3.7.1"}, {"library": "@microsoft/signalr@10.0.11"}]}))
            self.assertEqual(d.web_libraries(libman), [("jquery", "3.7.1"), ("@microsoft/signalr", "10.0.11")])

    def test_a_library_without_a_version_is_refused(self):
        with tempfile.TemporaryDirectory() as folder:
            libman = pathlib.Path(folder) / "libman.json"
            libman.write_text(json.dumps({"libraries": [{"library": "jquery"}]}))
            with self.assertRaises(ValueError):
                d.web_libraries(libman)

    def test_package_urls_encode_the_scope(self):
        self.assertEqual(d.purl("jquery", "3.7.1"), "pkg:npm/jquery@3.7.1")
        self.assertEqual(d.purl("@microsoft/signalr", "10.0.11"), "pkg:npm/%40microsoft/signalr@10.0.11")


class FindingTests(unittest.TestCase):
    def test_osv_answers_become_findings_per_library_and_advisory(self):
        sent = {}

        def post(url, body):
            sent["url"], sent["body"] = url, body
            return {"results": [{}, {"vulns": [{"id": "GHSA-aaaa"}, {"id": "GHSA-bbbb"}]}]}

        findings = d.osv_findings([("jquery", "3.7.1"), ("fabric", "6.9.1")], post)
        self.assertEqual(sent["url"], d.OSV_BATCH)
        self.assertEqual(sent["body"]["queries"][1], {"package": {"ecosystem": "npm", "name": "fabric"}, "version": "6.9.1"})
        self.assertEqual([f.advisory for f in findings], ["GHSA-aaaa", "GHSA-bbbb"])
        self.assertIn("fabric 6.9.1", findings[0].text)

    def test_nuget_report_lists_top_level_and_transitive_packages_once(self):
        report = {"projects": [
            {"path": "/r/src/A.csproj", "frameworks": [{"topLevelPackages": [{"id": "Foo", "resolvedVersion": "1.0.0", "vulnerabilities": [{"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-cccc"}]}], "transitivePackages": []}]},
            {"path": "/r/src/B.csproj", "frameworks": [{"topLevelPackages": [], "transitivePackages": [{"id": "Foo", "resolvedVersion": "1.0.0", "vulnerabilities": [{"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-cccc"}]}]}]},
            {"path": "/r/src/C.csproj", "frameworks": [{"topLevelPackages": [{"id": "Bar", "resolvedVersion": "2.0.0"}]}]},
        ]}
        findings = d.nuget_findings(lambda *a, **k: completed(json.dumps(report)))
        self.assertEqual([(f.advisory, f.text) for f in findings], [("GHSA-cccc", "NuGet Foo 1.0.0 (High): https://github.com/advisories/GHSA-cccc")])

    def test_a_failing_dotnet_list_is_an_error_not_a_pass(self):
        with self.assertRaises(RuntimeError):
            d.nuget_findings(lambda *a, **k: completed("", returncode=1))

    # NFR-12 (ADR 0072, amended 2026-12-10): the desktop recorder's solution is checked as Nabu.sln is.
    def test_every_solution_is_checked_the_desktop_recorders_too(self):
        self.assertIn(d.ROOT / "desktop" / "Nabu.Recorder.sln", d.SOLUTIONS)
        self.assertTrue(all(solution.exists() for solution in d.SOLUTIONS), "a solution listed is in the repository")
        asked = []
        reports = {
            "Nabu.sln": {"projects": [{"path": "/r/src/A.csproj", "frameworks": [{"topLevelPackages": [{"id": "Foo", "resolvedVersion": "1.0.0", "vulnerabilities": [{"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-cccc"}]}]}]}]},
            "Nabu.Recorder.sln": {"projects": [
                {"path": "/r/desktop/src/App.csproj", "frameworks": [{"topLevelPackages": [], "transitivePackages": [{"id": "Bar", "resolvedVersion": "2.0.0", "vulnerabilities": [{"severity": "Moderate", "advisoryurl": "https://github.com/advisories/GHSA-eeee"}]}]}]},
                {"path": "/r/desktop/src/Core.csproj", "frameworks": [{"topLevelPackages": [{"id": "Foo", "resolvedVersion": "1.0.0", "vulnerabilities": [{"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-cccc"}]}]}]},
            ]},
        }

        def run(command, **kwargs):
            asked.append(pathlib.Path(command[2]).name)
            return completed(json.dumps(reports[asked[-1]]))

        findings = d.nuget_findings(run, d.SOLUTIONS)
        self.assertEqual(asked, ["Nabu.sln", "Nabu.Recorder.sln"])
        self.assertEqual([f.advisory for f in findings], ["GHSA-eeee", "GHSA-cccc"], "the desktop's own advisory, and one shared, once")

    def test_a_desktop_solution_that_cannot_be_listed_fails_the_check(self):
        answers = iter([completed(json.dumps({"projects": []})), completed("", returncode=1)])
        with self.assertRaisesRegex(RuntimeError, "Nabu.Recorder.sln"):
            d.nuget_findings(lambda *a, **k: next(answers), d.SOLUTIONS)

    def test_npm_audit_advisories_are_findings_and_packages_affected_through_others_are_not_repeated(self):
        report = {"vulnerabilities": {
            "vite": {"severity": "moderate", "range": "<5.4.1", "via": [{"url": "https://github.com/advisories/GHSA-dddd"}]},
            "vitest": {"severity": "moderate", "range": "<2", "via": ["vite"]},
        }}
        findings = d.npm_findings(lambda *a, **k: completed(json.dumps(report), returncode=1))
        self.assertEqual([f.advisory for f in findings], ["GHSA-dddd"])

    def test_an_npm_audit_error_is_an_error_not_a_pass(self):
        with self.assertRaises(RuntimeError):
            d.npm_findings(lambda *a, **k: completed(json.dumps({"error": {"code": "ENOLOCK"}}), returncode=1))


class JudgeTests(unittest.TestCase):
    finding = d.Finding("GHSA-aaaa", "wwwroot/lib fabric 6.9.1")

    def test_an_advisory_nobody_looked_at_fails(self):
        failures, notes = d.judge([self.finding], {}, TODAY)
        self.assertEqual((failures, notes), (["wwwroot/lib fabric 6.9.1"], []))

    def test_an_accepted_advisory_is_reported_until_its_review_date(self):
        accepted = {"GHSA-aaaa": {"reason": "not called", "review": "2027-03-01"}}
        failures, notes = d.judge([self.finding], accepted, TODAY)
        self.assertEqual(failures, [])
        self.assertIn("not called", notes[0])

        failures, _ = d.judge([self.finding], accepted, datetime.date(2027, 3, 2))
        self.assertIn("review it again", failures[0])

    def test_an_accepted_advisory_that_no_longer_applies_fails_so_the_list_stays_true(self):
        failures, _ = d.judge([], {"GHSA-aaaa": {"reason": "x", "review": "2027-03-01"}}, TODAY)
        self.assertIn("remove it", failures[0])

    def test_the_accepted_list_in_the_repository_is_valid(self):
        accepted = json.loads(d.ACCEPTED.read_text(encoding="utf-8"))
        for advisory, entry in accepted.items():
            if advisory.startswith("_"):
                continue
            self.assertTrue(entry["reason"].strip(), advisory)
            datetime.date.fromisoformat(entry["review"])


class SbomTests(unittest.TestCase):
    def test_the_web_sbom_is_cyclonedx_with_package_urls_and_known_licences(self):
        sbom = d.web_sbom([("jquery", "3.7.1"), ("@microsoft/signalr", "10.0.11")], "1.0.0", {"jquery@3.7.1": "MIT"})
        self.assertEqual((sbom["bomFormat"], sbom["specVersion"], sbom["metadata"]["component"]["version"]), ("CycloneDX", "1.6", "1.0.0"))
        self.assertEqual(sbom["components"][0]["licenses"], [{"license": {"id": "MIT"}}])
        self.assertNotIn("licenses", sbom["components"][1])
        self.assertEqual(sbom["components"][1]["purl"], "pkg:npm/%40microsoft/signalr@10.0.11")


# The shape of BuildKit's SBOM attestation (Syft 1.57, SPDX 2.3), cut down to three packages and the scanned folder.
SPDX = {
    "spdxVersion": "SPDX-2.3",
    "creationInfo": {"created": "2026-12-09T22:42:38Z", "creators": ["Organization: Anchore, Inc", "Tool: syft-v1.57.2"]},
    "packages": [
        {"SPDXID": "SPDXRef-DocumentRoot-Directory-.", "name": ".", "primaryPackagePurpose": "FILE"},
        {
            "SPDXID": "SPDXRef-Package-deb-apt-d2d87a1cf31f610d",
            "name": "apt",
            "versionInfo": "2.8.4ubuntu0.1",
            "licenseDeclared": "BSD-3-Clause AND GPL-2.0-only",
            "externalRefs": [
                {"referenceCategory": "SECURITY", "referenceType": "cpe23Type", "referenceLocator": "cpe:2.3:a:apt:apt:2.8.4ubuntu0.1:*:*:*:*:*:*:*"},
                {"referenceCategory": "PACKAGE-MANAGER", "referenceType": "purl", "referenceLocator": "pkg:deb/ubuntu/apt@2.8.4ubuntu0.1?arch=amd64&distro=ubuntu-24.04"},
            ],
        },
        {
            "SPDXID": "SPDXRef-Package-dotnet-Microsoft.NETCore.App.Runtime.linux-x64-eea2a9d65e3dab8a",
            "name": "Microsoft.NETCore.App.Runtime.linux-x64",
            "versionInfo": "10.0.16",
            "licenseDeclared": "NOASSERTION",
            "externalRefs": [{"referenceCategory": "PACKAGE-MANAGER", "referenceType": "purl", "referenceLocator": "pkg:nuget/Microsoft.NETCore.App.Runtime.linux-x64@10.0.16"}],
        },
        {"SPDXID": "SPDXRef-Package-binary-tesseract-1", "name": "tesseract", "versionInfo": "5.3.4"},
    ],
}


class ImageSbomTests(unittest.TestCase):
    def test_the_attestation_is_found_however_buildx_prints_it(self):
        for printed in (SPDX, {"SPDX": SPDX}, {"predicateType": "https://spdx.dev/Document", "predicate": SPDX}, {"linux/amd64": {"SPDX": SPDX}}):
            self.assertIs(d.spdx_document(printed), SPDX)
        with self.assertRaises(ValueError):
            d.spdx_document({})

    def test_every_package_becomes_a_cyclonedx_component_with_its_purl_cpe_and_licence(self):
        sbom = d.image_sbom(SPDX, "ghcr.io/benringrose/nabu", "1.0.0")
        self.assertEqual((sbom["bomFormat"], sbom["specVersion"]), ("CycloneDX", "1.6"))
        self.assertEqual(sbom["metadata"]["component"], {"type": "container", "bom-ref": "ghcr.io/benringrose/nabu:1.0.0", "name": "ghcr.io/benringrose/nabu", "version": "1.0.0"})
        self.assertIn({"type": "application", "name": "syft", "version": "1.57.2"}, sbom["metadata"]["tools"]["components"])
        apt, runtime, tesseract = sbom["components"]
        self.assertEqual(apt["purl"], "pkg:deb/ubuntu/apt@2.8.4ubuntu0.1?arch=amd64&distro=ubuntu-24.04")
        self.assertEqual(apt["bom-ref"], apt["purl"])
        self.assertEqual(apt["cpe"], "cpe:2.3:a:apt:apt:2.8.4ubuntu0.1:*:*:*:*:*:*:*")
        self.assertEqual(apt["licenses"], [{"expression": "BSD-3-Clause AND GPL-2.0-only"}])
        self.assertEqual((runtime["name"], runtime["version"]), ("Microsoft.NETCore.App.Runtime.linux-x64", "10.0.16"))
        self.assertNotIn("licenses", runtime, "NOASSERTION is no licence")
        self.assertEqual(tesseract["bom-ref"], "SPDXRef-Package-binary-tesseract-1", "without a purl, the SPDX ID keeps it unique")

    def test_the_command_writes_the_file_and_refuses_an_empty_sbom(self):
        with tempfile.TemporaryDirectory() as folder:
            source, target = pathlib.Path(folder) / "image.json", pathlib.Path(folder) / "image.cdx.json"
            source.write_text(json.dumps({"SPDX": SPDX}))
            self.assertEqual(d.main(["image-sbom", str(source), str(target), "--version", "1.0.0"]), 0)
            self.assertEqual(len(json.loads(target.read_text())["components"]), 3)
            source.write_text(json.dumps({"SPDX": {"spdxVersion": "SPDX-2.3", "packages": []}}))
            self.assertEqual(d.main(["image-sbom", str(source), str(target)]), 1)


if __name__ == "__main__":
    unittest.main()
