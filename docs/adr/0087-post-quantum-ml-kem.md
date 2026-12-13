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

## Consequences

- The image's operating-system packages are Ubuntu 26.04's. Its SBOM and the notes in ADR 0072 say so.
- Installs without Docker get ML-KEM only where their OpenSSL (3.5 or later) or Windows has it; the start-up line and
  `--post-quantum-check` tell them.
- A strict post-quantum tunnel does not connect where something between cloudflared and Cloudflare breaks
  post-quantum key agreement; `TUNNEL_POST_QUANTUM=false` brings back the fallback.
- The end-to-end test image (`eng/airgap/e2e.Dockerfile`) stays on Ubuntu 24.04: it tests Nabu's behaviour, and the
  ML-KEM tests run in their own CI job.

## Files at rest

- Requirement: SEC-10 (encryption at rest), NFR-09
- Builds on: ADR 0006 (encryption at rest, NBE1), ADR 0018 (the key ring sealed with the storage key), ADR 0081
  (secrets from files)

**Context.** Files at rest are sealed with AES-256-GCM under `Storage:Encryption:Key` (NBE1). A symmetric 256-bit key
is not weakened in a useful way by a quantum computer, but the maintainers asked for ML-KEM (FIPS 203) so that what
Nabu seals now can later be sealed to a key that lives apart from the server, as backups and exports will be, and so
that Nabu can say its encryption at rest is post-quantum. .NET 10 has ML-KEM built in (`System.Security.Cryptography.MLKem`),
so no library is added. It works only where the platform has it: OpenSSL 3.5 or later on Linux (the Docker image's
base has it), or Windows with ML-KEM in CNG. Its PKCS#8 and SubjectPublicKeyInfo methods are marked for evaluation
(SYSLIB5006) because the IETF key format was not final when .NET 10 shipped; the warning is suppressed only around
the four calls that read and write key files (`MlKemKeys`).

**Decision.**

- **One building block, `PostQuantumEnvelope`** (`Nabu.Infrastructure.Security`), for files now and for backups and
  exports later. ML-KEM-768 encapsulates a fresh 32-byte shared secret to the recipient's public key. HKDF-SHA256 makes
  a one-time AES-256-GCM key from the shared secret followed by an optional additional key the caller holds (input
  key), the whole header (salt), and a purpose and associated data, each after its length (info). Changing any
  header byte, the purpose or the associated data makes the envelope fail to open, and ML-KEM's implicit rejection
  means a wrong private key fails the same way.
- **Layout, version 1:** `"NPQE"` | version 1 | KEM 2 (ML-KEM-768) | flags (bit 0 additional key, bit 1 chunked) |
  reserved 0 | ML-KEM ciphertext (1,088 bytes) = 1,096 bytes of header. One-shot: header | nonce (12, random) | tag
  (16) | ciphertext, 1,124 bytes more than the data. Chunked: header | chunk size (4) | chunks of ciphertext and tag,
  the nonce being the chunk's number and a last-chunk flag; a full last chunk is followed by an empty one, so
  chunks cannot be dropped, reordered or cut off. The chunked form (`SealAsync` and `OpenAsync`, 64 KiB chunks) holds
  one chunk in memory at a time, for backups of many gigabytes; its reader must not use the output until it has
  finished.
- **Hybrid with the storage key.** When `Storage:Encryption:MlKemPrivateKeyPath` (a PEM file) or
  `Storage:Encryption:MlKemPrivateKey` (the PEM as a secret: an environment variable or a secret file, ADR 0081) is
  set as well as `Storage:Encryption:Key`, new files are `"NBE2"` | a one-shot envelope with the storage key as the
  additional key and the blob key (with format version 2) as associated data, as NBE1 binds it. The content key
  stays secret while either ML-KEM or the storage key holds. The envelope records whether an additional key was used,
  and a reader that expects one refuses an envelope without it: otherwise anyone with the public key could make files
  the server would accept. NBE1 and plain files stay readable, so the key can be added to an existing install without
  rewriting anything; existing files stay NBE1 until they are written again.
- **The Data Protection key ring** gets the same treatment: with the ML-KEM key set, each new key is a
  `nabuEncryptedKey` element with `version="2"` holding an envelope whose additional key is the key-ring key of ADR
  0018. Elements without the attribute open as before. Keys expire after 90 days, so the ring is all hybrid within
  that time.
- **The server refuses to start** when the ML-KEM key is set but encryption at rest is off, both forms are set, ML-KEM
  is not supported on the system, or the key file is missing, unreadable, or not an ML-KEM-768 private key; each
  message names the setting and what to do. A file in NBE2 read without the ML-KEM key fails with a message that names
  the setting.
- **Keys:** `nabu keys new-ml-kem <private-key-file> <public-key-file>` writes a new pair: the private key as
  unencrypted PKCS#8 PEM, mode 0600 on Linux, the public key as SubjectPublicKeyInfo PEM, both as OpenSSL 3.5 writes
  them. It never overwrites a file and needs no settings or database. The private key may also be given as the base64
  between its PEM lines on one line, for environment variables. The server needs only the private key (the public key
  is part of it); the public key is for sealing to a key kept elsewhere.

**Consequences.**

