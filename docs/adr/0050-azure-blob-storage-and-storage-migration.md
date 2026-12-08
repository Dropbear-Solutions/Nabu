# 50. Azure Blob storage, and moving files between stores

- Status: Accepted
- Date: 2026-12-07
- Requirement: DEP-06
- Builds on: ADR 0010 (the blob store), ADR 0027 (content-addressed images), SEC-10 (encryption at rest); gap report
  milestone M12

## Context

Since v0.1 every file (screenshots, renditions, exports, recordings in progress) has gone through one interface,
`IBlobStore`, with one implementation on the local disk. DEP-06 asks for Azure Blob storage as the other choice
(requirements 0.2 dropped S3), and an install that started on the disk needs a way to move to Azure without losing a
file. Two constraints shape it:

- Secrets come only from environment variables, Docker secrets or user-secrets, and the CI check must catch a
  committed one.
- SEC-10 encryption at rest must keep working: the storage account should hold sealed bytes only.

## Decision

- **A second store, the same contract.** `AzureBlobStore` keeps one blob per key in one container, named as the key.
  It behaves as the disk store does: a write replaces the blob whole (Azure commits a blob in one operation, so
  readers never see half of it), a missing blob reads as null, deleting a missing blob is not an error, and keys are
  checked by the same `BlobKeys` rules. The contract tests run against both, the Azure ones on Azurite (MIT).
- **Chosen by `Storage:Provider`** (`LocalDisk`, the default, or `AzureBlob`), checked at start-up. The encryption
  wrapper (`EncryptedBlobStore`) wraps whichever is chosen, so Azure holds only sealed bytes when SEC-10 is on.
- **Two ways to sign in.** A connection string (a secret: environment or Docker secret only; the CI check now treats
  any `ConnectionString` value, account key or shared access signature as one) or the container's address with the
  server's Azure identity (`DefaultAzureCredential`: managed identity, workload identity), which needs no secret. The
  client is made on first use, so a server on the disk can hold Azure settings for a migration without connecting.
- **`storage migrate --to <provider>`** copies every file from the store in use to the other one, byte for byte
  (sealed files stay sealed: the same key opens them anywhere). Each copy is read back and its SHA-256 compared. A
  file the target already has with the same hash is skipped, so the command can run while the server runs and then
  once more with it stopped, copying only what was added meanwhile. Nothing is deleted from the old store; the
  operator switches `Storage:Provider` and removes the old store when satisfied.

## Consequences

- Azure installs get no new failure mode in the code paths above the store; the readiness check proves the store
  works by writing, reading and deleting a small file.
- A migration of a large store takes as long as copying it twice (copy and verify). It is resumable: a failed file is
  reported and copied on the next run.
- Both stores list "everything" through an internal method used only by `storage migrate` and backups, so the public
  interface stays as small as it was.

## Alternatives considered

- **Mounting Azure Files as the `blobs` volume.** No code, but SMB latency on every screenshot and no use of the
  server's identity; and it hides the storage choice from the readiness check.
- **Migrating inside the server, as a background job.** It would need a switch-over protocol while both stores are
  live. A command run twice is simpler to reason about and needs no state.
- **Deleting from the old store as files are copied.** Faster, but a failed migration would leave files in two
  places with no copy that is known to be complete.
