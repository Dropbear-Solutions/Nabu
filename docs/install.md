# Installing Nabu

This guide takes a Linux server with Docker to a working Nabu at your own HTTPS address, with its databases on your
own SQL Server and people reaching it through a **Cloudflare Tunnel**. Allow about 15 minutes, plus the time your
network takes to download about 1 GB of images.

Nabu runs as two containers: the web server and `cloudflared`, which connects out to Cloudflare and brings requests
in. A third, short-lived container (`provision`) prepares the databases on your SQL Server before each start and
exits. No container publishes a port on the host, and Cloudflare holds the TLS certificate: you open no ports and
manage no certificates. HTTPS is required (SEC-10): Nabu refuses to start with a public address that is not `https://`.

In short:

```bash
git clone https://github.com/Dropbear-Solutions/Nabu.git
```

```bash
Nabu/deploy/setup.sh
```

`setup.sh` asks for your address, your SQL Server's connection string, the tunnel's token and your mail server, writes
`deploy/.env`, builds and starts Nabu, and shows the setup code for the first account. The rest of this guide explains
each step.

## 1. What you need

| | |
|---|---|
| Server | Linux with 2 vCPU (x64 or Arm64), 4 GB RAM (building the image needs it; Nabu runs in less), 10 GB disk plus room for screenshots |
| Software | Docker Engine 24 or later with the Compose plugin (`docker compose version`), and git |
| SQL Server | SQL Server 2019 or later (any edition, Express included) or Azure SQL Database, reachable from the server, and an administrator's login for it |
| Cloudflare | A Cloudflare account (the free plan is enough) with your domain on it |
| Email | An SMTP server (or Microsoft 365, see [microsoft-setup.md](microsoft-setup.md)) for invitations and password resets |

Screenshots take about 150–400 KB per step: 1,000 guides of 20 steps need roughly 3–8 GB. They are stored on the
Nabu server (the `blobs` Docker volume), not in the database, so the database stays small.

### Your SQL Server

Nabu keeps two databases on your SQL Server: `Nabu`, and `NabuAudit` for the audit log. You give Nabu an
administrator's connection string once; from it, the `provision` container creates both databases (if they do not
exist) and a login of Nabu's own, `nabu_app`, with a password generated for it. The running web server signs in only
as `nabu_app`, which owns the `Nabu` database and may only add to and read the audit log, never change it (ADM-04,
ADR 0023). It never sees the administrator's login.

- **The administrator** must be able to create databases and logins: `sa`, or a login in the `sysadmin` role. Use a SQL
  login (`User Id` and `Password`): Windows authentication does not work from a Linux container.
- **The network.** The Nabu server must reach SQL Server's port (1433 unless you changed it). Allow it through any
  firewall between them, and nothing else: SQL Server does not need to be reachable from the internet.
- **Encryption.** Nabu connects with encryption on (`Encrypt=True`). If your SQL Server uses a certificate that the
  Nabu server does not trust, such as the self-signed one SQL Server makes for itself, add
  `TrustServerCertificate=True` to the connection string. Better, give SQL Server a certificate from your own
  certificate authority and leave it out.
- **Full-Text Search** (recommended). Library search uses SQL Server's Full-Text Search when it is installed, and is
  fast on large libraries. Without it, Nabu falls back to simple matching, which works but is slower once there are
  many thousands of guides; the web server's log says which it uses. It is an optional feature in SQL Server's
  installer ("Full-Text and Semantic Extractions for Search"; on Linux the `mssql-server-fts` package), and part of
  every Azure SQL Database.
- **SQL Server Express** is free and enough for most teams: its 10 GB limit applies to the database only, and the
  screenshots are stored outside it.

