# 86. Azure SQL Database for Nabu's databases

- Status: Partly superseded by ADR 0088 (no Azure SQL Compose file or IIS parameters; Azure SQL Database works through the one connection string). Previously: Accepted
- Date: 2026-12-13
- Requirement: section 28.2 of the requirements ("SQL Server 2022 Standard, or Azure SQL" as the recommended
  database), DEP-01 and DEP-02 (the Docker and IIS installs), DEP-09 (backups), ADM-04 (the audit database the app
  cannot change); gap report finding C12
- Builds on: ADR 0023 (Nabu's own login and `db provision`), ADR 0051 (backups), ADR 0052 (the IIS install),
  ADR 0081 (secrets from files)

## Context

The requirements recommend Azure SQL for larger installs, but Nabu could only be installed with SQL Server: the
Compose file runs SQL Server in a container, and the IIS script signs in with Windows authentication, which Azure SQL
Database does not have. Four things work differently on Azure SQL Database:

- **Creating a database.** `CREATE DATABASE` with no options makes a General Purpose database with 2 vCores, which
  costs far more than most installs need. The service tier is the price, and the operator's to choose.
- **Logins.** `CREATE LOGIN` takes only a password (no `CHECK_POLICY`, no `DEFAULT_DATABASE`), and Microsoft Entra
  identities (managed identities, app registrations) are contained database users, which only an Entra sign-in can
  create.
- **Backups.** There is no `BACKUP DATABASE ... TO DISK`. Azure backs every database up itself and can restore it to
  any point in its retention period (7 to 35 days).
- **Connections.** Azure moves databases between machines and pauses serverless ones, so connections drop and the
  first one can be slow.

`SERVERPROPERTY('EngineEdition')` tells them apart: 5 is Azure SQL Database, 8 Azure SQL Managed Instance (which has
logins, `BACKUP ... TO URL` only, and full SQL Server behaviour otherwise).

## Decision

- **Nabu does not create databases on Azure SQL Database.** `db provision` checks the engine and, when a database is
  missing, stops with the `az sql db create` command to run, having created nothing. The docs give example tiers
  (serverless for the main database, Basic for the audit database). On SQL Server and Managed Instance it creates
  them as before.
- **Logins as before, where Azure allows.** On Azure SQL Database the login is created with a password only. With
  `Authentication=Active Directory ...` in the app's connection strings, Nabu's identity is the Entra principal that
  `Database:AppLogin` names: `db provision` creates it with `CREATE USER ... FROM EXTERNAL PROVIDER` in both
  databases, with the same rights as a login's users (ADR 0023: the audit database's tables can be added to and read,
  never changed), and no server login. The administrator's connection must then be an Entra sign-in too. No new
  package: Microsoft.Data.SqlClient 6 brings Azure.Identity.
- **Backups record a point in time.** On Azure SQL (Database or Managed Instance), `backup` copies the files and their
  checksums as before and writes `azurePointInTimeUtc`, taken just before the files are copied, in place of database
  backups. A plain `restore` of such a backup, or of a SQL Server backup onto Azure, changes nothing and prints the
  steps: Azure's point-in-time restore of both databases to that time, then `restore <name> --files-only --yes`,
  which checks and puts back only the files and links Nabu's login to the databases again. `--files-only` works on
  SQL Server too.
- **Docker: a second Compose file, `docker-compose.azure-sql.yml`,** used in place of `docker-compose.yml` with the
  same overlays. It has no SQL Server service; its connection strings point at `AZURE_SQL_SERVER` with encryption on
  and the certificate checked, and the server admin (`AZURE_SQL_ADMIN_USER`, `AZURE_SQL_ADMIN_PASSWORD`) goes only to
  the provision and tools services. Its web service is the same as `docker-compose.yml`'s apart from the connection
  strings, and CI compares them. Entra identities come in as Docker secrets (ADR 0081), which win over the Compose
  file's values.
- **IIS: SQL authentication in the script.** `Install-Nabu.ps1` takes `-SqlAdminCredential` (a SQL login to sign in
  as, never stored) and `-SqlAuthentication Windows|SqlPassword`; on Azure SQL Database the site gets the SQL login
  `nabu_app` with a long random password, kept only in the application pool's variables, and kept on upgrade. It
  checks both databases exist, skips the version and Full-Text checks Azure does not need, checks Azure's
  certificate, and leaves alone a site set up by hand to sign in with a managed identity. `Invoke-NabuCommand.ps1`
  takes the same credential, or an Entra sign-in (`-SqlAdminAuthentication`), for backup, restore and `db provision`.
- **Connections** already retry on transient errors (`EnableRetryOnFailure`); the Azure connection strings wait 60
  seconds to connect, for a serverless database that is waking.

## Consequences

- Nabu runs on Azure SQL Database from Docker or IIS with the same features: Full-Text Search is part of every tier.
- An Azure restore takes two steps and the Azure CLI or portal, and a backup is only as good as Azure's retention:
  the docs say to keep the retention at least as long as Nabu's backups.
- The operator creates the two databases. A mistyped name fails `db provision` with the command to fix it, before the
  web server starts.
- Two Compose files carry the web service; CI fails when they drift apart.
- Not tested against Azure itself here: the tests take the Azure paths on SQL Server with the engine faked
  (`SqlServerEngine`), and the IIS script's Azure path has no Windows CI job yet.

## Alternatives considered

- **Create the Azure databases with a chosen tier** (`CREATE DATABASE ... (EDITION = 'Basic')`). Nabu would choose
  the operator's bill, and a tier that suits a 5-person team does not suit 500.
- **An overlay on `docker-compose.yml` that removes SQL Server** with `!reset`. Compose checks the base file's
  required variables (`MSSQL_SA_PASSWORD`) before it applies overlays, so the overlay could not start without a
  password for a server it does not run.
- **BACPAC exports as Nabu's Azure backups.** Slow, not transactionally consistent unless taken from a copy, and they
  duplicate what Azure already keeps; the point in time is exact and free.
