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


if __name__ == "__main__":
    unittest.main()