On **Azure SQL Database**, create the two databases first: see [Azure SQL Database](#azure-sql-database).

### Preparing a new Linux server (DEP-03)

On a fresh Ubuntu 24.04 LTS or Debian 12 server, as a user with `sudo`:

1. **Updates**, now and from now on (security updates install themselves):

   ```bash
   sudo apt-get update && sudo apt-get upgrade -y && sudo apt-get install -y unattended-upgrades git
   ```

   ```bash
   sudo dpkg-reconfigure -plow unattended-upgrades
   ```

2. **Docker Engine** with the Compose plugin, from Docker's own packages (the distribution's are often older); see
   <https://docs.docker.com/engine/install/> for your distribution. Then let your user run it, and log out and in:

   ```bash
   sudo usermod -aG docker "$USER"
   ```

3. **Docker's logs** are kept to a few files of 10 MB each, rather than growing until the disk is full. Create
   `/etc/docker/daemon.json` with:

   ```json
   { "log-driver": "json-file", "log-opts": { "max-size": "10m", "max-file": "5" } }
   ```

   ```bash
   sudo systemctl restart docker
   ```

4. **A firewall.** Nabu's containers publish no ports and the tunnel connects outwards, so the server needs no open
   port but SSH:

   ```bash
   sudo ufw allow OpenSSH && sudo ufw enable
   ```

The clock must be right for sign-in and two-factor codes; Ubuntu and Debian keep it so (`timedatectl` shows
"System clock synchronized: yes").

## 2. Create the Cloudflare Tunnel

