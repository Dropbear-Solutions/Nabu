# 81. Secrets from files (Docker secrets)

- Status: Accepted
- Date: 2026-12-09
- Requirement: DEP-01, DEP-08 (the v1 brief: secrets come only from environment variables, Docker secrets or
  user-secrets)
- Builds on: ADR 0006 and ADR 0018 (the storage encryption key), ADR 0039 (Entra certificates as Docker secrets),
  ADR 0050 (secrets in configuration and the committed-secrets check)

## Context

Since v0.1 the brief, the ADRs and the docs have said that a secret such as the SMTP password or the storage
encryption key can be a Docker secret. Nothing read one: Docker puts each secret in a file under `/run/secrets`, and
Nabu read only `appsettings*.json`, user secrets, environment variables and the command line. The only secret files
that worked were certificates, which a setting points to by path (ADR 0039). An operator who followed the docs and
moved a password out of `.env` into a secret got a server that did not start, or sent no email.

## Decision

- **Nabu reads a secrets folder as configuration** with the key-per-file provider, which is part of ASP.NET Core
  (`Microsoft.Extensions.Configuration.KeyPerFile`, no new package). Each file is one setting, named after the file
  with `__` between sections, as for an environment variable: `/run/secrets/Email__Smtp__Password` holds
  `Email:Smtp:Password`. A trailing line break, which most editors add, is ignored.
- **The folder is `/run/secrets`**, where Docker and Docker Compose put secrets, unless `SecretFiles:Path` names
  another, which lets a server outside Docker keep secrets in a folder only Nabu's account can read. A missing folder
  is not an error, so nothing changes for an install without secrets.
- **A file wins over `appsettings*.json`, user secrets and environment variables; the command line still wins over a
  file.** The Compose files pass every secret setting as an environment variable, empty when `.env` leaves it out, so
  a file that lost to the environment would be hidden by an empty value. The command line is what an operator types for
  one run, so it keeps the last word.
- **Files with a dot in their name are not settings** and are left alone: a certificate such as
  `entra_certificate.pfx` sits in the same folder and is read through the setting that names its path.
- `docs/install.md` shows a Compose overlay (`docker-compose.secrets.yml`) that gives the web and tools services
  their secrets from `deploy/secrets/`, which git ignores.

## Consequences

- Docker secrets work as the docs always said, for every setting, with no change for installs that do not use them.
- A secret can now come from four places. The order is documented, and a file is the most specific of them, so it
  wins; `docs/install.md` says which settings are secrets.
- The committed-secrets check (`eng/check-config-secrets.py`) covers `appsettings*.json`, and files in
  `deploy/secrets/` are never committed. *Amended 2026-12-10:* it also reads the Docker Compose files and the
  PowerShell scripts (the IIS install script writes `appsettings.Production.json`), which set the same settings: a
  secret there must come from a variable.

## Alternatives considered

- **`AddKeyPerFile` with its defaults, after the environment variables.** An empty environment variable from the
  Compose file would then hide the secret's file; it would also read a certificate file as a setting.
- **`_FILE` environment variables** (`Email__Smtp__Password_FILE=/run/secrets/smtp`), as some images do. One more
  variable for each secret, and code in Nabu for every one of them; the key-per-file provider covers them all.
- **Reading only the secrets Nabu knows of.** Every new secret setting would need code; a folder of files needs none.