- Each file grows by 1,096 bytes over NBE1 (1,128 bytes over the plain file), and each write and read does one
  ML-KEM operation, well under a millisecond, small next to a screenshot.
- Losing the ML-KEM private key makes every file written since it was set unreadable, and stops the server from
  starting. It must be backed up apart from the server, like `Storage:Encryption:Key`. Removing the setting stops new
  NBE2 files but leaves existing ones unreadable, so it is not a way back.
- An install that uses ML-KEM can only run where ML-KEM is supported: the Docker image, or Linux with OpenSSL 3.5 or
  later, or Windows with ML-KEM in CNG.
- Existing files are not resealed. A tool to reseal them, and backups and exports sealed to a public key, can reuse
  `PostQuantumEnvelope` and `MlKemKeys.ReadPublicKey`.

## Backups and workspace files

- Requirement: DEP-09 (backups), EXP-08 (workspace files), NFR-09
- Builds on: ADR 0051 (backups and workspace files), ADR 0086 (backups on Azure SQL)

**Context.** Backups and workspace files hold everything, unredacted originals included, and are copied off the server
by design. Sealing them to a public key whose private key is kept elsewhere means the server, and anyone who copies
them, cannot read them, while the server can still make them unattended.

**Decision.**

- **The chunked `PostQuantumEnvelope` with no additional key**, so the public key alone seals (a mixed-in server key
  would put a secret the server holds back in the way). Each use has its own purpose, so an envelope made for one opens
  for no other: `nabu-backup-file/1` and `nabu-workspace-file/1`. Chunks are 1 MiB.
- **Backups** (`Backup:MlKemPublicKeyPath`, a PEM public key, not a secret): once a backup is complete, each file in
  its folder except `manifest.json`, and SQL Server's `<name>-<database>.bak` beside it, is sealed to `<file>.npqe`,
  one at a time and streamed, and the plaintext removed. Each envelope's associated data is the file's name in the
  backup as written (`<name>/files/<key>`, `<name>-<database>.bak`), so a sealed file cannot stand in for another or
  for one of another backup. The manifest stays readable, keeps the checksums of the plaintext, and records
  `sealed: { kem, publicKeySha256, backup }`: the SHA-256 of the public key's SubjectPublicKeyInfo lets a restore name
  the key it needs, and `backup` is the name the files are bound to, so a renamed backup still opens. A sealed
  manifest is version 2, so older Nabu versions refuse it instead of reporting every file missing; unsealed backups
  stay version 1.
- **SQL Server's files in Docker.** SQL Server writes its backups as uid and gid 10001, mode 0660, into the backup
  volume, which is mode 1777. The `tools` service gets `group_add: ["10001"]` to read them (Azure SQL has none, so the
  Azure SQL Compose file is unchanged). The sticky bit stops it deleting them, so it asks SQL Server to
  (`xp_delete_file 0, @file`, which deletes only files with a SQL Server backup header, tried against SQL Server
  2025's image); failing that it empties the file and warns, and if it cannot even do that, the command lists the file
  and exits with 1. Elsewhere, Nabu deletes them itself. If SQL Server's files cannot be read or are not in
  `Backup:Path` (a different `Backup:SqlServerPath`), nothing has been sealed yet: the backup is deleted, SQL Server's
  files by SQL Server, and the message says what to change.
- **Restore** takes the private key from `--ml-kem-private-key <file>`, `Backup:MlKemPrivateKeyPath` or the secret
  `Backup:MlKemPrivateKey` (in `check-config-secrets.py`'s list; committed configuration leaves both empty). It checks
  the key against the manifest's SHA-256, then opens every sealed file it needs (the database backups unless
  `--files-only`) next to its envelope; if any is missing or fails to open, it removes what it opened and changes
  nothing. Then the unchanged checks and restore of DEP-09 run, and in all cases the plaintext copies are removed
  afterwards. Opened database backups are mode 0644: SQL Server reads them as another user. They are not made group
  10001's instead, as only a member of that group could do that and Windows and plain Linux installs have no such
  group; they live only for the restore, in a volume only the `sqlserver` and `tools` containers mount.
- **Workspace files** (`workspace export ... --seal-to <public key>`): the zip is written through a pipe into the
  envelope, so it is never on disk unsealed. It is bound to nothing but the purpose, so it may be renamed. `workspace
  import` recognises the `NPQE` magic; without `--ml-kem-private-key` it says the file is sealed and imports nothing;
  with it, the file is opened into an owner-only temporary file deleted on close, and the importer's own checks run on
  that. The envelope does not name its key, so a wrong key is reported with the SHA-256 of the key given, to compare
  with what the export printed. Workspace files are only written by the command line, so there is no setting for
  them.

**Consequences.**

- Sealing gives confidentiality, not proof of origin: anyone with the public key can seal a backup or workspace file.
  Integrity against accidents and swaps comes from AES-GCM and the bound names; against someone who can write to the
  backups and holds the public key, signing (ML-DSA) would be needed, and is not done.
- Losing the private key loses every backup sealed to it. Keys are not rotated in place: a new public key applies to
  new backups; old ones need the old private key.
- A backup needs room for its largest file twice while it is sealed, and a restore room for the opened copies.
- Sealing and opening need ML-KEM where they run; without it, `backup` with the setting set fails before writing
  anything, and `restore` of a sealed backup fails before changing anything.
