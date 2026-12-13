# 5. Docker networks, proxy modes and trusted proxies

- Status: Partly superseded by ADR 0088 (the Cloudflare Tunnel is the only proxy mode the install offers; no overlays). Previously: Accepted
- Date: 2026-12-06
- Requirement: DEP-15, DEP-16, DEP-17, DEP-18

## Context

Neither container may publish a host port. A Docker network marked `internal: true` also has no outbound route,
which would break Microsoft sign-in (the server exchanges the authorisation code with Microsoft), Graph email
and SMTP. A Compose profile cannot add a network to an existing service, and an `external` network that does not
exist makes `docker compose up` fail even when that mode is not used.

## Decision

- Two networks: `db` (`internal: true`, SQL Server and web) and `edge` (a normal bridge with no published ports:
  web and cloudflared). SQL Server has no route out of Docker at all.
- Each proxy mode is an overlay file: `docker-compose.cloudflare.yml` adds `cloudflared` (profile `cloudflare`);
  `docker-compose.nginx.yml` attaches `web` to the external proxy network with the alias `nabu-web` (profile
  `nginx`). `.env` selects one through `COMPOSE_FILE` and `COMPOSE_PROFILES`, so both `docker compose up -d` and
  `docker compose --profile <mode> up -d` work.
- Forwarded headers are trusted only from known networks. By default the app trusts the subnets of its own
  network interfaces (each Docker network it joins); `Proxy:KnownNetworks` adds more. In `cloudflare` mode the
  client IP is read from `CF-Connecting-IP`, otherwise from `X-Forwarded-For` (one hop). The `Host` header is
  never trusted: absolute URLs come from `PublicBaseUrl`.

## Consequences

Any container on the same Docker network as `web` could send forged forwarded headers. In Nginx mode, keep the
proxy network for proxies only, or narrow trust with `Proxy__AutoDetectNetworks=false` and
`Proxy__KnownNetworks__0=<proxy subnet>`.
