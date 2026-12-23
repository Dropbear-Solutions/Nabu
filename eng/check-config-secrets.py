#!/usr/bin/env python3
"""Fails if a secret value is committed in configuration files.

Checks every appsettings*.json (comments and trailing commas allowed, as in .NET configuration), every
*.env.example file, any other *.env file that git tracks (deploy/.env and deploy/web.env are ignored, but a
forced add would publish them), every Docker Compose file (*compose*.yml), whose environment sections set the same
settings, and every PowerShell script (*.ps1, *.psm1), such as the desktop recorder's install script. A setting
whose name looks secret (password, secret, token, key, credential, ...) must be empty or
come from a variable (${NAME}, ${NAME:-} or ${NAME:?message} in Compose; $name in PowerShell), and connection strings
must not contain a literal password, Azure Storage account key or shared access signature (DEP-06: a setting named
ConnectionString, such as Storage:AzureBlob:ConnectionString, must be empty). In .env files that holds for every value,
whatever its name: deploy/.env.example's SQL_SERVER is a connection string without its login (ADR 0088).
Usage: eng/check-config-secrets.py [root]
"""
import json
import os
import re
import subprocess
import sys

SECRET_NAME = re.compile(r"(secret|password|passwd|pwd|token|apikey|api_key|privatekey|private_key|credential|^key$|connectionstring)", re.I)
# Passwords, and (DEP-06) Azure Storage account keys and shared access signatures.
CONNECTION_PASSWORD = re.compile(r"(password|pwd|accountkey|sharedaccesssignature)\s*=\s*([^;]*)", re.I)
# ${NAME}, or Compose's ${NAME:-} / ${NAME-} with an empty default, or ${NAME:?message} / ${NAME?message}.
ENV_REFERENCE = re.compile(r"^\$\{[A-Za-z_][A-Za-z0-9_]*(?::?-|:?\?[^}]*)?\}$")
# Compose: "  Name: value" (a mapping) or "  - Name=value" (a list) in an environment section.
COMPOSE_SETTING = re.compile(r"^\s*(?:-\s*)?([A-Za-z_][A-Za-z0-9_]*)\s*(?::\s+|=)(.*)$")
# PowerShell: "Name": "value" in JSON it writes, and Name = 'value' or $Name = "value" (hashtables, variables).
POWERSHELL_JSON = re.compile(r'"([A-Za-z_][\w:.]*)"\s*:\s*"([^"]*)"')
POWERSHELL_ASSIGNMENT = re.compile(r"(?<![\w-])\$?([A-Za-z_]\w*)\s*=\s*('[^']*'|\"[^\"]*\")")
SKIP_DIRS = {".git", "bin", "obj", "node_modules", "dist", "TestResults"}
# The secret settings Nabu has (v1.0). Each must match SECRET_NAME: the check below fails if a rename stops covering
# one. AI-01: AI:Default:ApiKey (a workspace's own key is encrypted in the database, never in a file).
KNOWN_SECRETS = [
    "ConnectionStrings:Default",
    "ConnectionStrings:Audit",
    "Authentication:Microsoft:ClientSecret",
    "Authentication:Microsoft:ClientCertificate:Password",
    "Authentication:OidcProviders:0:ClientSecret",
    "Storage:Encryption:Key",
    "Storage:Encryption:MlKemPrivateKey",
    "Backup:MlKemPrivateKey",
    "Storage:AzureBlob:ConnectionString",
    "Email:Smtp:Password",
    "AI:Default:ApiKey",
    "HoneyTraps:Cloudflare:ApiToken",
]


def strip_json_comments(text):
    out, i, in_string, escape = [], 0, False, False
    while i < len(text):
        ch = text[i]
        if in_string:
            out.append(ch)
            if escape:
                escape = False
            elif ch == "\\":
                escape = True
            elif ch == '"':
                in_string = False
            i += 1
        elif ch == '"':
            in_string = True
            out.append(ch)
            i += 1
        elif text.startswith("//", i):
            while i < len(text) and text[i] != "\n":
                i += 1
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            i = len(text) if end < 0 else end + 2
        else:
            out.append(ch)
            i += 1
    return re.sub(r",(\s*[}\]])", r"\1", "".join(out))


def is_secret_name(name):
    return bool(SECRET_NAME.search(name))


def connection_string_problem(value):
    for match in CONNECTION_PASSWORD.finditer(value):
        password = match.group(2).strip()
        if password and not ENV_REFERENCE.match(password):
            return "connection string contains a literal password or key"
    return None


