# Post-quantum cryptography

Someone who records encrypted traffic or copies encrypted files today could decrypt them years from now, once a large
enough quantum computer exists ("harvest now, decrypt later"). Nabu protects against this with ML-KEM (FIPS 203), the
post-quantum key encapsulation standardised by NIST, wherever the software it runs on supports it (NFR-09, ADR 0087).

Nabu uses the ML-KEM built into .NET 10 (`System.Security.Cryptography.MLKem`), not a library of its own. .NET takes it
from the operating system: OpenSSL 3.5 or later on Linux, and Windows' own cryptography (CNG) on Windows. Nabu's Docker
image is built on Ubuntu 26.04 LTS for its OpenSSL 3.5; the default .NET images, Ubuntu 24.04 with OpenSSL 3.0, have no
ML-KEM.

To see whether a server has it, look for this line when Nabu starts:

```text
Post-quantum ML-KEM is available on this system (OpenSSL 3.5.5).
```

or run the check by itself, which needs no settings or database and exits with 1 when ML-KEM is missing:

```bash
docker compose exec web nabu --post-quantum-check
```

On Windows, from Nabu's folder: `dotnet Nabu.Web.dll --post-quantum-check`.

## TLS

TLS keeps people's traffic private on its way to Nabu. Its key exchange is where post-quantum protection matters: the
hybrid **X25519MLKEM768** combines the classical X25519 with ML-KEM-768, so the connection is at least as strong as
X25519 alone. It needs no new certificate. Chrome and Edge 131 and later, Firefox 132 and later and Safari 26 offer it
by default; a browser that does not falls back to X25519 and still connects.

What matters is the place where TLS ends, which depends on how people reach Nabu.

### Cloudflare Tunnel

There are two connections, and both are post-quantum:

- **Browser to Cloudflare.** Cloudflare offers X25519MLKEM768 on every site it serves over TLS 1.3. There is nothing
  to set.
- **cloudflared to Cloudflare.** `docker-compose.cloudflare.yml` sets `TUNNEL_POST_QUANTUM=true`, so the tunnel uses
  only post-quantum key agreement and never falls back to a classical one. Without it, cloudflared also prefers
  post-quantum but falls back when it cannot connect. If your network breaks the tunnel with it, set
  `TUNNEL_POST_QUANTUM=false` in `.env`. (cloudflared 2026.5.0 and later does this over both QUIC and HTTP/2; earlier
  versions need QUIC, which the setting forces.)

The last step, cloudflared to Nabu, stays inside the Docker network.

On Windows with cloudflared as a service, cloudflared prefers post-quantum by default; to make it strict, add
`--post-quantum` to the service's `tunnel run` command.

### Your Nginx proxy

Nginx offers X25519MLKEM768 when it is built with OpenSSL 3.5 or later (`nginx -V` shows "built with OpenSSL 3.5" or
later; Ubuntu 26.04's Nginx is). With `ssl_ecdh_curve` left at its default, OpenSSL's own list applies, and it puts
X25519MLKEM768 first. If your configuration sets `ssl_ecdh_curve`, or to make the choice explicit, add to the
`server` block:

```nginx
ssl_ecdh_curve X25519MLKEM768:X25519:secp256r1;
```

An Nginx built with an older OpenSSL refuses to start with this line (`nginx -t` reports "group 'X25519MLKEM768' cannot
be set"), so check `nginx -V` first.
For Nginx Proxy Manager, the OpenSSL its image was built with decides; Nabu has not checked which versions have 3.5.

To see what a connection negotiated, from a computer with OpenSSL 3.5 or later:

```bash
openssl s_client -connect nabu.example.com:443 -servername nabu.example.com -brief </dev/null 2>&1 | grep -i group
```

`Negotiated TLS1.3 group: X25519MLKEM768` means the connection is post-quantum.

### Kestrel with its own certificate

When Nabu itself terminates TLS (Kestrel with a certificate, for instance `ASPNETCORE_HTTPS_PORTS=8443` with
`Kestrel__Certificates__Default__Path` and `__Password`), .NET leaves the choice to OpenSSL, whose default list in 3.5
puts X25519MLKEM768 first. Nabu's Docker image therefore negotiates it with clients that offer it, and X25519 with those
that do not, with no setting. Run without Docker on Linux, it depends on the server's OpenSSL: Ubuntu 24.04 and Debian
12 have OpenSSL 3.0, which does not.

### Windows Server and IIS

IIS, and Kestrel on Windows, use Windows' TLS (Schannel). Microsoft's documentation ("TLS Supported Groups in Windows
11 versions 24H2 and later") lists `x25519_mlkem768` as supported but **not enabled by default**, and only from
preview builds: Windows 11 24H2 and 25H2 build 26100.8514, Windows 11 26H2 build 28000.2173, and Windows Server
preview build 29550. It is turned on by adding it to the priority list of TLS groups, with the group policy
**Computer Configuration > Administrative Templates > Network > SSL Configuration Settings > ECC Curve Order** or with
Windows' TLS PowerShell cmdlets. Nabu has not tested this, and a released Windows Server with it on by default was not
documented when this was written. Behind Cloudflare Tunnel, the connections people's browsers make end at Cloudflare
and are post-quantum whatever Windows supports.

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

## Backups and workspace files

Backups and workspace files can be sealed to an ML-KEM-768 public key whose private key is kept away from the server
(NFR-09, ADR 0087). The server needs only the public key to seal them; only the private key opens them. Unlike files
at rest, no second key is mixed in, as the point is that the server cannot open what it seals.

- **Backups.** Set `Backup__MlKemPublicKeyPath` to the public key: every backup is sealed once it is written, each of
  its files and both database backups as `<file>.npqe`, with a readable manifest that names the key by the SHA-256 of
  its public key. `restore <name> --ml-kem-private-key <file> --yes` opens it; every file must open or nothing is
  restored. In Docker the `tools` service is in SQL Server's group to read SQL Server's backups. See
  [backup.md](backup.md#sealed-with-ml-kem).
- **Workspace files.** `workspace export <slug> <file> --seal-to <public key file>` seals the file as it is written;
  `workspace import <file> --owner <email> --ml-kem-private-key <file>` opens it. See
  [workspace-export.md](workspace-export.md#sealed-with-ml-kem).

Make each key pair with `nabu keys new-ml-kem` on the computer that keeps the private key, and keep a second copy of
it: without it, nothing sealed to its public key can be opened, by anyone. Use a different pair from
`Storage__Encryption__MlKemPrivateKey`, which is on the server. ML-KEM must be available both where a backup or file is
sealed and where it is opened; without it, `backup` with the setting set stops before writing anything.
