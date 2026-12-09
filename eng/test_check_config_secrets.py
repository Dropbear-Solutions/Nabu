"""Tests of eng/check-config-secrets.py. Run with: python3 -m unittest discover -s eng -p 'test_*.py'"""

import importlib.util
import json
import pathlib
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("check_config_secrets", pathlib.Path(__file__).with_name("check-config-secrets.py"))
c = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(c)


def problems(settings: dict) -> list:
    with tempfile.TemporaryDirectory() as folder:
        path = pathlib.Path(folder, "appsettings.json")
        path.write_text(json.dumps(settings), encoding="utf-8")
        return c.check_json(str(path))


class CheckConfigSecretsTests(unittest.TestCase):
    def test_the_briefs_certificate_password_must_be_empty(self):
        # SEC-19: Authentication:Microsoft:ClientCertificate:Password, as well as Certificate:Password.
        found = problems({"Authentication": {"Microsoft": {"ClientCertificate": {"Source": "File", "Password": "pfx-secret"}}}})
        self.assertEqual(["Authentication:Microsoft:ClientCertificate:Password must be empty (secret values come from environment variables or Docker secrets)"], found)
        self.assertEqual([], problems({"Authentication": {"Microsoft": {"ClientCertificate": {"Source": "None", "Password": "", "Thumbprint": "AB12"}}}}))

    def test_a_secret_in_the_oidc_providers_array_must_be_empty(self):
        # SEC-04: Authentication:OidcProviders[].ClientSecret.
        found = problems({"Authentication": {"OidcProviders": [{"Name": "keycloak", "ClientSecret": "s3cret"}]}})
        self.assertEqual(["Authentication:OidcProviders:0:ClientSecret must be empty (secret values come from environment variables or Docker secrets)"], found)

    def test_an_empty_expiry_is_not_a_secret(self):
        # ADM-11: ClientSecretExpiresUtc is named like a secret but holds a date; null and empty pass.
        self.assertEqual([], problems({"Authentication": {"Microsoft": {"ClientSecretExpiresUtc": None, "ClientSecretExpiresOn": ""}}}))

    def test_the_committed_settings_pass(self):
        root = pathlib.Path(__file__).resolve().parent.parent
        for path in root.glob("src/Nabu.Web/appsettings*.json"):
            self.assertEqual([], c.check_json(str(path)), path.name)


if __name__ == "__main__":
    unittest.main()
