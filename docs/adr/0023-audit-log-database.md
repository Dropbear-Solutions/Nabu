# 23. The audit log: its own database, which the application cannot change

- Status: Accepted
- Date: 2026-12-07
- Requirement: ADM-04, ADM-09, DEP-05

## Context

ADM-04 asks for an append-only audit log of sign-ins, shares, link changes, exports, deletions, restores,
permission, role and settings changes and API token changes, which "the application's database user is not allowed to
UPDATE or DELETE". In v0.1 the Docker Compose file and the guides ran Nabu as `sa`, which can do anything, so no table
could be protected from it. ADM-09 (GDPR) asks to anonymise a person's audit entries without, of course, rewriting
them. The maintainer decided that the audit log has its own database, which the program cannot modify.

## Decision

**Two databases, one restricted login.**

- Nabu runs as its own SQL login (`nabu_app` in Compose). In its main database (`Nabu`) it is the owner, so the
  migrations at start-up keep working (DEP-05). It is never a server administrator.
- The audit log lives in a separate database (`NabuAudit`, `ConnectionStrings:Audit`). There the same login may only
  `INSERT` and `SELECT` the audit table and read the migrations history. It is in no role, holds no other permission,
  does not own the database, and is explicitly denied `UPDATE`, `DELETE`, `ALTER` and `TAKE OWNERSHIP` on the table.
  (`CONTROL` is not denied: that would deny `INSERT` and `SELECT` too.)
- An `INSTEAD OF UPDATE, DELETE` trigger refuses every change, an administrator's included, so a slip in a query
  window cannot rewrite history. An administrator who deliberately drops the trigger can still change rows: the
  boundary is the application, not the server's administrators.

**Provisioning is separate from running.** `dotnet Nabu.Web.dll db provision` uses an administrator's connection
(`ConnectionStrings:Admin`) to create both databases if missing, create the login (or set its password to the
configured one), make it owner of the main database, apply the audit database's migrations and set its permissions
there. It refuses an administrator as the application's login, and the same database for both. Every step is
idempotent. In Compose, a one-off `provision` service runs it before each start and is the only service given the `sa`
password; CI checks that no other service is. The running server is never given the administrator's connection, so
it cannot apply audit schema changes itself.

**The server checks before it starts.** At start-up it refuses to run if the audit database cannot be reached, has
pending migrations, or if its login could update, delete or alter audit entries (a server administrator, a database
owner, or any of those permissions). The message says to run `db provision`. The audit database is part of the
readiness check (DEP-07).

**Written only from the outbox.** The audit subscriber (ADR 0022) is the only writer. It inserts with a
`WHERE NOT EXISTS` on the outbox message ID, which is unique, so a repeated delivery is written once. Entries hold the
event name, time, workspace, actor ID, target type and ID, and details without personal data (roles, access levels,
formats).

**Personal data stays erasable.** Client addresses, User-Agents and readable target names (a guide's title, an
invited email address) go to `AuditPersonalData` in the main database, keyed by the same outbox message ID. GDPR
erasure (ADM-09) clears those rows; names shown in the log come from the main database, where an erased person becomes
"Deleted user #id". The audit row itself never changes.

## Consequences

- Upgrading from v0.1 needs one new setting, `NABU_DB_PASSWORD`, and a provisioning run (automatic in Compose).
  `docs/upgrading.md` describes both, and the manual command for installs without Docker.
- Backups must include both databases (DEP-09 will back up both).
- Tests provision every test database the same way, so every integration and end-to-end test runs with the
  production permissions.
- Audit entries are written after the change commits, by a job; a few seconds can pass before an entry appears.