def walk(node, path, problems, in_connection_strings=False):
    if isinstance(node, dict):
        for key, value in node.items():
            child = f"{path}:{key}" if path else key
            walk(value, child, problems, in_connection_strings or key.lower() == "connectionstrings")
            if is_secret_name(key) and not isinstance(value, (dict, bool, int, float)) and value not in ("", None, []):
                problems.append(f"{child} must be empty (secret values come from environment variables or Docker secrets)")
    elif isinstance(node, list):
        for index, item in enumerate(node):
            walk(item, f"{path}:{index}", problems, in_connection_strings)
    elif isinstance(node, str) and in_connection_strings:
        problem = connection_string_problem(node)
        if problem:
            problems.append(f"{path}: {problem}")


def check_json(path):
    with open(path, encoding="utf-8-sig") as handle:
        data = json.loads(strip_json_comments(handle.read()))
    problems = []
    walk(data, "", problems)
    return problems


def check_env(path):
    problems = []
    with open(path, encoding="utf-8") as handle:
        for number, line in enumerate(handle, 1):
            line = line.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            name, value = line.split("=", 1)
            value = value.split(" #", 1)[0].strip().strip("'\"")
            if name.lower().startswith("connectionstrings__"):
                problem = connection_string_problem(value)
                if problem:
                    problems.append(f"line {number} {name}: {problem}")
            elif is_secret_name(name.split("__")[-1]) and value and not ENV_REFERENCE.match(value):
                problems.append(f"line {number} {name} must be empty in a committed file (secret values come from environment variables or Docker secrets)")
            elif connection_string_problem(value):
                problems.append(f"line {number} {name}: {connection_string_problem(value)}")
    return problems


def setting_problem(name, value, powershell=False):
    """A problem with one name/value pair from Compose or PowerShell, or None. In PowerShell, $name is a variable."""
    if name.lower().startswith("connectionstrings__") or name.lower().startswith("connectionstrings:"):
        return connection_string_problem(value)
    last = re.split(r"__|:|\.", name)[-1]
    from_variable = ENV_REFERENCE.match(value) or (powershell and re.match(r"^\$(?!\{)", value))
    if is_secret_name(last) and value and not from_variable:
        return f"{name} must be empty in a committed file (secret values come from environment variables or Docker secrets)"
    return None


def check_compose(path):
    problems = []
    with open(path, encoding="utf-8") as handle:
        for number, line in enumerate(handle, 1):
            if line.lstrip().startswith("#"):
                continue
            match = COMPOSE_SETTING.match(line.rstrip("\n"))
            if not match:
                continue
            name, value = match.group(1), match.group(2)
            value = re.split(r"\s+#", value, maxsplit=1)[0].strip().strip("'\"")
            if not value or value in ("|", ">"):
                continue
            problem = setting_problem(name, value)
            if problem:
                problems.append(f"line {number} {problem}")
    return problems


def check_powershell(path):
    problems = []
    with open(path, encoding="utf-8-sig") as handle:
        for number, line in enumerate(handle, 1):
            if line.lstrip().startswith("#"):
                continue
            for match in list(POWERSHELL_JSON.finditer(line)) + list(POWERSHELL_ASSIGNMENT.finditer(line)):
                problem = setting_problem(match.group(1), match.group(2).strip("'\""), powershell=True)
                if problem:
                    problems.append(f"line {number} {problem}")
    return problems


def tracked_env_files(root):
    """The *.env files git tracks under root (none outside a git checkout): untracked ones are a developer's own."""
    try:
        listed = subprocess.run(["git", "-C", root, "ls-files", "-z"], capture_output=True, check=True).stdout
    except (OSError, subprocess.CalledProcessError):
        return set()
    return {os.path.normpath(os.path.join(root, name)) for name in listed.decode("utf-8").split("\0") if name.endswith(".env")}


def main():
    root = sys.argv[1] if len(sys.argv) > 1 else "."
    uncovered = [name for name in KNOWN_SECRETS
                 if not (name.lower().startswith("connectionstrings:") or is_secret_name(name.split(":")[-1]))]
    for name in uncovered:
        print(f"::error::{name} is a secret setting the check no longer recognises")
    if uncovered:
        return 1
    failures = 0
    checked = 0
    tracked_env = tracked_env_files(root)
    for directory, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        for name in files:
            path = os.path.join(directory, name)
            if re.match(r"^appsettings.*\.json$", name, re.I):
                problems = check_json(path)
            elif name.endswith(".env.example") or os.path.normpath(path) in tracked_env:
                problems = check_env(path)
            elif re.match(r"^.*compose.*\.ya?ml$", name, re.I):
                problems = check_compose(path)
            elif name.lower().endswith((".ps1", ".psm1")):
                problems = check_powershell(path)
            else:
                continue
            checked += 1
            for problem in problems:
                failures += 1
                print(f"::error file={path}::{problem}")
    print(f"Checked {checked} configuration file(s); {failures} problem(s) found.")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
