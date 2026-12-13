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

    def test_a_literal_secret_in_a_compose_file_is_found(self):
        compose = """services:
  nabu:
    environment:
      Authentication__Microsoft__ClientSecret: abc123
      AI__Default__ApiKey: ${AI__Default__ApiKey:-}
      Email__Smtp__Password: ${Email__Smtp__Password:?Set it in .env}
      ConnectionStrings__Default: Server=sql;User Id=nabu;Password=hunter2
      ConnectionStrings__Audit: Server=sql;User Id=nabu;Password=${NABU_DB_PASSWORD}
      - Storage__AzureBlob__ConnectionString=DefaultEndpointsProtocol=https;AccountKey=xyz
      TUNNEL_TOKEN: ${TUNNEL_TOKEN:-literal-default}
"""
        with tempfile.TemporaryDirectory() as folder:
            path = pathlib.Path(folder, "docker-compose.yml")
            path.write_text(compose, encoding="utf-8")
            found = c.check_compose(str(path))
        self.assertEqual(4, len(found), found)
        self.assertTrue(found[0].startswith("line 4 Authentication__Microsoft__ClientSecret must be empty"))
        self.assertIn("line 7 connection string contains a literal password or key", found)
        self.assertTrue(any(f.startswith("line 9 Storage__AzureBlob__ConnectionString") for f in found), found)
        self.assertTrue(any(f.startswith("line 10 TUNNEL_TOKEN") for f in found), "a non-empty default is a literal")

    def test_the_azure_sql_administrators_password_must_be_empty(self):
        # ADR 0086: AZURE_SQL_ADMIN_PASSWORD in an .env file, and a literal one in the Admin connection.
        env = "#AZURE_SQL_ADMIN_PASSWORD=commented-out\nAZURE_SQL_SERVER=nabu-sql.database.windows.net\nAZURE_SQL_ADMIN_USER=sqladmin\nAZURE_SQL_ADMIN_PASSWORD=Hunter2!\n"
        compose = """services:
  provision:
    environment:
      ConnectionStrings__Admin: Server=tcp:${AZURE_SQL_SERVER},1433;Database=master;User Id=${AZURE_SQL_ADMIN_USER};Password=${AZURE_SQL_ADMIN_PASSWORD:?Set it}
      ConnectionStrings__Default: Server=tcp:nabu-sql.database.windows.net,1433;User Id=nabu_app;Password=Hunter2!
"""
        with tempfile.TemporaryDirectory() as folder:
            env_path = pathlib.Path(folder, ".env.example")
            env_path.write_text(env, encoding="utf-8")
            compose_path = pathlib.Path(folder, "docker-compose.azure-sql.yml")
            compose_path.write_text(compose, encoding="utf-8")
            self.assertEqual(["line 4 AZURE_SQL_ADMIN_PASSWORD must be empty in a committed file (secret values come from environment variables or Docker secrets)"],
                             c.check_env(str(env_path)))
            self.assertEqual(["line 5 connection string contains a literal password or key"], c.check_compose(str(compose_path)))

    def test_a_password_in_the_sql_server_setting_is_found(self):
        # ADR 0088: SQL_SERVER is a connection string without its login, and SQL_ADMIN_CREDENTIALS the login; in a
        # committed .env file the first must hold no password and the second must be empty.
        env = ("#SQL_SERVER='Server=tcp:sql.example.com,1433;User Id=sa;Password=<password>'\n"
               "SQL_SERVER='Server=tcp:sql.example.com,1433;Encrypt=True;TrustServerCertificate=True'\n"
               "SQL_SERVER=Server=sql;User Id=sa;Password=Hunter2!\n"
               "SQL_ADMIN_CREDENTIALS='User Id=sa;Password=Hunter2!'\n"
               "SQL_ADMIN_CREDENTIALS=\n")
        with tempfile.TemporaryDirectory() as folder:
            path = pathlib.Path(folder, ".env.example")
            path.write_text(env, encoding="utf-8")
            self.assertEqual(["line 3 SQL_SERVER: connection string contains a literal password or key",
                              "line 4 SQL_ADMIN_CREDENTIALS must be empty in a committed file (secret values come from environment variables or Docker secrets)"],
                             c.check_env(str(path)))

    def test_a_literal_secret_in_a_powershell_script_is_found(self):
        script = """param([string]$SmtpPassword)
$settings = @{ ClientSecret = 'abc123'; Password = $SmtpPassword; ClientSecretExpiresUtc = '' }
$json = @"
{ "Email": { "Smtp": { "Password": "hunter2", "UserName": "nabu" } }, "AI": { "Default": { "ApiKey": "$ApiKey" } } }
"@
# ClientSecret = 'only a comment'
"""
        with tempfile.TemporaryDirectory() as folder:
            path = pathlib.Path(folder, "Install.ps1")
            path.write_text(script, encoding="utf-8")
            found = c.check_powershell(str(path))
        self.assertEqual(["line 2 ClientSecret must be empty in a committed file (secret values come from environment variables or Docker secrets)",
                          "line 4 Password must be empty in a committed file (secret values come from environment variables or Docker secrets)"], found)

    def test_the_committed_compose_files_and_scripts_pass(self):
        root = pathlib.Path(__file__).resolve().parent.parent
        for path in list(root.glob("deploy/*compose*.yml")) + list(root.glob("eng/**/*compose*.yml")):
            self.assertEqual([], c.check_compose(str(path)), path.name)
        for path in root.glob("desktop/**/*.ps1"):
            self.assertEqual([], c.check_powershell(str(path)), path.name)

    def test_the_committed_settings_pass(self):
        root = pathlib.Path(__file__).resolve().parent.parent
        self.assertEqual([], c.check_env(str(root / "deploy" / ".env.example")))
        for path in root.glob("src/Nabu.Web/appsettings*.json"):
            self.assertEqual([], c.check_json(str(path)), path.name)


if __name__ == "__main__":
    unittest.main()
