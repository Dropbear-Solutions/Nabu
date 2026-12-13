# 87. Post-quantum cryptography with .NET's built-in ML-KEM

- Status: Accepted
- Date: 2026-12-13
- Requirement: NFR-09, DEP-01
- Builds on: ADR 0072 (dependency scanning and SBOMs; amended the same day for the image's operating system)

## Context

Encrypted traffic and files that someone copies today could be decrypted later by a large enough quantum computer
("harvest now, decrypt later"). The maintainer asked for ML-KEM (FIPS 203), NIST's post-quantum key encapsulation, in
Nabu, without a new library.

.NET 10 has `System.Security.Cryptography.MLKem`. It is a wrapper: on Linux it needs OpenSSL 3.5 or later, on Windows a
version of CNG that has ML-KEM. `MLKem.IsSupported` says whether this
system has it. Nabu's Docker image was built on `mcr.microsoft.com/dotnet/aspnet:10.0`, Ubuntu 24.04 with OpenSSL 3.0,
where `IsSupported` is false. Microsoft also publishes the .NET 10 images with the suffix `-resolute`, Ubuntu 26.04 LTS
with OpenSSL 3.5.5, where it is true and ML-KEM-768 encapsulates and decapsulates.

## Decision

**.NET's own ML-KEM, no library.** Nabu calls `MLKem` and checks `MLKem.IsSupported` first. Nothing is implemented in Nabu itself, and nothing is
added to the dependencies: the algorithm comes from OpenSSL or Windows, which are maintained, reviewed and patched
with the operating system. A managed implementation (BouncyCastle, for example) would work on every system but adds a
library that must be trusted and kept current, which the maintainer did not want.

**The Docker image moves to Ubuntu 26.04** (`sdk` and `aspnet` with the tag `10.0-resolute`). `deploy/Dockerfile` keeps
`ARG DOTNET_VERSION` (the .NET version) and adds `ARG DOTNET_IMAGE_TAG=${DOTNET_VERSION}-resolute`. Everything the
image installs comes from Ubuntu 26.04 and works there: `libatomic1`, Tesseract 5.5 with English, and Playwright's
Chromium headless shell with the libraries Playwright lists for Ubuntu 26.04 (Playwright 1.65 supports it). The image
says at start-up whether ML-KEM is available and with which OpenSSL, and `dotnet Nabu.Web.dll --post-quantum-check`
prints the same and exits 1 without it. CI checks the built image with it, and runs the unit tests whose names
contain `MlKem` or `PostQuantum` in `mcr.microsoft.com/dotnet/sdk:10.0-resolute`, failing if any is skipped: GitHub's
Ubuntu runner has OpenSSL 3.0, where those tests skip.

Ubuntu 26.04 is an LTS release, supported to 2031, which is longer than Ubuntu 24.04. The base image is a floating tag
that every build pulls again; Dependabot does not read it (ADR 0072, amended 2026-12-13).

**TLS: the hybrid X25519MLKEM768 key exchange wherever TLS ends.** In the Docker setup TLS does not end at Nabu:

- *Cloudflare Tunnel.* Cloudflare offers X25519MLKEM768 to browsers on every site. `docker-compose.cloudflare.yml`
  sets `TUNNEL_POST_QUANTUM=true` (cloudflared's `--post-quantum`), so the tunnel from cloudflared to Cloudflare uses
  only post-quantum key agreement and never falls back to a classical one; `.env` can set it to false.
- *The person's Nginx.* Nginx built with OpenSSL 3.5 or later offers X25519MLKEM768 by default; the docs give
  `ssl_ecdh_curve X25519MLKEM768:X25519:secp256r1;` for configurations that set the list. Checked with Ubuntu 26.04's
  Nginx 1.28 (OpenSSL 3.5.5): it negotiates X25519MLKEM768, and X25519 with a classical client. Ubuntu 24.04's Nginx
  (OpenSSL 3.0) refuses the line.
- *Kestrel with its own certificate.* .NET leaves the groups to OpenSSL, whose default list in 3.5 puts
  X25519MLKEM768 first, so Nabu's image negotiates it with no setting. Checked: `openssl s_client` from OpenSSL 3.5
  reports `Negotiated TLS1.3 group: X25519MLKEM768`, and a client offering only X25519 still connects.
- *IIS and Kestrel on Windows* use Schannel. Microsoft documents `x25519_mlkem768` as supported but off by default,
  and only in preview builds so far; it is enabled through the TLS groups' priority list. Nabu does not change Windows'
  TLS settings, and this is not tested.

No post-quantum certificates (ML-DSA): browsers do not accept them yet, and the key exchange is what protects
recorded traffic.

`docs/post-quantum.md` explains all of this to the person installing Nabu.

## Files at rest, backups and exports

*To be completed with the encryption of files at rest, backups and exports with ML-KEM.*

## Consequences

- The image's operating-system packages are Ubuntu 26.04's. Its SBOM and the notes in ADR 0072 say so.
- Installs without Docker get ML-KEM only where their OpenSSL (3.5 or later) or Windows has it; the start-up line and
  `--post-quantum-check` tell them.
- A strict post-quantum tunnel does not connect where something between cloudflared and Cloudflare breaks
  post-quantum key agreement; `TUNNEL_POST_QUANTUM=false` brings back the fallback.
- The end-to-end test image (`eng/airgap/e2e.Dockerfile`) stays on Ubuntu 24.04: it tests Nabu's behaviour, and the
  ML-KEM tests run in their own CI job.
