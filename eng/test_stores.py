"""Tests of eng/stores.py (OSS-08). Run with: python3 -m unittest discover -s eng -p 'test_*.py'"""

import json
import pathlib
import struct
import tempfile
import unittest
import zipfile
import zlib

import stores as s

PERMISSIONS = ["activeTab", "storage"]
HOSTS = ["<all_urls>"]


def png(size: int) -> bytes:
    """A real (tiny, grey) PNG of size x size pixels."""
    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    rows = b"".join(b"\x00" + b"\x80" * size for _ in range(size))
    return (s.PNG_SIGNATURE + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 0, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))


def manifest(browser: str, **changes) -> dict:
    value = {
        "manifest_version": 3,
        "name": "__MSG_extensionName__",
        "description": "__MSG_extensionDescription__",
        "default_locale": "en",
        "version": "1.0.0",
        "icons": {str(size): f"icons/icon-{size}.png" for size in s.ICON_SIZES},
        "permissions": PERMISSIONS,
        "host_permissions": HOSTS,
        "content_security_policy": {"extension_pages": "script-src 'self'; object-src 'self'"},
    }
    if browser == "firefox":
        value["browser_specific_settings"] = {"gecko": {
            "id": "nabu@example.org", "strict_min_version": "142.0",
            "data_collection_permissions": {"required": ["websiteContent"]}}}
    value.update(changes)
    return {k: v for k, v in value.items() if v is not None}


def write_package(folder: pathlib.Path, browser: str, file_version: str = "1.0.0", files: dict | None = None, **changes) -> pathlib.Path:
    path = folder / f"nabu-extension-{browser}-{file_version}.zip"
    contents = {
        "manifest.json": json.dumps(manifest(browser, **changes)),
        "_locales/en/messages.json": json.dumps({
            "extensionName": {"message": "Nabu"},
            "extensionDescription": {"message": "Record a process in your browser and turn it into a guide."}}),
        "sidepanel.html": "<!doctype html><script src=\"sidepanel.js\"></script>",
        **{f"icons/icon-{size}.png": png(size) for size in s.ICON_SIZES},
        **(files or {}),
    }
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in contents.items():
            if data is not None:
                archive.writestr(name, data)
    return path


class StorePackageTests(unittest.TestCase):
    def setUp(self):
        self.folder = pathlib.Path(tempfile.mkdtemp())
        self.doc = self.folder / "extension-stores.md"
        self.doc.write_text("| Permission | Why |\n|---|---|\n| `activeTab` | x |\n| `storage` | x |\n| `<all_urls>` | x |\n", encoding="utf-8")

    def check(self, version: str | None = "1.0.0") -> list[str]:
        return s.check(self.folder, version, self.doc)

    def test_packages_that_meet_every_rule_pass(self):
        for browser in s.BROWSERS:
            write_package(self.folder, browser)
        self.assertEqual(self.check(), [])

    def test_a_missing_browser_and_a_version_other_than_the_release_are_reported(self):
        write_package(self.folder, "chrome", file_version="0.9.0")
        write_package(self.folder, "edge")
        problems = self.check()
        self.assertIn(f"no firefox package in {self.folder}", problems)
        # The file name says 0.9.0 but the manifest says 1.0.0: only the manifest counts, and it matches.
        self.assertFalse(any("chrome" in p and "version" in p for p in problems))

        write_package(self.folder, "firefox", version="1.0.1")
        self.assertTrue(any("version 1.0.1 is not the release's (1.0.0)" in p for p in self.check()))

    def test_store_limits_icons_and_forbidden_fields_are_checked(self):
        write_package(self.folder, "chrome", files={"_locales/en/messages.json": json.dumps({
            "extensionName": {"message": "Nabu"},
            "extensionDescription": {"message": "x" * 133}}), "icons/icon-48.png": png(32)},
            key="MIIB", update_url="https://example.org/updates.xml")
        write_package(self.folder, "edge", icons={"16": "icons/icon-16.png"})
        write_package(self.folder, "firefox", content_security_policy={"extension_pages": "script-src 'self' https://cdn.example.org"},
                      files={"options.html": "<script src=\"https://cdn.example.org/lib.js\"></script>"})
        problems = "\n".join(self.check())
        self.assertIn("the description has 133 characters; stores allow 132", problems)
        self.assertIn("the 48-pixel icon icons/icon-48.png is not a 48x48 PNG", problems)
        self.assertIn("'key'", problems)
        self.assertIn("'update_url'", problems)
        self.assertIn("nabu-extension-edge-1.0.0.zip: there is no 128-pixel icon", problems)
        self.assertIn("the content security policy lets scripts load from other sites", problems)
        self.assertIn("options.html loads a script from another site", problems)

    def test_firefox_needs_its_id_minimum_version_and_data_collection(self):
        write_package(self.folder, "chrome")
        write_package(self.folder, "edge")
        write_package(self.folder, "firefox", browser_specific_settings={"gecko": {"id": "", "data_collection_permissions": {"required": []}}})
        problems = "\n".join(self.check())
        self.assertIn("Firefox needs an add-on ID", problems)
        self.assertIn("Firefox needs a minimum version", problems)
        self.assertIn("Firefox needs the data the add-on collects", problems)

    def test_every_permission_must_be_explained_for_the_reviewers(self):
        for browser in s.BROWSERS:
            write_package(self.folder, browser, permissions=[*PERMISSIONS, "tabs"])
        problems = self.check()
        self.assertEqual(len(problems), 3)
        self.assertTrue(all("permission 'tabs' is not explained in docs/extension-stores.md" in p for p in problems))

    def test_a_missing_manifest_or_messages_file_is_reported(self):
        write_package(self.folder, "chrome", files={"manifest.json": None})
        write_package(self.folder, "edge", files={"_locales/en/messages.json": None})
        write_package(self.folder, "firefox", version="1.0.0.0.1")
        problems = "\n".join(self.check(version=None))
        self.assertIn("there is no manifest.json at the root of the package", problems)
        self.assertIn("default_locale is 'en' but _locales/en/messages.json is missing", problems)
        self.assertIn("the name is missing", problems)
        self.assertIn("version '1.0.0.0.1' is not one to four whole numbers", problems)

    def test_png_sizes_are_read_from_the_header(self):
        self.assertEqual(s.png_size(png(48)), (48, 48))
        self.assertIsNone(s.png_size(b"GIF89a" + b"\x00" * 30))

    def test_the_real_store_document_explains_every_permission_the_extension_asks_for(self):
        explained = s.documented_permissions()
        self.assertTrue(explained, "docs/extension-stores.md has a permissions table")
        # The manifests are written by the extension's build (scripts/build.mjs); check them when a build is there.
        for browser in s.BROWSERS:
            built = s.ROOT / "src" / "extension" / "dist" / browser / "manifest.json"
            if built.exists():
                asked = json.loads(built.read_text(encoding="utf-8"))
                for permission in [*asked.get("permissions", []), *asked.get("optional_host_permissions", [])]:
                    self.assertIn(permission, explained, f"{browser}: {permission}")


if __name__ == "__main__":
    unittest.main()