1. In the [Cloudflare dashboard](https://one.dash.cloudflare.com/), open **Zero Trust > Networks > Tunnels** and
   choose **Create a tunnel**. Pick **Cloudflared** and give it a name such as `nabu`.
2. Cloudflare shows install commands containing a long token after `--token`. Copy the token (or the whole command:
   `setup.sh` takes the token from it). You do not run the commands: the `cloudflared` container does that.
3. Add a **public hostname**: your subdomain and domain (for example `nabu` and `example.com`), service type
   **HTTP**, URL **`web:8080`**. Save.

Cloudflare creates the DNS record and the certificate. WebSockets, which show export progress, are on by default. The
tunnel's connection to Cloudflare uses post-quantum key agreement only ([post-quantum.md](post-quantum.md)).

## 3. Get Nabu and set it up

```bash
git clone https://github.com/Dropbear-Solutions/Nabu.git
```

To install a released version rather than the latest code, check out its tag next, for example `git checkout v1.0.0`
in the `Nabu` folder. Then run the setup script:

```bash
Nabu/deploy/setup.sh
```

It asks for:

1. **The public address**, the tunnel's public hostname with `https://`, for example `https://nabu.example.com`.
2. **Your SQL Server's connection string**, as an administrator, for example
   `Server=tcp:sql.example.com,1433;User Id=sa;Password=...;Encrypt=True;TrustServerCertificate=True`. It is not
   shown as you paste it.
3. **The tunnel's token.**
4. **Your SMTP server**: its name, port, security (`StartTls` on port 587, `SslOnConnect` on 465), user name and
   password, and the address Nabu sends from.
5. **Whether to encrypt stored files** (screenshots, exports and the sign-in key ring) at rest. Say yes unless you have
   a reason not to: it cannot be turned off later.

It writes the answers to `deploy/.env`, readable by you only, with a new random password for Nabu's own database
login and, if you chose encryption, a new key. It splits the connection string in two: `SQL_SERVER`, where the server
is and how to connect, which the web server is given with Nabu's own login; and `SQL_ADMIN_CREDENTIALS`, the
administrator's login, which only the `provision` and `tools` containers are given. Then it builds Nabu's image (a few
minutes the first time), starts Nabu and waits for the setup code (step 4).

**Keep a copy of `deploy/.env`** somewhere safe, apart from the server, with your backups: it holds Nabu's database
password and, above all, `Storage__Encryption__Key`, without which encrypted files cannot be read and Nabu cannot
start.

`setup.sh` never changes an existing `.env`. To change a setting later, edit `deploy/.env` and run
`docker compose up -d` in the `deploy` folder. To write `.env` without starting Nabu, run `setup.sh --no-start`.

### Writing `.env` by hand

Instead of `setup.sh`, copy the example and fill it in; every setting is explained in the file:

```bash
cd Nabu/deploy && cp .env.example .env && chmod 600 .env
```

The required settings are `PublicBaseUrl`, `SQL_SERVER` (your connection string **without** `User Id`, `Password` and
`Authentication`), `SQL_ADMIN_CREDENTIALS` (the administrator's `User Id=...;Password=...`), `NABU_DB_PASSWORD` (a new,
strong password; the file shows how to make one), `TUNNEL_TOKEN` and the `Email__` settings. Wrap a value in single
quotes if it contains `$`, `#` or spaces:

```dotenv
PublicBaseUrl=https://nabu.example.com
SQL_SERVER='Server=tcp:sql.example.com,1433;Encrypt=True;TrustServerCertificate=True'
SQL_ADMIN_CREDENTIALS='User Id=sa;Password=your-sa-password'
NABU_DB_PASSWORD='a-new-long-random-password-Aa1'
TUNNEL_TOKEN=eyJh...
```

Then start Nabu from the `deploy` folder:

```bash
docker compose up -d --build
```

### Secrets in files (Docker secrets)

You can keep Nabu's own secrets out of `.env` and give them to the web container as Docker secrets. Nabu reads every
file in `/run/secrets`, where Docker puts secrets, as a setting named after the file, with `__` for each level as in
an environment variable: a file named `Email__Smtp__Password` holds the SMTP password. A line break at the end is
ignored. A file wins over `.env`, `web.env` and `appsettings.json`, so the empty values `docker-compose.yml` passes for
settings you leave out of `.env` do not hide it. Files with a dot in their name are not read as settings.

1. Put each secret in a file of its own in `deploy/secrets` (git ignores that folder), readable by the container's
   user only:

   ```bash
   mkdir -p secrets
   printf '%s' 'your-smtp-password' > secrets/smtp_password
   openssl rand -base64 32 | tr -d '\n' > secrets/encryption_key
   sudo chown 1654 secrets/* && sudo chmod 400 secrets/*
   ```

2. Create `deploy/docker-compose.override.yml` (git ignores it; Docker Compose reads it with `docker-compose.yml`
   by itself) that gives them to Nabu under the settings' names:

   ```yaml
   services:
     web:
       secrets:
         - source: smtp_password
           target: Email__Smtp__Password
         - source: encryption_key
           target: Storage__Encryption__Key
     # Backups and restores read the files too, so they need the encryption key.
     tools:
       secrets:
         - source: encryption_key
           target: Storage__Encryption__Key

   secrets:
     smtp_password:
       file: ./secrets/smtp_password
     encryption_key:
       file: ./secrets/encryption_key
   ```

3. Leave those settings empty in `.env` (`Email__Smtp__Password=`), keeping `Storage__Encryption__Enabled=true`.

The same works for `Authentication__Microsoft__ClientSecret`, `Authentication__OidcProviders__0__ClientSecret`,
`AI__Default__ApiKey`, `HoneyTraps__Cloudflare__ApiToken` and `Storage__AzureBlob__ConnectionString`. The SQL Server
settings (`SQL_SERVER`, `SQL_ADMIN_CREDENTIALS` and `NABU_DB_PASSWORD`) stay in `.env`: Compose itself needs them to build
Nabu's connection strings.

## 4. Create the first account

Check that the services are running (the provision container shows as exited, which is expected):

```bash
docker compose ps -a
```

Until the first account exists, the web server writes a one-time setup code to its log (`setup.sh` shows it for you):

```bash
docker compose logs web | grep -i "setup code"
```

Open the address it shows (`https://nabu.example.com/setup`), enter the code, and create your account and your
workspace. You are the workspace owner.

**If something is wrong**, the logs say which setting:

- `docker compose logs provision`: Nabu could not reach your SQL Server, the administrator's login was refused, or it
  may not create databases or logins. Fix `SQL_SERVER` or `SQL_ADMIN_CREDENTIALS` in `.env` and run
  `docker compose up -d` again.
- `docker compose logs web`: a setting such as the address or email is missing or wrong.
- `docker compose logs cloudflared`: the tunnel's token is wrong, or the server cannot reach Cloudflare. If the
  address shows Cloudflare's "Bad gateway" page, check that the public hostname's service is `http://web:8080`.

## 5. Next steps

- **Invite colleagues:** open **Members** in the top bar and use **Invite someone**. They get an email with a link.
- **Install the browser extension** and point it at your address: see [extension.md](extension.md).
- **Sign in with Microsoft** (optional): see [microsoft-setup.md](microsoft-setup.md).
- **Two-factor sign-in, other identity providers** (Keycloak, Okta, Google, Authentik, ...) **or no passwords at
  all** (optional): see [sign-in.md](sign-in.md).
- **Choose what is hidden in guides** (email addresses, card numbers, your own patterns...) and whether original
  screenshots are kept: open **Redaction** in the top bar, and see [redaction.md](redaction.md).
- **Set honey traps** (optional) that block attackers here and at Cloudflare, and email you: see
  [honey-traps.md](honey-traps.md).
- **Back up every night:** see [below](#every-night).

## Azure SQL Database

Nabu's two databases can be on Azure SQL Database (ADR 0086). Everything else is the same. Azure SQL keeps the
databases' backups itself.

**1. Make the server and the two databases.** Nabu does not create databases on Azure SQL Database, because a
database's service tier sets its price, and that is your choice. With the Azure CLI (or the same in the Azure portal):

```bash
az sql server create --name nabu-sql --resource-group nabu --location westeurope --admin-user nabuadmin --admin-password '<a strong password>'
```

```bash
az sql db create --server nabu-sql --resource-group nabu --name Nabu --edition GeneralPurpose --compute-model Serverless --family Gen5 --capacity 2 --auto-pause-delay 60 --backup-storage-redundancy Local
```

```bash
az sql db create --server nabu-sql --resource-group nabu --name NabuAudit --edition Basic --backup-storage-redundancy Local
```

The tiers above are examples (a serverless database that pauses when unused, and the cheapest tier for the audit log,
which only grows): choose the ones that suit you. Full-Text Search is part of every tier. Keep the names `Nabu` and
`NabuAudit`, or set `NABU_DB_NAME` and `NABU_AUDIT_DB_NAME` in `.env`.

**2. Let the server in.** Allow your Nabu server's public address through the Azure SQL server's firewall:

```bash
az sql server firewall-rule create --server nabu-sql --resource-group nabu --name nabu-docker-host --start-ip-address 203.0.113.10 --end-ip-address 203.0.113.10
```

or, better, reach the server through a private endpoint in the host's virtual network.

**3. Set up Nabu** as in [step 3](#3-get-nabu-and-set-it-up), with the server admin you chose above in the connection
string:

```text
Server=tcp:nabu-sql.database.windows.net,1433;User Id=nabuadmin;Password=...;Encrypt=True;TrustServerCertificate=False
```

The provision container creates Nabu's own login (`nabu_app`) on the server and its users in both databases, with the
same rights as on SQL Server. Azure's certificate is publicly trusted, so it is checked (`TrustServerCertificate=False`),
and Nabu retries when Azure moves a database.

**Backups** keep the files and record the time to restore the databases to: see
[backup.md](backup.md#azure-sql-database).

## Backups and upgrades

Nabu backs itself up: both databases and every stored file ([backup.md](backup.md)):

```bash
docker compose --profile tools run --rm tools backup
```

SQL Server writes the database backups on its own machine, into the folder named by `Backup__SqlServerPath` in `.env`
(for example `/var/opt/mssql/backup` on Linux or `D:\NabuBackups` on Windows; the folder must exist). The stored files
go into the `backups` Docker volume on the Nabu server. Copy both elsewhere, with `deploy/.env` (above all
`Storage__Encryption__Key` if you turned encryption on: without it the files cannot be read). If your database
administrator already backs up the SQL Server, the `Nabu` and `NabuAudit` databases are included in that too; Nabu's
backups are copy-only, so they do not disturb it.

### Every night

A systemd timer backs up at night and keeps two weeks of backups on the Nabu server. Create
`/etc/systemd/system/nabu-backup.service` (with the path of your `deploy` folder):

```ini
[Unit]
Description=Back up Nabu
Requires=docker.service
After=docker.service

[Service]
Type=oneshot
WorkingDirectory=/home/nabu/Nabu/deploy
ExecStart=/usr/bin/docker compose --profile tools run --rm tools backup
ExecStartPost=/usr/bin/find /var/lib/docker/volumes/nabu_backups/_data -maxdepth 1 -name 'nabu-*' -mtime +14 -exec rm -rf {} +
```

and `/etc/systemd/system/nabu-backup.timer`:

```ini
[Unit]
Description=Back up Nabu every night

[Timer]
OnCalendar=*-*-* 02:30:00
RandomizedDelaySec=20m
Persistent=true

[Install]
WantedBy=timers.target
```

```bash
sudo systemctl daemon-reload && sudo systemctl enable --now nabu-backup.timer
```

`systemctl list-timers nabu-backup` shows the next run and `journalctl -u nabu-backup` the last one. Copy
`/var/lib/docker/volumes/nabu_backups/_data` off the server after each run, for example with `rsync` or `rclone` from
another timer: a backup on the same disk does not survive the disk. Remove old `.bak` files from SQL Server's backup
folder the same way, on the SQL Server's machine.

### Upgrading

Read the release notes, back up, then in the `Nabu` folder:

```bash
git pull
```

and in `Nabu/deploy`:

```bash
docker compose up -d --build
```

Database changes are applied when the web server starts (`Database__AutoMigrate=true`, the default).
Version-specific steps are in [upgrading.md](upgrading.md).

## Nabu's commands

Nabu has a few commands for the server's operator: backups, moving files to Azure, workspace files, help for people
who are locked out, and background work that failed. In the Docker image they are run by `nabu`, with the container's
own settings:

```bash
docker compose exec web nabu storage migrate --from LocalDisk --to AzureBlob
```

| Command | What it does | Where to run it |
|---|---|---|
| `backup`, `restore <name> --yes` | Backs up and restores both databases and every stored file ([backup.md](backup.md)) | `docker compose --profile tools run --rm tools backup`: they need the SQL Server administrator, which only the `tools` service is given |
| `storage migrate [--from <store>] --to <store>` | Copies the stored files to Azure Blob storage, or back ([storage.md](storage.md)) | `docker compose exec web nabu ...` |
| `workspace export`, `workspace import` | Workspace files ([workspace-export.md](workspace-export.md)) | `docker compose exec web nabu ...` |
| `user export`, `user erase`, `user reset-2fa`, `user sign-out` | People's data and sign-ins ([upgrading.md](upgrading.md), [sign-in.md](sign-in.md)) | `docker compose exec web nabu ...` |
| `jobs list [--all]`, `jobs retry <ID>`, `jobs retry --failed --yes` | Background work that failed, and trying it again ([below](#background-work-that-failed-nfr-08)) | `docker compose exec web nabu ...` |
| `honey-traps list`, `honey-traps unblock <email or IP address>`, `honey-traps new-token`, `honey-traps test` | Who the honey traps blocked, and letting them back in; a decoy token; a test alert ([honey-traps.md](honey-traps.md)) | `docker compose exec web nabu ...` |
| `keys new-ml-kem <private-key-file> <public-key-file>` | Makes an ML-KEM key pair, to seal stored files post-quantum as well ([post-quantum.md](post-quantum.md)) | `docker compose run --rm --no-deps -v "$PWD/secrets:/keys" web keys new-ml-kem /keys/...` |

`nabu <command>` is the same as `dotnet Nabu.Web.dll <command>`, the image's entry point, so
`docker compose run --rm web <command>` runs a command in a new container when the server is stopped.

## Background work that failed (NFR-08)

Nabu does slow work in the background: making guides from recordings, preparing screenshots, exports, email, webhooks,
and passing events on to the audit log, notifications and webhooks. Each job is tried several times, waiting longer
each time, and survives restarts. A job that fails every time is kept, not lost. To see those:

```bash
docker compose exec web nabu jobs list
```

Each failed job is listed with its ID, type, attempts, when it failed, its workspace and its last error, newest first;
`jobs list --all` first counts the jobs waiting, running and failed, by type. Once what stopped them is fixed (a full
disk, a mail server that turned Nabu away), put one or all of them back in the queue with their attempts reset. The
running server takes them within seconds:

```bash
docker compose exec web nabu jobs retry 01a25ea2-74a7-73a1-badb-e68417fb55cc
docker compose exec web nabu jobs retry --failed --yes
```

The commands end with 0 when done, 1 when the ID is not a failed job, 2 when the command is mistyped, and 3 when some
jobs cannot be tried again because what they were for is gone (the output says which and why). Each job put back is
recorded in the audit log.

The Owners and Admins of a workspace see its work that failed in the last 30 days on its **Dashboard**, with **Try
again**. A recording whose guide could not be made keeps its screenshots for 7 days, so it can be tried again until
then. An event that could not be passed on to the audit log, notifications and webhooks (after about four hours of
tries) is passed on again by itself 6 hours later (`Outbox__RedeliverAfter`), and again after each failure, for up to
30 days after it happened (later, `jobs retry` still can); each of them records it once.

## Reading screenshots (OCR)

To find sensitive data in screenshots ([redaction.md](redaction.md)), Nabu reads them with the Tesseract program, on
your server only. The Docker image includes Tesseract 5 with English. For text in other languages, add their language
data to the image (such as `tesseract-ocr-deu` in `deploy/Dockerfile`), rebuild with `docker compose up -d --build`,
and set `Redaction__Ocr__Languages=eng+deu` in `deploy/web.env`.

Without it, or with `Redaction__Ocr__Enabled=false`, nothing in screenshots is found and only step text is masked; each
workspace's Redaction page says so.

## Settings you may want to change

Most settings have sensible defaults in `src/Nabu.Web/appsettings.json`. Override any of them with an environment
variable in `deploy/web.env` (create it next to `.env`; like `.env`, git ignores it), using `__` for each level, for
example:

| Setting | Default | What it does |
|---|---|---|
| `Authentication__LocalAccounts__AllowSelfRegistration` | `false` | Let people create accounts without an invitation |
| `Authentication__LocalAccounts__Require2fa` | `false` | Everyone who signs in with a password must use two-factor sign-in ([sign-in.md](sign-in.md)) |
| `Authentication__LocalAccounts__Enabled` | `true` | `false` turns passwords off: people sign in with Microsoft or another provider only ([sign-in.md](sign-in.md)) |
| `Audit__ServerWorkspace` | the only workspace | The slug of the workspace (as in `/w/{slug}`) whose Owners also see failed sign-ins that match no account (an address no account has, or someone a sign-in provider vouched for whom Nabu turned away) and the [honey traps](honey-traps.md). With several workspaces and none named, nobody sees them (ADR 0084) |
| `HoneyTraps__Enabled` | `false` | Set honey traps that block attackers and email you; its other settings are in [honey-traps.md](honey-traps.md#settings) |
| `Storage__DeletedGuideRetentionDays` | `30` | Days a deleted guide is kept before it is removed for good |
| `Storage__Provider` | `LocalDisk` | `AzureBlob` keeps screenshots and exports in Azure Storage instead of the `blobs` volume ([storage.md](storage.md)) |
| `Storage__LocalDisk__RootPath` | `/data/blobs` | The folder that holds the files (the `blobs` volume in Docker). `Storage__RootPath` is its old name and still works |
| `Notifications__DigestHour` | `8` | The hour (0 to 23), in each person's own time zone, at which the daily notification digest is emailed |
| `Analytics__ViewRetentionDays` | `90` | Days single readings of guides are kept ([analytics.md](analytics.md)); daily counts are kept as long as the guide |
| `Webhooks__AllowedPrivateHosts__0` (`__1`, ...) | none | Hosts on your own network that webhooks may reach ([api.md](api.md#webhooks-adr-0065)); others must be public addresses. `*` allows every host, the cloud metadata address included |
| `Webhooks__AllowPrivateNetworkTargets` | `false` | `true` lets webhooks reach every address on a private network (10.x, 172.16-31.x, 192.168.x, 100.64-127.x and IPv6 unique local addresses); loopback and link-local addresses, the cloud metadata address among them, still need their host listed |
| `Webhooks__AllowHttp` | `false` | Allow `http://` webhook addresses (messages and signatures would cross the network readable) |
| `Webhooks__DeliveryRetentionDays` | `30` | Days the webhooks' logs are kept |
| `Webhooks__Workers` | `2` | Workers per server that send webhooks and nothing else, so a slow receiver holds up no other work |
| `Outbox__RedeliverAfter` | `06:00:00` | An event not yet passed on to the audit log, notifications and webhooks this long after it happened, and after its delivery last failed, is passed on again ([above](#background-work-that-failed-nfr-08)) |
| `Pages__AllowExternalVideos` | `true` | Let pages show YouTube and Vimeo videos; `false` on servers with no route out, where only uploaded MP4 videos are offered (PAG-02) |
| `Pages__MaxVideoMegabytes` | `90` | The largest video that can be uploaded to a page |
| `Export__PdfEnabled` | `true` | Offer PDF export (needs the Chromium that the image includes; it starts with Nabu and stays running). Word, HTML and Markdown exports need nothing else. |
| `Export__StartChromiumAtStartup` | `true` | Start Chromium a few seconds after Nabu starts, so the first PDF does not wait for it; `false` starts it with the first PDF. |
| `Redaction__Ocr__Enabled` | `true` | Read screenshots on the server to find personal data to blur (Tesseract, included in the image; nothing leaves the server). `false` masks step text only ([redaction.md](redaction.md)) |
| `Redaction__Ocr__Engine` | `Tesseract` | The OCR program; `None` turns OCR off, as `Redaction__Ocr__Enabled=false` does |
| `Redaction__Ocr__Languages` | `eng` | Tesseract languages, joined with `+` (such as `eng+deu`); each needs its language data installed in the image |
| `Redaction__Ocr__TessdataPath` | none | A folder of Tesseract language data (`eng.traineddata`...) to use instead of the data installed with Tesseract |
| `Telemetry__Enabled`, `Telemetry__OtlpEndpoint` | `false`, none | Send traces, metrics and logs to an OpenTelemetry collector ([observability.md](observability.md)) |
| `Identity__Password__RequiredLength` | `12` | Minimum password length for local accounts (at least 8); no upper case, digits or symbols are required, and guessable passwords are turned down ([sign-in.md](sign-in.md#passwords)) |
| `Identity__Password__BlockListPath` | none | A text file of more passwords and words to turn down, one on each line |
| `Identity__Password__BreachedPasswordCheck__Enabled` | `false` | Turn down passwords found in Have I Been Pwned's breach list. Sends the first 5 characters of each new password's SHA-1 hash to `api.pwnedpasswords.com`; accepts the password if the service does not answer ([sign-in.md](sign-in.md#breached-passwords)) |
| `Identity__Sessions__IdleTimeout` | `14.00:00:00` | A sign-in not used for this long ends ([sign-in.md](sign-in.md#sessions-and-signing-in-again)) |
| `Identity__Sessions__AbsoluteLifetime` | `30.00:00:00` | A sign-in ends this long after it began, however much it is used |
| `Identity__Sessions__ReauthenticationWindow` | `00:15:00` | Signing other browsers out, creating tokens and changing sign-in methods need a sign-in this recent |
| `Hsts__IncludeSubDomains` | `true` | HSTS (a year) covers subdomains too; set `false` if sites under your domain are still served over HTTP |
| `RateLimiting__ShareLinkPermitLimit` | `600` | Share-link page views a minute from one address |
