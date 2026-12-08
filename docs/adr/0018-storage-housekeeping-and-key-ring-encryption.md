# 18. Storage housekeeping and key ring encryption

- Status: Accepted; amended by ADR 0027 (shared images are deleted by the clean-up, a day after nothing shows them) and ADR 0031 (deleted guides now go to the trash and are purged by the trash purge, per workspace)
- Date: 2026-12-06
- Requirement: SEC-10, PRV-02, DEP-06

## Context

Nabu stores screenshots of internal systems. Three gaps remained before v0.1:

- A deleted guide was only hidden (soft delete). Its rows and screenshots stayed on disk for ever, and there is no
  trash to restore from until LIB-08 (v1).
- A crash between writing a file and saving the row that refers to it leaves a file nothing points to.
- The Data Protection key ring is stored in the database (ADR 0009). It protects sign-in cookies, the server's own
  secrets (the media signing key, the OpenID Connect signing keys) and stored share-link tokens. Those protected
  values are in the same database, so a copy of the database alone was enough to unlock all of them. Encryption at
  rest covered the blobs only (ADR 0006).

## Decision

**Deleted guides are removed after a retention period.** A maintenance task (`StorageCleanupTask`, hourly) removes
guides deleted more than `Storage:DeletedGuideRetentionDays` ago (default 30, 0 removes them at the next run).
It deletes the files first (originals, renditions, exports), then the rows; steps, renditions, shares, links and
exports go with the guide. Recordings keep their history for their own 30 days and only lose the link to the guide.
The wait leaves room for the trash and restore of LIB-08; until then the guide is invisible to everyone (ADR 0011).

**Files nothing refers to are swept once a day.** `IBlobStore` gained `ListAsync(folder)`. About once a day per
server, the task lists the folders Nabu writes (`guides/`, `exports/`, `recordings/`, `logos/`, `avatars/`) and
deletes files that are more than a day old and that no row refers to. A file counts as referenced if any table that
holds blob keys names it, whichever folder it is in: steps (deleted ones too, while they can be undone),
renditions, exports, recording events, workspace logos and avatars. The day's grace protects work in progress:
uploads, guide generation (failed after 6 hours) and exports. Files in any other folder are never touched. Running
on two servers at once is harmless.

**The key ring is encrypted with the storage key.** When `Storage:Encryption:Enabled` is true, each new Data
Protection key is sealed with AES-256-GCM. The key-ring key is derived from `Storage:Encryption:Key` with HKDF-SHA256
(info `Nabu.DataProtection.KeyRing.v1`), so the two uses never share a key. A copy of the database alone no longer
unlocks anything; an attacker also needs the key, which lives only in the environment or a Docker secret. Keys made
before encryption was switched on stay readable and expire as usual (90 days). A wrong or missing key fails with a
message that names the setting, rather than silently signing everyone out. A certificate (`ProtectKeysWithCertificate`)
was not used, because it would be one more secret for administrators to create, store and rotate; the storage key
already has to be kept safe.

**Smaller build outputs.** `Directory.Build.targets` stops copying the debug symbols of native libraries (SkiaSharp
ships about 100 MB per Windows target). Each build output shrinks by about 290 MB, and the CI runner no longer runs
out of disk. The Docker image is also published for its own platform (`linux-x64`, or `linux-arm64` on arm64), so it
carries no native libraries for Windows or macOS: 1.57 GB unpacked instead of 2.24 GB.

## Consequences

- Deleting a guide is final after 30 days, and there is no way to restore it in v0.1 even within them, except from a
  database backup. The setting can be raised.
- Losing `Storage:Encryption:Key` now also means Nabu cannot start. It already meant losing every encrypted file.
  The settings and `.env.example` say to back the key up apart from the data, and that switching encryption off
  again is not supported.
- The daily sweep lists every file. That is fine for a single local disk; the Azure Blob store (v1) can page through
  its listing.
