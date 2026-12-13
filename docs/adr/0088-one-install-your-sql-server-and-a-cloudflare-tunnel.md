# 88. One install: your own SQL Server and a Cloudflare Tunnel

- Status: Accepted
- Date: 2026-12-13
- Requirement: DEP-01, DEP-03, DEP-15, DEP-16 and DEP-18 (kept); DEP-02, DEP-12 and DEP-17 (removed); ADM-04 (the
  audit database the app cannot change)
- Supersedes: the install options of ADR 0005 (proxy modes), ADR 0052 (Windows Server and IIS), ADR 0054 (the
  air-gapped install and its test) and ADR 0086 (the Azure SQL Compose file); the Docker Compose part of SEC-19's
  certificate overlay (ADR 0039)
- Builds on: ADR 0023 (Nabu's own login and `db provision`), ADR 0051 (backups)

## Context

The `deploy` folder had grown into many ways to install Nabu: a SQL Server container or Azure SQL (two Compose
files), Cloudflare Tunnel or Nginx (two overlays, chosen with `COMPOSE_FILE` and `COMPOSE_PROFILES`), an Entra
certificate overlay, an air-gapped overlay with its own test, and an 849-line PowerShell script for Windows Server and
IIS. Each option was documented, tested in CI and had to be kept in step with the others ("keep the two web services
in step", checked by CI). Most organisations that run Nabu already have a SQL Server, and a Cloudflare Tunnel brings
HTTPS with no open port and no certificate to look after. The aim is that someone can `git clone` the repository,
give it a SQL Server connection string, and have Nabu running.

## Decision

**One install: Docker Compose from the repository, your SQL Server, a Cloudflare Tunnel.** `deploy/` holds a
Dockerfile, one `docker-compose.yml`, `.env.example` and `setup.sh`. There are no overlays, profiles to choose (other
than `tools`, run by hand) or `COMPOSE_FILE`. The services are `provision`, `web` and `cloudflared`, on one bridge
network that publishes no host port (DEP-15); `web` runs with `Proxy__Mode=cloudflare`, fixed in the Compose file.

**The database is a connection string, kept in two parts.** ADR 0023 still holds: Nabu runs as its own SQL login,
which owns its database and may only add to and read the audit database; only `provision` (and `tools`) get the
administrator. So `.env` keeps the connection string in two parts: `SQL_SERVER` (where the server is and how to
connect, with no login) and `SQL_ADMIN_CREDENTIALS` (the administrator's `User Id`, `Password` and any
`Authentication`). The Compose file builds the three connection strings from them:

- `Admin` (provision and tools only): `SQL_SERVER;SQL_ADMIN_CREDENTIALS`.
- `Default` and `Audit`: `SQL_SERVER;Integrated Security=False;Authentication=SqlPassword;Database=...;User Id=nabu_app;Password=NABU_DB_PASSWORD`.
  SqlClient takes the last value of a repeated keyword, so these always sign in as Nabu's own SQL login, whatever
  `SQL_SERVER` holds.

`setup.sh` asks for one connection string, as people have it, and splits it: pairs are split at `;` as SqlClient
does (a value that starts with `"` runs to its closing quote, `""` inside being a quote), and the login keywords and
their other names (`User ID`, `UID`, `User`, `Password`, `PWD`, `Authentication`, `Integrated Security`,
`Trusted_Connection`) go to `SQL_ADMIN_CREDENTIALS`. It generates `NABU_DB_PASSWORD` (and the encryption key, if asked),
writes `.env` with mode 0600, refuses to touch an existing `.env`, then builds, starts and prints the setup code. It
checks nothing on the SQL Server itself: `provision` does, and its log says what is wrong.

**The test SQL Server image moves to `eng/sqlserver`.** The integration, end-to-end and performance tests still need
SQL Server with Full-Text Search in a container, so its Dockerfile moves out of `deploy/` unchanged.

**Removed:** the SQL Server container from the install, the Nginx option (DEP-17), the Azure SQL Compose file (Azure SQL
Database still works: give its server admin's connection string), the Entra certificate overlay (the client secret
remains; certificate settings still work outside this install), the air-gapped Compose file, `eng/airgap/run.sh` and
its CI job (DEP-12: a tunnel needs the internet; Nabu itself still needs none at runtime), and the Windows Server
scripts, their CI workflow and the release's Windows package (DEP-02). `eng/airgap/run-e2e.sh`, which runs the
end-to-end tests on a network with no route out, stays: it is how CI runs that suite.

## Consequences

- One path to document and test. CI renders the Compose file and checks that no service publishes a port, that
  `cloudflared` and Cloudflare proxy mode are there, that only `provision` and `tools` are given the administrator, and
  that `setup.sh` splits a connection string (with a quoted `;` in the password) into an `.env` Compose accepts.
- The administrator's password is in `.env` and in the environment of `provision` and `tools`, never in `web`'s:
  `docker inspect` of the web container shows only Nabu's own login. A `SQL_SERVER` written by hand with a login in it
  would put that login in `web`'s environment too, which `.env.example` warns about and `eng/check-config-secrets.py`
  refuses in a committed file; Nabu would still sign in as its own login.
- SQL Server is the operator's: its version (2019 or later), Full-Text Search (search falls back to simple matching
  without it), certificates (`TrustServerCertificate`), firewall and its own backups. Nabu's `backup` command still
  backs up both databases, but SQL Server writes those backups on its own machine, in `Backup__SqlServerPath`; the
  files stay in the `backups` volume. Sealing backups (ADR 0087) needs one folder shared by both machines.
- Existing installs move once: back up, restore onto their own SQL Server, which creates the databases and Nabu's login
  there (`docs/upgrading.md`). The `blobs` and `backups` volumes keep their names, so files and backups carry over.
  Nginx installs create a tunnel for the same address; Entra certificate users create a client secret; IIS installs
  move to Docker with a backup and restore.
- Air-gapped and Windows Server installs are no longer documented or tested. The app keeps what made them possible
  (no CDN, `web.config`, Windows authentication in `db provision`), so they could return as separate work.
