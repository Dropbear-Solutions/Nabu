# Post-quantum cryptography

## Files at rest

With encryption at rest on (`Storage__Encryption__Enabled=true` and `Storage__Encryption__Key`, see
[storage.md](storage.md)), Nabu can also seal files with an ML-KEM-768 key (FIPS 203, post-quantum). Each new file is
then sealed with a key made from **both** the ML-KEM key and the storage key, so it stays secret as long as either
does. The Data Protection key ring, which protects sign-ins and the server's own secrets, is sealed the same way
(SEC-10, NFR-09, ADR 0087).

ML-KEM needs OpenSSL 3.5 or later on Linux (the Nabu Docker image has it), or a version of Windows with ML-KEM in its
cryptography API (current Windows 11 and Windows Server 2025 updates). Elsewhere Nabu refuses to start with the
ML-KEM key set, and says why.

### Make the key pair

```bash
docker compose run --rm --no-deps -v "$PWD/secrets:/keys" web keys new-ml-kem /keys/ml-kem-private.pem /keys/ml-kem-public.pem
```

The `secrets` folder must be writable by the container's user (`sudo chown 1654 secrets`). Without Docker, run
`nabu keys new-ml-kem <private-key-file> <public-key-file>` (on Windows Server,
`.\Invoke-NabuCommand.ps1 keys new-ml-kem ...`). The command writes the private key readable by its owner only (on
Linux) and the public key, both as PEM, and never overwrites a file. The server needs only the private key; keep the
public key for sealing to this key from elsewhere.

### Configure it

Give Nabu the private key in one of three ways, and restart:

- **A Docker secret** (recommended). In `docker-compose.secrets.yml` ([install.md](install.md), "Secrets in files"),
  add to the `web` and `tools` services
  ```yaml
  secrets:
    - source: ml_kem_private_key
      target: Storage__Encryption__MlKemPrivateKey
  ```
  and to `secrets:` at the bottom
  ```yaml
  ml_kem_private_key:
    file: ./secrets/ml-kem-private.pem
  ```
  Outside Docker, put the file in the `SecretFiles__Path` folder with the name `Storage__Encryption__MlKemPrivateKey`.
- **A path**: `Storage__Encryption__MlKemPrivateKeyPath=/path/to/ml-kem-private.pem`, a file the user Nabu runs as can
  read (on Windows, keep it in a folder only the IIS site's identity can read).
- **An environment variable**: `Storage__Encryption__MlKemPrivateKey`, set to the lines between `-----BEGIN PRIVATE
  KEY-----` and `-----END PRIVATE KEY-----` joined into one line (or the whole PEM, where the variable can hold line
  breaks).

Set one of them, not both. Nabu checks the key when it starts, and refuses to start if the file is missing or
unreadable or holds no ML-KEM-768 private key.

### What changes

- New files are written in the format NBE2: 4 bytes `NBE2`, then the post-quantum envelope (the ML-KEM ciphertext, a
  nonce and a tag) and the encrypted file. Files written before (NBE1, or plain ones from before encryption was on)
  are still read as they are, so nothing needs converting; they stay as they are until they are written again.
- New Data Protection keys are sealed the same way; older ones open as before and expire within 90 days.
- Backups, `storage migrate` and workspace exports work as before: backups copy the sealed files byte for byte.

### If the key is lost

Files written since the ML-KEM key was set cannot be read without it, nor without the storage key, and Nabu does not
start without it. **Back up the private key, apart from the server and its backups**, as you back up
`Storage__Encryption__Key`. Removing the setting does not undo it: files already sealed with it stay unreadable. A
new key pair does not open files sealed with the old one.

### Performance

Each file is about 1.1 KB larger (1,128 bytes more than the file, 1,096 more than with encryption at rest alone), and
each write and read does one ML-KEM operation, well under a millisecond. For screenshots of tens or hundreds of
kilobytes this is not noticeable.
