# 87. Post-quantum cryptography with ML-KEM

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
