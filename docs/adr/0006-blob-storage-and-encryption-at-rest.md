# 6. Blob storage and optional encryption at rest

- Status: Accepted
- Date: 2026-12-06
- Requirement: DEP-06, SEC-10, SEC-15

## Context

Screenshots, thumbnails and exports must live outside the database (SQL Server Express has a 10 GB limit) and
must never be reachable through a guessable URL. SEC-10 requires that encryption at rest is supported. Azure Blob
storage is a v1 item.

## Decision

- `IBlobStore` (Core) has one MVP implementation, `LocalDiskBlobStore`, rooted at `Storage:RootPath` (a Docker
  volume). Writes go to a temporary file and are moved into place, so readers never see partial files.
- Keys are random (`folder/{scope}/{guid}.ext`), validated against a strict pattern, and resolved only inside the
  storage root.
- `EncryptedBlobStore` wraps any store when `Storage:Encryption:Enabled=true`: AES-256-GCM with a fresh random
  nonce per blob and the blob key as associated data, so ciphertext cannot be swapped between keys and tampering
  is detected. The 256-bit key comes from `Storage__Encryption__Key` (environment variable or Docker secret).
  Blobs written before encryption was switched on are still readable.
- Blobs are served only through signed, expiring `/media` URLs (SEC-15), never by key.

## Consequences

Losing the encryption key makes encrypted blobs unreadable; the admin guide says to back it up separately from
the volume. Blobs are sealed in memory (limit 512 MB per blob), which is ample for screenshots and exports.

Update (ADR 0018): the same key now also encrypts the Data Protection key ring, and deleted guides and files nothing
refers to are removed by a maintenance task.
