# 4. SQL Server image with Full-Text Search; Express edition

- Status: Accepted; amended 2026-12-09: the image is now built on SQL Server 2025 and tagged `nabu-sqlserver-fts:2025`
  (the base image moved on `main`; its databases are upgraded once, see [upgrading.md](../upgrading.md))
- Date: 2026-12-06
- Requirement: LIB-02, DEP-01

## Context

Guide search (LIB-02) uses SQL Server Full-Text Search. Microsoft's `mcr.microsoft.com/mssql/server:2022-latest`
image does not include Full-Text Search; it is the separate `mssql-server-fts` package. The SQL Server Developer
edition (the container default) is not licensed for production use.

## Decision

- `deploy/sqlserver/Dockerfile` extends Microsoft's 2022 image with `mssql-server-fts`. Docker Compose builds it
  locally; we do not publish an image containing SQL Server binaries.
- The Compose file defaults to `MSSQL_PID=Express`, which is free for production and supports Full-Text Search
  on Linux. Its 10 GB limit covers data only; screenshots live in the blob store.
- The admin accepts the SQL Server licence explicitly by setting `MSSQL_ACCEPT_EULA=Y` in `.env`.
- Integration tests run against the same image (Testcontainers).
- Search falls back to `LIKE` when `FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') = 0`, for people who bring a
  SQL Server without Full-Text Search (for example LocalDB).

## Consequences

The first `docker compose up` builds the SQL image (about a minute, needs access to packages.microsoft.com).
Full-text catalogue population is asynchronous, so search tests wait for population to finish.
