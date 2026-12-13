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
