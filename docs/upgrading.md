# Upgrading Nabu (DEP-13)

Nabu upgrades in place: the new version changes the database when it starts, and nothing you made is lost. Database
changes only ever go forward, so **back up before you upgrade**: going back to an older version means restoring the
backup.

## Every upgrade

1. **Read the release notes** of every version between yours and the new one, and the version notes below. Some
   versions need a setting or a one-off step.
2. **Back up**, together:
   - the databases and the files: from v0.5, `docker compose --profile tools run --rm tools backup` writes both
     databases and every stored file to the `backups` volume ([backup.md](backup.md)). Before v0.5: the
     `nabu_sqldata` Docker volume, or a `BACKUP DATABASE Nabu` from SQL Server, and the `nabu_blobs` volume (or your
     blob storage);
   - `deploy/.env`, and above all `Storage__Encryption__Key` if encryption at rest is on.
3. **Get the new version.** From the `Nabu` folder: `git fetch --tags`, then `git checkout v<version>` (or
   `git pull` to follow `main`).
4. **Start it.** From the `deploy` folder:

   ```bash
   docker compose up -d --build
   ```

   With `Database__AutoMigrate=true` (the default), the web server applies the database changes when it starts. If
   you turned that off, run the changes first with the new image:

   ```bash
   docker compose run --rm web --migrate-only
   ```

5. **Check** that `docker compose ps` shows both services healthy, then sign in. Some changes (for example moving
   images to new storage keys) continue in the background for a while after the start; the server works normally
   meanwhile.

## Moving to your own SQL Server and a Cloudflare Tunnel (ADR 0088)

The `deploy` folder now installs Nabu one way only: with its databases on **your own SQL Server**, given as a
connection string, and reached through a **Cloudflare Tunnel** ([install.md](install.md)). The SQL Server container
(the `sqlserver` service and its `nabu_sqldata` volume), the Nginx option, the Azure SQL Compose file, the Entra
certificate overlay, the air-gapped Compose file and the Windows Server (IIS) scripts are gone. `git pull` does not
move your data by itself: an install made with the old files needs these steps, once.

**With the SQL Server container** (the old default):

1. **Back up with the version you run now**, before you pull anything:
   `docker compose --profile tools run --rm tools backup`. Keep `deploy/.env` too.
2. **Prepare your SQL Server** ([install.md](install.md#your-sql-server)): 2019 or later, reachable from the Nabu
   server, with Full-Text Search if you can. A database backup restores only on the same SQL Server version or a newer
   one, and the container ran SQL Server 2025 (`docker image ls nabu-sqlserver-fts` shows which): restore onto
   SQL Server 2025 or later. To move to Azure SQL Database instead, use a BACPAC
   ([backup.md](backup.md#azure-sql-database)).
3. **Copy the database backups** to a folder on that SQL Server that its service account can read and write, for
   example `/var/opt/mssql/backup`: the two `.bak` files of your backup are in
   `/var/lib/docker/volumes/nabu_backups/_data/` (`nabu-<date>-Nabu.bak` and `nabu-<date>-NabuAudit.bak`).
4. **Get the new version** (`git pull`), then in `deploy`, put the old settings aside and write new ones:

   ```bash
   mv .env .env.old && ./setup.sh --no-start
   ```

   Give your SQL Server's administrator connection string and the tunnel's token, and answer **n** to encryption.
   Then copy from `.env.old` into `.env`: `Storage__Encryption__Enabled` and `Storage__Encryption__Key` (the same key,
   or the stored files cannot be read), any `Authentication__Microsoft__` and `Email__` settings you had, and add
   `Backup__SqlServerPath=` with the folder of step 3. `web.env` is kept as it is.
5. **Restore** onto your SQL Server. The stored files and the backup's folder are still in the `nabu_blobs` and
   `nabu_backups` volumes, which keep their names:

   ```bash
   docker compose build && docker compose --profile tools run --rm tools restore nabu-<date> --yes
   ```

   The restore creates both databases and Nabu's own login on your SQL Server.
6. **Start Nabu**, which also removes the old SQL Server container:

   ```bash
   docker compose up -d --remove-orphans
   ```

   Sign in and check your guides. The old `nabu_sqldata` volume stays until you remove it
   (`docker volume rm nabu_sqldata`): keep it until you are sure.

**With the Azure SQL Compose file**, the databases are already on your server: in step 4, give the Azure SQL server
admin's connection string (`Server=tcp:<server>.database.windows.net,1433;User Id=<admin>;Password=...;Encrypt=True`),
keep `NABU_DB_NAME` and `NABU_AUDIT_DB_NAME` if you set them, and skip the restore: `docker compose up -d --build`.

**With Nginx**, create a Cloudflare Tunnel ([install.md](install.md#2-create-the-cloudflare-tunnel)) for the same
address and point your DNS at it instead of the proxy. Nabu no longer joins the proxy's Docker network.

**With an Entra certificate** for Microsoft sign-in, create a client secret instead
([microsoft-setup.md](microsoft-setup.md#2-give-nabu-a-client-secret)) and set it in `.env`.

**On Windows Server (IIS)**, the install keeps running as it is, but there is no script to upgrade it any more: move
to Docker with a backup and restore ([backup.md](backup.md#restoring), "Another server").

## Version notes

Read the section for the version you run now: [v0.5 to v1.0](#from-v05-to-v10) or [v0.1 to v1.0](#from-v01-to-v10).

### From v0.5 to v1.0

v1.0 adds the editor's version history, approvals, pages, AI help, Word and HTML exports, link passwords and embeds,
analytics, webhooks, branding in the app and security hardening. For a v0.5 install the upgrade is
[every upgrade](#every-upgrade): back up, get the new version, start it. Everything below is also in the v0.1 notes
further down, which give the details.

**Before you start.**

1. **Back up** with `docker compose --profile tools run --rm tools backup` (on Windows,
   `.\Invoke-NabuCommand.ps1 backup`), and keep `deploy/.env` and `Storage__Encryption__Key` with it. The database
   changes below go forward only: going back to v0.5 means restoring this backup.
2. **Take the new Compose files and `deploy/sqlserver` with the new version** (`git checkout v1.0.0` does). If your
   install still runs SQL Server 2022 (`docker image ls nabu-sqlserver-fts`), the new `sqlserver` image is SQL Server
   2025: it upgrades both databases to its own format the first time it starts, which cannot be undone (see
   **SQL Server 2025 in the Docker install** below).
3. **Remove `Features__Approvals`, `Features__Pages`, `Features__Ai` and `Features__DesktopUpload`** from `.env`,
   `web.env` or your settings if you set them. They are gone: approvals, pages and the Windows desktop recorder's
   uploads are always there, and AI is `AI__Enabled`.
4. **Behind your own Nginx or Nginx Proxy Manager**, raise `client_max_body_size` to `100m`: pages take videos of up
   to 90 MB. A proxy or firewall that lets only known paths or file types through must also let through `.woff2`
   (the Inter font, which Nabu now serves itself) and `/brand/{colour}.css` (the workspace's colour sheets).
5. **Windows Server:** run the new `Install-Nabu.ps1` over your install, as for every upgrade
   (the Windows Server guide, since removed: see [Moving to your own SQL Server and a Cloudflare Tunnel](#moving-to-your-own-sql-server-and-a-cloudflare-tunnel-adr-0088)). It now keeps Nabu's ordinary settings in
   `appsettings.Production.json` next to the app and moves them out of the application pool, where only the secrets
   stay, and it installs Playwright's Chromium for PDFs when the server has no Edge (or with `-InstallChromium`).

**The databases.** Nabu's own login and the audit database came with v0.5 (ADR 0023) and do not change: no new login,
database or password, and `db provision` (the `provision` container) has nothing new to do. When the web server
starts (or with `--migrate-only` first), it applies the v1.0 migrations, from `Callouts` to `HoneyTraps`. Most add
empty tables or columns. These touch existing rows, and take longer on a large install:

- `GuideSearchText` fills a new column with every word of each guide (a few seconds per 10,000 guides). At the next
  start the full-text index moves to it and SQL Server indexes every guide again in the background: for a few minutes
  on a large library, a search may miss guides.
- `StepPageHost` adds the host name of each step's page to `Steps` as a stored computed column, with an index: SQL
  Server works it out for every step as the migration runs, which takes a while with millions of steps.
- `GuideAndPageLanguage` gives every guide its owner's language (English when the owner never chose one).
- `Analytics` starts every workspace at **Count views, without names**, and `WorkspaceCredit` turns on "Made with
  Nabu" on shared guides for every workspace. Owners and admins change both in the workspace settings.
- `AdminScopeAndPageScopesForGuideTokens` renames the token scope `workspace:admin` to `admin` and gives tokens with
  the guide scopes the page scopes, which the guide scopes no longer reach (see **Token scopes** in the v0.1 notes).

`JobWorkspace` adds an empty `WorkspaceId` column to `Jobs` and two small filtered indexes; it changes no row. Events
whose delivery failed for good in the 30 days before the upgrade are delivered again in the first hours after it, once
each (see **Background work that failed** in the v0.1 notes). `HoneyTraps`, the last, adds two empty tables.

Back up the audit database with Nabu's database, as since v0.5; `backup` does both.

**Storage.** Nothing changes in where files are kept: local disk or Azure Blob storage, as in v0.5. New files (videos
and files on pages, versions' screenshots, Word and HTML exports) go to the same store; versions share screenshots with
their guide, so they add little. PDFs are now printed by one Chromium that starts with Nabu and stays running: allow
about 150 MB of memory for it (`Export:StartChromiumAtStartup=false` starts it with the first PDF instead).

**Settings.** Everything new is off, or behaves as v0.5 did, unless you set it
([install.md](install.md#settings-you-may-want-to-change)):

| Setting | Default | What it does |
|---|---|---|
| `AI__Enabled` | `false` | AI help. Off: no AI control is shown and no AI call is made. To use it, set a provider in `AI__Default__...` (the key as `AI__Default__ApiKey`), then turn it on in each workspace ([ai.md](ai.md)) |
| `Analytics__MaxMode` | `Identified` | The most any workspace may record about who reads guides ([analytics.md](analytics.md)); `Off` turns analytics off for the server |
| `Pages__AllowExternalVideos` | `true` | YouTube and Vimeo videos on pages; `false` on servers with no route out |
| `HoneyTraps__Enabled` | `false` | Honey traps, which block attackers and email you; `HoneyTraps__Alerts__To` says whom ([honey-traps.md](honey-traps.md)) |
| `Webhooks__AllowedPrivateHosts__0` and other `Webhooks__...` | none | Webhooks reach public `https://` addresses only, unless you list your own hosts ([api.md](api.md#webhooks-adr-0065)) |
| `Identity__Password__RequiredLength` | `12` | Passwords no longer need upper case, digits or symbols; guessable ones are turned down. Your own `Identity__Password__Require...` settings still apply |
| `Identity__Sessions__AbsoluteLifetime` | 30 days | A sign-in now ends 30 days after it began; older ones end at the upgrade |
| `Hsts__IncludeSubDomains` | `true` | HSTS now covers subdomains for a year: set `false` first if Nabu is served from your bare domain and other sites under it are still HTTP |
| `SecretFiles__Path` | `/run/secrets` | Secrets can now also come from files, such as Docker secrets ([install.md](install.md#secrets-in-files-docker-secrets)) |

Some settings take new names: `Storage:LocalDisk:RootPath`, `Storage:AzureBlob:AccountUrl` and `Telemetry:*` (the old
names still work, with a warning in the log), and other sign-in providers can be listed in
`Authentication__OidcProviders__0__...`. See **Settings with new names** and **Security and administration** below.

**For API clients.** Version 1 of the API only grows; `apiMinorVersion` goes from 2 to 6. The v0.1 sharing calls
(`/api/v1/guides/{id}/shares`) are deprecated in favour of `/access` and say so in their headers; they keep working.
Steps can be callouts, exports can be `Word` and `Html`, and there are new calls for versions, reviews, pages,
analytics, webhooks, the workspace's members and the trash ([api.md](api.md), [api-versioning.md](api-versioning.md)).
API calls over plain HTTP now get `400` instead of a redirect. The token scope `workspace:admin` is now `admin`, and
the guide scopes no longer reach pages: existing tokens are given the page scopes, so they keep working (see **Token
scopes** in the v0.1 notes).

**For people.** Everyone may have to sign in again once (cookies now carry the `__Host-` prefix, and sign-ins older
than 30 days end). The browser extension needs no update for this server, but the updated one records in frames that
load later, pauses on blocked sites and can capture a step for the editor (ADR 0076).

### From v0.1 to v1.0

**Nabu gets its own database login and an audit database (ADR 0023).** v0.1 signed in to SQL Server as `sa`. From now
on Nabu uses its own login, `nabu_app`, which owns Nabu's database and may only add and read entries in a new, separate
audit database (`NabuAudit`). The web server refuses to start if it could change the audit log.

With Docker Compose:

1. Add a new line to `deploy/.env` with a strong password that is different from the `sa` password (same rules; avoid
   `;`, quotes and `$`):

   ```dotenv
   NABU_DB_PASSWORD=...
   ```

   The old `ConnectionStrings__Default` line in `.env` is no longer used; you can delete it. If `NABU_DB_PASSWORD` is
   missing, `docker compose up` stops with a message naming it.
2. Start as usual (`docker compose up -d --build`). A one-off `provision` container creates the login, gives it your
   existing `Nabu` database and creates the audit database, then the web server starts. It runs before every start
   and changes nothing the second time. To change the password later, change it in `.env` and run
   `docker compose up -d` again.

Without Docker (for example on Windows Server), run the provisioning once with the new version, as a SQL Server
administrator, then point Nabu at its own login:

```bash
ConnectionStrings__Admin="Server=...;User Id=sa;Password=...;TrustServerCertificate=True" \
ConnectionStrings__Default="Server=...;Database=Nabu;User Id=nabu_app;Password=<new password>;TrustServerCertificate=True" \
ConnectionStrings__Audit="Server=...;Database=NabuAudit;User Id=nabu_app;Password=<new password>;TrustServerCertificate=True" \
dotnet Nabu.Web.dll db provision
```

Then set `ConnectionStrings__Default` and `ConnectionStrings__Audit` (not `Admin`) for the running server. Run the same
command again after each upgrade: it applies any change to the audit database's schema, which the running server
cannot do itself.

Back up the audit database together with Nabu's database from now on.

**Screenshots move to content-addressed storage (ADR 0027).** After the first start, a background job copies each
step's screenshot to a key made from its contents (`sha256/…`), checks the copy, and points the step at it; identical
screenshots are then stored once. Smaller copies for phones and the library are rebuilt in the background too
(ADR 0028). Nothing to do: Nabu works normally meanwhile, and an editor who has a guide open while its images move
may be asked once to reload. The old files are deleted by the daily clean-up a day or two later, so the storage
volume briefly holds both; make sure it has room for one extra copy of your screenshots. Deleted steps and guides
now free their space a day or two after they are purged rather than at once.

**Languages and colour modes (ADRs 0029, 0030).** Nothing to do. Dates now follow each person's chosen culture and
time zone everywhere, including emails and exports. People who already have an account keep the light look; they
can choose dark, or to follow their device, in the menu under their name. New accounts follow their device.

**Folders and permissions (ADR 0025).** The upgrade moves every guide into its owner's personal space and turns every
share into a grant of the same level, so nobody can see or do more or less than before. Nothing to do. The old
`GuideShares` table is kept, unused, for one release.

**The library: folders, tags, favourites and the trash (ADRs 0026, 0031).** Nothing to do. Guides deleted before the
upgrade now appear in the trash (Library → Trash) and can be restored until their time there ends; they were
invisible before. `Storage:DeletedGuideRetentionDays` (30 by default) keeps working: it is now the number of days
deleted guides and folders stay in the trash for every workspace whose admins have not chosen their own under
Workspace settings → Trash. Deleted items are now removed by a trash purge that runs with the hourly maintenance; the
storage clean-up only sweeps files. Archived guides are left out of the library unless someone filters for them.

**Bulk actions (ADR 0032).** Nothing to do for most installs. Their progress uses a new SignalR hub at
`/hubs/bulk-actions`; the reverse-proxy examples in `docs/install.md` already pass WebSockets on every path, but a
proxy set up to upgrade only `/hubs/exports` must add it (pages fall back to polling otherwise). Bulk export zips are
kept under `exports/bulk/` for a day. Two new settings limit how often one person starts bulk actions:
`RateLimiting:BulkActionPermitLimit` (20) per `RateLimiting:BulkActionWindow` (10 minutes). In v1.0 the library's
**Access** button replaces **Share**: it gives a person or a team View, Comment, Edit or Manage on the selected
guides, pages and folders, or takes it away (`GiveAccess` and `RemoveAccess` in the API; `Share` and `Unshare` still
work). The migration `BulkAccessChanges` adds two empty columns to `BulkActions`.

**Auto zoom and sections in new guides (ADR 0033).** Workspaces that already exist keep making guides as before:
an admin turns on auto zoom under Workspace settings → New guides, after which each screenshot of a newly recorded
guide starts cropped around what was clicked (the whole screenshot is kept, and editors can change the crop). New
workspaces have it on. Recordings that move between pages now get section headings; guides that already exist are
unchanged. Each new guide also keeps that crop as a suggestion (`suggestedCrop` in the step's view, which is now
version 3), auto zoom on or off: a button in the editor applies it, or shows the whole screenshot again. Steps made
before keep their views and have no suggestion; no migration.

**Teams, access levels and guests (ADR 0025).** Nothing to do. Admins find a new Teams page; people who manage a
folder or a guide give people and teams View, Comment, Edit or Manage through its share dialog, and Guests can now be
invited. Shares made before keep their level. A Guest's home is **Shared with you** (`/w/{slug}/shared`), the guides
and pages shared with them; the library, its search, the folder tree, the trash and the member list answer 404 to
them, in the browser and in the API (`GET /api/v1/guides`, `/api/v1/pages` and `/api/v1/folders` included). The tag
list and the favourites routes of the API stay open to them, limited to what is shared with them.

**Workspace addresses (ADR 0034).** Nothing to do. The library moves from `/` to `/w/{slug}`, the trash to
`/w/{slug}/trash`, and the members, teams, settings and tags pages to `/w/{slug}/members`, `/w/{slug}/teams`,
`/w/{slug}/settings` and `/w/{slug}/tags`. Each workspace gets its slug from its name at the first start of the new
version ("Acme Expenses" becomes `acme-expenses`, a second "Acme" `acme-2`); the log says how many were given, and
Workspace settings shows the address. Slugs never change: renaming a workspace keeps its address. Old bookmarks keep
working: they redirect to the same page of the person's current workspace and are not cached. Guide, editor and share
links do not change. A form left open in a browser during the upgrade asks to be reloaded when it is sent. A reverse
proxy that forwards only some paths must add `/w/` (the examples in `docs/install.md` forward everything). The
workspace switch moves from the user menu to the navbar. API clients are unchanged: without the `X-Nabu-Workspace`
header, the current workspace is the last library or admin page the person opened. Running with `--migrate-only`
gives no slugs; the next start, or the first use of a workspace, does.

**Deactivating members (ADR 0035).** Nothing to do: nobody is deactivated by the upgrade. Owners and admins find
Deactivate and Reactivate on the members page. Each request that carries a sign-in cookie now makes one more small
database lookup (by primary key), so that a deactivated account is signed out at once rather than within five minutes.

**Microsoft credentials (ADR 0039).** Nothing to do, but two things are worth doing. Set
`Authentication__Microsoft__ClientSecretExpiresOn` in `deploy/.env` to the day your client secret expires (the Entra
admin centre shows it, as `YYYY-MM-DD`): owners and admins are then warned on screen from 30 days before and by email
every day from 7 days before. And if your organisation prefers certificates, the app registration can now use one
instead of the secret; `docs/microsoft-setup.md` (step 2) explains how, including the new
`deploy/docker-compose.entra-certificate.yml` overlay. Setting both a secret and a certificate is refused at start.

**Two-factor sign-in, other identity providers and servers without passwords (ADR 0036).** Nothing to do: the
upgrade asks nobody for anything new. People who sign in with a password find **Two-factor sign-in** in their profile.
Owners and admins can require it for their workspace (Workspace settings), and `Authentication__LocalAccounts__Require2fa=true`
requires it on the whole server; members who sign in with a password are then asked to set it up the next time they
open the workspace. Whoever runs the server can turn it off for someone who has lost both their phone and their
recovery codes: `docker compose exec web dotnet Nabu.Web.dll user reset-2fa someone@example.com`. Sign-in with other
OpenID Connect providers (Keycloak, Okta, Google, Authentik, ...) is new and optional; see `docs/sign-in.md`. On a
server with local accounts turned off (`Authentication__LocalAccounts__Enabled=false`), the password pages now answer
404 instead of showing an empty page, and the server refuses to start unless Microsoft or another provider is set up,
so check `docker compose logs web` after upgrading such a server. `deploy/web.env` is now ignored by git, like
`deploy/.env`, because it may hold a provider's client secret.

**Everyone signs in again once (ADR 0038).** Sign-in sessions are now kept in the database (`UserSessions`), and the
sign-in cookie holds only a session's ID. Cookies from before hold the whole sign-in instead, so after the upgrade
everyone is asked to sign in again, once; nothing else is lost, and the browser extension stays signed in. Each
request with the sign-in cookie makes one more small lookup by primary key. People find their signed-in browsers and
browser extensions in the menu under their name, **Signed-in devices**, and can sign any of them out. Changing a
password, or turning two-factor sign-in on or off, now signs out every other browser at once, and a password reset
signs out all of them.

**Personal access tokens and workspace API keys (ADR 0037).** Nothing to do. People can make tokens for the API in the
menu under their name, **Personal access tokens**; owners and admins make workspace API keys on the new **API keys**
page next to Teams. Scripts send them as `Authorization: Bearer nabu_pat_…` (or `nabu_key_…`) to `/api/v1`; a reverse
proxy must pass the `Authorization` header on `/api`, as the extension already needs. Each key acts as a member of its
own, named after the key: it owns the guides it makes and appears in share dialogs as an API key, but not on the
Members page. Two new settings limit how often one token or key calls the API: `RateLimiting:ApiTokenPermitLimit` (600)
per `RateLimiting:ApiTokenWindow` (1 minute).

**Password reset emails are limited (SEC-11).** An account now gets at most three reset emails an hour
(`RateLimiting:PasswordResetEmailPermitLimit`, `RateLimiting:PasswordResetEmailWindow`); further requests get the usual
answer and send nothing.

**Comments (ADR 0040).** Nothing to do. People who can comment on a guide (the Comment level or above) find a
**Comments** button in the viewer and the editor, and a comment button on each step in the viewer. Comments are kept in
the main database with the guide, go with it when it is purged, and are not in exports. Comment text is Markdown-lite,
rendered and sanitised by Nabu itself: no new library and nothing sent elsewhere.

**Notifications (ADR 0041).** Nothing to do: the upgrade tells nobody about anything that happened before it. A bell in
the navbar shows each person's notifications: mentions, replies in their threads, comments on their guides, access
given to them, and guides given to them. On **Notifications** (in the menu under their name, and linked from every
notification email), each person chooses for each kind whether it is emailed at once, in a daily digest, or never.
Mentions and guides given to someone are emailed at once by default; the rest go in the daily digest. Email goes
through the provider you already set up (Graph or SMTP); people without a confirmed email address see the bell only.
The daily digest goes out within the hour after `Notifications__DigestHour` (8 by default, 0 to 23), in each person's
own time zone from their profile. The bell uses WebSockets, like export progress (`/hubs/notifications`), so a reverse
proxy must pass WebSocket upgrades there too; without them it checks once a minute. Each page shown to a signed-in
person makes one more small database query (the unread count).

**Transferring a guide (ADR 0041).** Nothing to do. A guide's owner, and workspace owners and admins, find **Transfer
ownership** on the owner's row of the guide's share dialog. The new owner must be an editor, admin or owner. A guide in
the previous owner's personal space moves to the new owner's. The previous owner can still edit it, unless they are an
owner or admin. The transfer is in the audit log (`item.ownership_transferred`).

**Finding and blurring personal data (ADRs 0042, 0043).** Nothing to do with Docker: the image now includes Tesseract
(`tesseract-ocr` and its English data), which reads screenshots on the server; nothing is sent elsewhere. When a guide
is made from a recording, or a screenshot is added to a step, Nabu blurs what looks like email addresses, phone numbers,
card numbers, IBANs, national ID numbers and API keys, and masks the same in the text of recorded steps. Without
Docker, install Tesseract 5 (`apt install tesseract-ocr tesseract-ocr-eng`); without it Nabu logs a warning and masks
step text only. Screenshots already in guides are not read again.

**What editors see (ADR 0043).** Editors no longer receive the stored screenshot: the editor shows each screenshot
with everything blurred drawn in, so nobody but the workspace's owners and admins can see under a blur, the editor's
own blurs included. Blurred areas can still be moved, removed or (for what Nabu found) kept until the review of the
screenshot ends: when someone chooses **Finish review**, when the guide is published, or after the workspace's review
time (7 days by default). Then they become part of the screenshot. Owners and admins can open the original screenshot
from the API; each time is in the audit log (`image.original_viewed`). Each workspace keeps originals for its owners and
admins, as before; an admin can choose to keep none, which deletes those kept. Screenshots blurred before the upgrade
wait for **Finish review** or publishing, unless the workspace stops keeping originals.

**Redaction settings (ADR 0042).** Nothing to do: existing workspaces keep the defaults (every detector on, the US, UK
and Spanish national ID formats, originals kept for owners and admins, a 7-day review time). Owners and admins find a
**Redaction** page in the Administration menu, where they choose the detectors, the originals policy and the review
time, and add rules of their own (up to 100): .NET regular expressions, CSS selectors for the browser extension's strict
mode (from a later version) and window names for the desktop recorder. Switching a workspace to **Keep no original**
deletes the originals already kept, at once and for good; the page says how many and asks for confirmation. Back up the
blob store first if you may want them. Each pattern has 250 ms per piece of text, so try new ones in the page's tester.
The redaction API is at `/api/v1/workspace/redaction` and needs the new `admin` token scope.

**Administration, the audit log and sharing policies (ADR 0044).** Nothing to do. The admin pages move into one
**Administration** menu in the navbar, with two new ones: a **Dashboard** (members, guides, the space screenshots take,
recent activity) and the **Audit log**, which reads the audit database set up by `db provision` (ADR 0023): filtered by
dates, person and kind of event, and downloaded as CSV. A workspace's log includes its members' sign-ins and account
changes. The workspace settings gain **Sharing outside the workspace**: links that anyone can open, and guests, can each
be turned off; both stay on after the upgrade. Turning either off keeps the links and the guests' access, which come
back when it is turned on again. In v1.0 the log can also be filtered by one action (on the page, and with `action`,
an event name such as `guide.deleted`, in the API), and saving or deleting a workspace page template is in it
(`page_template.saved`, `page_template.deleted`).

**People's data (ADR 0044).** Nothing to do. Everyone can download their own data, and delete their account once they
own no guides, from their profile. A workspace's owner can erase the data of a member who was deactivated there and
belongs to no other workspace. The server's operator can do both from the command line:
`dotnet Nabu.Web.dll user export someone@example.com data.zip` and
`dotnet Nabu.Web.dll user erase someone@example.com --yes` (with Docker Compose, `docker compose exec web dotnet
Nabu.Web.dll ...`). Erasing cannot be undone: the account is kept, anonymised and locked, because guides and the audit
log refer to it. In v1.0 an erased person's comments stay, under "Deleted user #id", instead of being cleared; owners
and admins can download a member's data from the Members page (for someone in no other workspace); an owner can
deactivate and erase a member in one step; and the audit log names who downloaded someone's data.

**Storage, backups and monitoring (ADRs 0050, 0051, 0053).** Nothing to do; each is there when you want it.

- Files can be kept in Azure Blob storage (`Storage__Provider=AzureBlob`), signed in with the server's Azure identity
  or a connection string. `storage migrate --from LocalDisk --to AzureBlob` copies an existing install's files
  across, and can run while the server runs ([storage.md](storage.md)); `--from` is optional, and must name the store
  the server uses. The image has a `nabu` command for this and Nabu's other commands
  (`docker compose exec web nabu ...`, [install.md](install.md#nabus-commands)).
- `backup` and `restore <name> --yes` write and put back both databases and every file. The Compose file gains a
  `tools` service, which starts only when asked (`docker compose --profile tools run --rm tools backup`), and a
  `backups` volume ([backup.md](backup.md)). Pull the new Compose file with the new version. A backup's manifest holds
  the SHA-256 of every file and of both database backups, and `restore` checks them all before it changes anything;
  a backup made before checksums is checked by its number of files and their size.
- `workspace export <slug> <file>` and `workspace import <file> --owner <email>` move one workspace, with its
  layers, permissions and comments, to another server or beside the others ([workspace-export.md](workspace-export.md)).
- OpenTelemetry traces, metrics and logs can be sent to a collector you run; nothing is sent until
  `Telemetry__Enabled=true` ([observability.md](observability.md)).
- The secrets check in CI (and `eng/check-config-secrets.py`) now also refuses a committed storage connection string,
  account key or shared access signature.
- Nabu installs on Windows Server with IIS from one script, which also upgrades it (the Windows Server guide, since removed by ADR 0088;
  ADR 0052). The release gains `nabu-<version>-win-x64.zip`, `Install-Nabu.ps1` and `Invoke-NabuCommand.ps1`. A
  workspace can no longer get the address `/w/bin` (IIS never serves it); an existing one keeps it.
- On Windows, IIS now answers Nabu only on `127.0.0.1` or an internal address (`-BindingAddress`), and people come in
  through `cloudflared` as a Windows service or a reverse proxy, with `-ProxyMode` so that Nabu sees their addresses.
  A site installed with an earlier script keeps answering on every address, with a warning, until you run the script
  with `-BindingAddress` (the Windows Server guide, since removed). The script also applies
  the database changes itself (`--migrate-only`) before it starts the site.
- The Windows script now sets up email, which Nabu needs to start: `-SmtpHost` (with `-EmailFrom`, and
  `-SmtpUsername`/`-SmtpPassword` if your mail server needs them), or sign-in with Microsoft with `-EmailFrom` naming
  the mailbox that sends through Microsoft Graph. An upgrade keeps the email settings you added to the application
  pool yourself.
- On a server without internet access, load the images from a file (the air-gapped install, since removed by ADR 0088;
  ADR 0054); nothing else changes.

**The browser extension records more, and loses nothing (ADR 0045).** The migration `RecordingApiV11` adds columns
to `Recordings` and `RecordingEvents` and two filtered unique indexes; no existing row changes, and a recording a v0.1
extension started before the upgrade can still be finished after it. `/api/v1/server-info` reports `apiMinorVersion: 1`:
new extensions then use recording API v1.1 (each step sent with its own id, screenshots over 2 MB in 1 MB pieces,
key presses, tab switches and screenshots on request as steps); with an older server they fall back to the v0.1 calls
without the new kinds of step, and v0.1 extensions keep working with this server. Recordings waiting to upload stay in
the person's browser, and are retried until the server has them; uninstalling the extension or clearing its data
deletes them. The extension asks for two more permissions, `alarms` and `unlimitedStorage`, which show no prompt
(organisations that allow-list extension permissions by policy must allow them), and has three keyboard shortcuts:
Alt+Shift+R to start or stop, Alt+Shift+S for a screenshot step and Alt+Shift+Z to delete the last step (changed at
`chrome://extensions/shortcuts`). PUT requests to the recording API now count towards `RateLimiting:RecordingPermitLimit`
(600 a minute per person by default); raise it if very large recordings upload slowly.

**Frames, site lists, strict mode, Firefox and the side panel (ADRs 0046 to 0049).** Nothing to do on the server:
there is no database change. The Redaction page gains **Recording in the browser** with **Require strict mode** (off
for every workspace) and two rule kinds, **Blocked site** and **Allowed site**, which count towards the 100 rules a
workspace may have. `/api/v1/server-info` reports `apiMinorVersion: 2`. The new extension records in frames and web
components, follows site lists, blurs CSS selector rules and, in strict mode, sensitive data on the computer before
upload; with an older server it records as before. It asks for two more permissions: `webNavigation` (its warning is
the one `tabs` already gives) and, in Chrome and Edge, `sidePanel` (no prompt). Organisations that allow-list
extension permissions must allow them. Until an updated extension has read a workspace's recording policy once, it
records into that workspace in strict mode. Firefox 142 or later is supported: add
`Authentication__Extension__RedirectUris__<n>=https://641f41350b3c807305bc652e76e01a79d58f7dc4.extensions.allizom.org/`
(or the address the extension's settings show for your own build). A workspace file exported with site rules cannot be
imported into an older server.

**Frames, blocked sites, side panel addresses and Capture for a step (ADR 0076).** Nothing to do on the server: no
database change and no new setting. While recording, the updated extension also records in frames that load later and
frames a page makes itself; a click into a frame it cannot reach becomes a step marked for review (`frameNotReached` on
recording API events and on steps in the guide API), and Enter that submits a form is a step (`submits`). On a site
Nabu never records, recording pauses itself and the page shows a banner saying why. `GET /api/v1/guides` takes `site`
(a host name or a page's address) and marks guides with a step on that page (`onPage`); the side panel sends the
page's address only when the person chooses it in the extension's settings. The editor's step menu gains **Capture
for step N**, which needs the updated extension, signed in to this server; without it, the menu item explains how to
get it. The extension asks for no new permission. Older extensions keep working with this server, and the updated
extension with an older one.

**Annotations (ADR 0055).** Nothing to do. The image editor gains a toolbar for arrows, rectangles, ellipses, lines,
freehand drawing, text labels, numbered badges and spotlights, with colours, three sizes and high-contrast presets.
Annotations are stored with the step's other layers; existing screenshots, views and renditions do not change. Their
text is set in Inter, which Nabu now ships (`wwwroot/fonts/inter`, and inside the server for its renderer), so there is
nothing to install and no font is fetched from the internet. A reverse proxy or firewall that filters file types must
let `.woff2` through.

**Undo, redo and keyboard shortcuts in the editor (ADR 0056).** Nothing to do. The editor gains Undo and Redo buttons
(`Ctrl+Z`, `Ctrl+Shift+Z` and `Ctrl+Y` outside text boxes, `⌘` on a Mac) for text edits, moves, deletes, added steps
and image changes made since the page was opened, `Ctrl+S` to save at once, `Alt+↑`/`Alt+↓` to move a step, and `?`
for the list of shortcuts. In the image editor the arrow keys move the selected box. Changing the guide's status,
and replacing or removing a screenshot, can be undone too (screenshots within the hour, through a token the server
seals; no migration). Removing a screenshot no longer asks first: its message offers Undo. Pasting an image on a step
that has a screenshot replaces it (EDT-10). When a step has the focus, but not its text, single letters act on it
(`N` new step, `D` duplicate, `Delete` delete, `M` merge, `S` split, `E` edit image and more; `?` lists them), and
`Ctrl+Shift+Enter` publishes. They never act while someone types, in a list, a dialog or a side panel.

**Callouts, and headings added and moved (EDT-07, EDT-08).** The migration `Callouts` adds a nullable `CalloutStyle`
column to `Steps`, with a check that only callouts have one; no existing row changes. Editors find **Add section
heading** and **Add callout** under the steps and in each step's menu; a heading's menu moves it alone or with its
steps, and its toggle collapses the section, hiding its rows in the editor (`aria-expanded` says which). Which sections
are collapsed is each person's own: the browser keeps it per guide (`localStorage`) until they sign out, and nothing is
sent to the server. A guide file with callouts is schema version 2, like one with headings (`docs/guide-format.md`). A step's text
can also hold callouts of its own (the **Callout** list in its toolbar; ADR 0077), with no migration: they are kept in
the step's rich text, shown by readers and shared links, and in every export (in Word, as a shaded table).

**Merging, splitting, new screenshots and steps from other guides (EDT-09 to EDT-11).** The migration
`CopiedStepSources` adds two nullable columns to `Steps` (`SourceGuideId` and `SourceStepId`, with a check that both or
neither are set); existing rows get null, as where they came from was not kept. A step's menu merges it with the next
step (when both have a screenshot, the editor asks which one to keep), splits it at the cursor, takes a new screenshot
through the browser's screen sharing (the browser asks what to share; Nabu takes one picture and stops sharing at
once), and removes its screenshot. The editor inserts steps from another guide of the workspace that the person can
read, as they read it (in a folder that requires approvals, someone who cannot edit the guide copies its published
version); what was blurred in their screenshots is drawn into the copies (ADR 0043). Rows copied from now on say
"Copied from" with the guide's title in the editor, or "Copied from another guide" for someone who cannot read it
(ADR 0077).

**Version history (EDT-12, ADR 0057).** The migration `GuideVersions` adds three tables (`GuideVersions`,
`GuideVersionImages` and `GuideSnapshotSchedules`); no existing row changes, and no version is made during the upgrade.
A guide gets its first version, of how it was, just before its first change after the upgrade; then one after ten
minutes without changes, one whenever an editor saves a version with a name, one of kind `Published` whenever the
guide is published (in any folder, with what is blurred drawn in; in a folder that requires approvals, the approval
keeps it), and two around a restore. The hourly maintenance thins out the automatic ones as they get older; named
and published versions are kept. Screenshots are shared with the guide, not copied, so versions add little
storage; a screenshot that only a version shows is kept while it does, and the storage clean-up counts it as used.
Editors find **History** in the editor's toolbar. A version can be saved without a name: it is kept for good like a
named one. A comparison shows each row's old and new text side by side, stacked on a narrow screen.

**Approvals (COL-04, ADR 0058).** The migration `Approvals` adds `PublishedVersionNumber` and `PublishedUtc` to
`Guides` and two tables (`GuideReviews`, `GuideReviewers`); no existing row changes, and every folder still requires no
approval, so readers see guides as before. The `Features:Approvals` setting is gone: remove it from your settings if
you set it. A folder's manager can now make it require approvals (**Folder** › **Approvals** in the library): from then
on its readers get the version approved last, and guides they could see when the folder started to require approvals
keep what they saw. People who can edit a guide send it for review from the editor's **Review** button.

**Pages (PAG-01 to PAG-05, ADR 0059).** The migration `Pages` adds two tables (`Pages` and `PageBlocks`); no existing
row changes. The `Features:Pages` setting is gone: remove it from your settings if you set it. Anyone who can add
guides to a folder can now add a page there with **New page** in the library, from a template or blank; who can read
and edit a page follows its folder, as for guides. A page can hold uploaded files of up to 25 MB and MP4 videos of up
to 90 MB (`Pages:MaxFileMegabytes` and `Pages:MaxVideoMegabytes`). Behind your own Nginx or Nginx Proxy Manager, raise
`client_max_body_size` to `100m` ([install.md](install.md)); the `web.config` of the IIS install now allows 100 MB
requests (the install script puts it in place). A page loads YouTube and Vimeo players only when a reader presses a
video's button, so nothing leaves your network until someone asks for such a video. Workspace files
([workspace-export.md](workspace-export.md)) now hold pages, in version 2 of the format: this release reads files of
both versions, but an earlier Nabu refuses version 2, so upgrade the server you import into first.

**Link passwords, expiry and turning every link off (SHR-04, SHR-05, SHR-11, ADR 0060).** The migration
`ShareLinkPasswordsAndExpiry` adds three empty columns to `ShareLinks`; every existing link keeps working as before,
with no password and no end. A guide's share dialog can now give its link a password and a last day. Admins find
**Share links** on the workspace settings page, to turn off every link anyone can open (or every link) at once.

**Embeds, viewer modes and printing (SHR-06, SHR-07, SHR-10, ADR 0060).** The migration `WorkspaceEmbedSites` adds one
empty column to `Workspaces`: no site may show guides until an admin lists it under **Showing guides in other sites**
on the workspace settings page. Then a guide whose link anyone can open (without a password) can be shown in those
sites with the code from its share dialog. Every other page still refuses to be shown in a frame. Readers can now see
a guide step by step or as text only, and print it.

**Word and HTML exports, branded exports, faster PDFs (EXP-03, EXP-04, BRD-02, NFR-05, ADR 0061).** The migration
`WorkspaceBranding` adds two empty columns to `Workspaces`: exports look as before until an admin sets a colour or
footer text under **Branding** on the workspace settings page, where the logo now is too (a logo you uploaded before
now heads PDF, Word and HTML exports). The Export menu and bulk exports offer **Word (.docx)** and **Web page (.html)**.
PDFs are printed by one Chromium that the server starts shortly after it starts and keeps running, so allow about
150 MB of memory for it; nothing changes in how Chromium is installed. Workspace files now also carry the branding and the sites
that may show guides.

**Analytics (ANL-01 to ANL-06, ADR 0063).** The migration `Analytics` adds a column to `Workspaces` and four empty
tables. From the upgrade on, Nabu counts how often guides are read, on the server, without cookies or trackers, and
names nobody: every workspace starts at **Count views, without names**. Owners and admins can name the members who
read each guide, or turn analytics off, under **Analytics** on the workspace settings page ([analytics.md](analytics.md)).
Single readings are kept 90 days (`Analytics:ViewRetentionDays`); daily counts as long as the guide. Nothing was counted
before the upgrade.

**API changes for clients.** In `GET /api/v1/guides/{id}` and the step responses, every step has a `kind` (`Step` or
`Section`), and `number` is null for a section heading: a client that reads `number` as a whole number must allow
for that. `DELETE /api/v1/guides/{id}` moves the guide to the trash. `GET /api/v1/guides` takes `folder`,
`favourites`, `owner`, `domain`, `tag`, `status`, and `from` and `to` (when last updated), more `sort` values, and
returns each guide's tags (with their colours), folder and whether it is a favourite. The guide file export is schema version 2 for guides with sections (see
`docs/guide-format.md`); guides without sections are still written as version 1. Access to a guide or a folder is
read and changed at `/api/v1/guides/{id}/access` and `/api/v1/folders/{id}/access` (people under `users/{userId}`,
teams under `teams/{teamId}`, with `level` View, Comment, Edit or Manage); the older `/api/v1/guides/{id}/shares`
routes keep working for people with View or Edit, and show Comment as View and Manage as Edit. A member who must
first set up two-factor sign-in (a workspace or the server requires it) gets `403` with Problem Details whose `code` is
`two_factor_required` for anything in that workspace. API clients read step images from
`GET /api/v1/guides/{id}/steps/{stepId}/image`, because the image addresses in guide responses open only in a
signed-in browser. Entries and candidates of `/api/v1/{guides|folders}/{id}/access` gain `isApiKey`. With a personal
access token or an API key, an endpoint outside the token's scopes answers `403`, with
`WWW-Authenticate: Bearer error="insufficient_scope"` naming the scope it needs. Comments are at
`/api/v1/guides/{id}/comments` (`GET` with View and the `guides:read` scope; `POST`, `PATCH /{commentId}`,
`POST /{commentId}/resolve` and `/reopen` with Comment and `guides:write`; `DELETE /{commentId}` by the author or
someone who manages the guide; `GET /mention-candidates?q=`). A person's notifications are at
`GET /api/v1/notifications` (newest first; `unread=true`, `page`, `pageSize` up to 50),
`GET /api/v1/notifications/unread-count`, `POST /api/v1/notifications/{id}/read`, `POST /api/v1/notifications/read-all`,
and `GET`/`PUT /api/v1/notifications/preferences` (body
`{"preferences":[{"type":"comment.mention","email":"Immediately|DailyDigest|Never"}]}`); any token may call these,
whatever its scopes, and a token limited to one workspace sees that workspace's notifications only.
`POST /api/v1/guides/{id}/owner` with `{"userId":"…"}` gives a guide to someone else, and
`GET /api/v1/guides/{id}/owner/candidates?q=` lists who could own it; both need the `sharing` scope. For people who can
edit a guide, a step's `view` gains `redactions` (what Nabu found: `id`, `box`, `kind`, `detail`, `kept`) and the step
gains `reviewDueUtc`; a client that saves a view must send the redactions back, leaving out those it removes and
marking kept those it keeps (detected regions cannot be added or moved). An editor's step image is now
`/guides/{id}/steps/{stepId}/editable` (blurs drawn in); `/guides/{id}/steps/{stepId}/original` answers only for the
workspace's owners and admins. `POST /api/v1/guides/{id}/redactions/finish` ends the review of a guide's screenshots
(`guides:write`). The audit log is at `GET /api/v1/audit` (`from`, `to`, `person`, `category`, `action` (v1.0),
`before`, `pageSize` up to 200) and `GET /api/v1/audit/csv`, for workspace owners and admins, with the new `audit:read` scope.
`PUT /api/v1/guides/{id}/link` refuses `Anyone` with 400 in a workspace that does not allow such links. Recording API
v1.1 (see `docs/extension.md`): `POST /api/v1/recordings` takes an optional `{source, clientId}` (the same `clientId`
returns the same recording with 200) and its response gains `source`; `PUT /api/v1/recordings/{id}/steps/{stepId}`
(multipart: `event` in format version 2 with its `order`, and `image` or `imageBytes`) and
`PUT /api/v1/recordings/{id}/steps/{stepId}/image` (`Content-Range`, at most 4 MB a request) are new and idempotent;
`POST /api/v1/recordings/{id}/complete` also takes `{stepIds}`, and its 409 then lists `missingStepIds` and
`missingImageStepIds`. A step's `actionType` can be `KeyPress`, `SwitchTab` or `Screenshot` (`keyPress`, `switchTab`
and `screenshot` in the guide file). `GET /api/v1/recordings/policy` (new; editors and above, `recordings:write`) gives
the current workspace's recording policy; `GET` and `PUT /api/v1/workspace/redaction` gain `strictMode`; redaction
rules have two more kinds, `BlockedSite` and `AllowedSite`; and `GET /api/v1/me` gains `colourMode`. A step's `view` is now `version` 2, with `annotations` (each with `id`, `kind`,
`box` or `points`, `text`, `number`, `color`, `size` and `highContrast`; at most 100); like the other layers, a client
that saves a view must send the annotations back, as leaving them out removes them. Views without the field still
read and save as before. A step's `kind` can be `Callout`, with `calloutStyle` (`Tip`, `Note`, `Warning` or
`Danger`; null for other kinds) and no number. `POST /api/v1/guides/{id}/steps` takes `kind` (`Step` by default,
`Section` with its title in `instructionHtml`, or `Callout`) and `calloutStyle`; `PATCH` of a callout takes
`calloutStyle`, and refuses it for any other kind. Callouts can be duplicated; headings still cannot.
`POST /api/v1/guides/{id}/steps/{stepId}/merge` with `{rowVersion, nextRowVersion, keepImage}` merges a step with the
next one (`keepImage` is `This`, the default, or `Next`: whose screenshot the merged step keeps when both have one);
`DELETE /api/v1/guides/{id}/steps/{stepId}/image?rowVersion=…` takes a screenshot off; and
`POST /api/v1/guides/{id}/steps/import` with `{sourceGuideId, stepIds, afterStepId}` copies rows of another guide
(201, with the new rows in `added`); for people who can edit a guide, its rows have `copiedFrom` (`guideId` and
`stepId` of the row copied, or null). A guide's versions are at `/api/v1/guides/{id}/versions`, for people who can
edit it: `GET` lists them newest first (`number`, `kind` (`Automatic`, `Named`, `Published`, `BeforeRestore` or
`Restored`), `name`, `authorId`, `authorName`, `createdUtc`, `title`, `stepCount`, `restoredNumber`; `guides:read`);
`POST` with `{name}` saves the guide as it is (201); `PATCH /{number}` with `{name}` names one (204);
`GET /{number}/diff?with={other}` compares two, or one with the guide now when `with` is left out (`guides:read`);
and `POST /{number}/restore` restores one (`guides:write`; 409 when the guide changed meanwhile). In a folder that
requires approvals, `GET /api/v1/guides/{id}` and the step image addresses give people who cannot edit the guide its
published version (404 while none is), and the library leaves out guides with none for them.
`PUT /api/v1/folders/{id}/approvals` with `{requiredApprovals}` (0 to 10; Manage, and the `sharing` scope for tokens)
sets what a folder requires; folders in `GET /api/v1/folders` gain `requiredApprovals`. Reviews are at
`/api/v1/guides/{id}/reviews` for people who can edit the guide: `GET /current` (where it stands), `GET /candidates?q=`,
`POST` with `{reviewerIds, message}` (201), and `POST /{reviewId}/approve` (with an optional `{comment}`),
`/request-changes` (with `{comment}`, required: 400 without one) and `/withdraw`. Setting `status` to `Published` or `InReview` is refused for a guide whose folder requires approvals; a
`status` left out of `PATCH /api/v1/guides/{id}` is left as it is. Pages are at `/api/v1/pages` (`guides:read` to read,
`guides:write` to change): `GET` lists those the caller can see (`folder` and `q` narrow it; at most 100),
`GET /templates` lists the templates, `POST` with `{title, folderId, template}` makes one (201), `GET /{id}` gives a
page with its blocks in order, `PATCH /{id}` with `{rowVersion, title}` renames it and `DELETE /{id}` moves it to the
trash. Blocks are at `/{id}/blocks`: `POST` with `{kind, afterBlockId}` and the block's fields (`text` and `level` for
a `Heading`, `html` for `Text`, `guideId` for `Guide`, `videoUrl` for a YouTube or Vimeo `Video`) adds one (201),
`PATCH /{blockId}` with `{rowVersion, ...}` changes one, `DELETE /{blockId}?rowVersion=` removes one,
`PUT /order` with `{blockIds}` orders them, and `POST /{blockId}/file` takes the file of an `Image`, `File` or `Video`
block as multipart form data (`file` and `rowVersion`). Each answer carries the page's new `pageRowVersion`.
`PUT /api/v1/guides/{id}/link` also takes `password` (8 to 128 characters) or `removePassword`, and `expiresUtc`,
`expiresOn` (a day, to its end in the caller's time zone) or `removeExpiry`; fields left out stay as they are. Links in
the answers gain `hasPassword`, `expiresUtc` and `isExpired`. `POST /api/v1/workspace/share-links/revoke` with
`{anyoneOnly}` turns off every link of the workspace (Owners and Admins, `sharing` scope) and answers `{revoked}`.
Links also gain `embedUrl` (for a link anyone can open without a password), and `GET /link` gains `embedSites` (how
many sites may show the workspace's guides). `POST /api/v1/guides/{id}/exports` takes two more formats, `Word` and
`Html`, and so does a bulk `export`; an export's `format` can be either in the answers, and a client that reads it as
one of the first three must allow for them. `GET /api/v1/guides/{id}/analytics?days=` (Edit, `guides:read`) gives a
guide's views, and `GET /api/v1/guides` takes `sort=mostviewed`.

**The API's versioning policy, and its first deprecations (EXT-02, ADR 0064).** Version 1 of the API only grows from
now on; [docs/api.md](api.md) explains the policy. `GET /api/v1/server-info` answers `apiMinorVersion` 3. The four
v0.1 sharing calls, `GET /api/v1/guides/{id}/shares`, `GET /shares/candidates`, `PUT` and `DELETE /shares/{userId}`,
are deprecated in favour of `/access` (since v0.5): they keep working, and their answers carry `Deprecation` and
`Link` headers naming the replacement. New: the people of a workspace at `/api/v1/workspace/members`, `/invitations`
and `/teams` (Owners and Admins; `admin` scope), and the API reference at `/developers/api`. The OpenAPI
document's title is now "Nabu API", it declares the bearer scheme, and calls are grouped by subject: `GET /me` is
under "Account" and `GET /server-info` under "Server" instead of "Nabu API v1". Code generated from the document
may name these groups differently.

**Webhooks (EXT-03, ADR 0065).** The migration `Webhooks` adds two empty tables; nothing existing changes. Owners and
Admins find them under Administration → Webhooks, and at `/api/v1/workspace/webhooks`. They reach public `https://`
addresses only: to send webhooks to a system on your own network, list its host in `Webhooks__AllowedPrivateHosts__0`
(and set `Webhooks__AllowHttp=true` if it has no certificate). Webhooks connect directly, not through an HTTP proxy.
A guide's steps changing now also raises the event `guide.content_changed` with its automatic version; the audit log
gains the `webhook.*` actions under Settings. Each message carries the Standard Webhooks signature and, signed with the
same key, `X-Nabu-Signature: t=<time>,v1=<hex>`, for receivers that check that instead ([api.md](api.md#webhooks-adr-0065)).

**The workspace's colour and logo in the app (BRD-01, BRD-04, ADR 0066).** The migration `WorkspaceCredit` adds one
column, on for every workspace. A workspace that chose a colour for its exports now sees it on its pages and shared
guides too (the shade is adjusted where text must read on it), and its logo in the navigation bar. Shared guides (link
pages and embeds) say "Made with Nabu" instead of Nabu's version number, and embeds gain a footer with the link to
Nabu's source code; turn the credit off in Settings, Branding. The colour sheets are served at `/brand/{colour}.css`:
a proxy that only lets known paths through must let these through too.

**Step text in the recorder's language (L10N-03, ADR 0029).** New guides are written in the language of the person who
recorded them, from their profile, wherever the request came from; with English the only language so far, nothing
changes but two key names: the Delete and Insert keys are now written "Del" and "Ins" (as on many keyboards), so that a
translator never takes them for the Delete and Insert buttons. Guides already generated keep their text.

**Accessibility (A11Y-01 to A11Y-03, A11Y-06, ADR 0067).** Screenshots are described by their step's text ("Screenshot
of step 3: Click the Save button") on every page and in every export, so a PDF, Word or Markdown file exported again
differs from an earlier one in its images' descriptions. In dark mode, outline buttons and coloured links take lighter
shades that read on the dark page. The step-by-step viewer adds a step's address (`#step-3`) only when the reader moves
to another step, no longer as it opens.

**Search at 100,000 guides (NFR-03, ADR 0070).** The migration `GuideSearchText` adds a column holding every word of
each guide, fills it (a few seconds per 10,000 guides) and adds two triggers that keep it up to date. At the next start
the full-text index moves to that column and SQL Server indexes every guide again in the background: on a large
library, a search may miss guides for a few minutes after the upgrade. Nothing else changes for people searching.

**Security hardening to OWASP ASVS level 2 (NFR-09, ADR 0073).** No migration; what people notice:

- **Passwords.** The shipped settings no longer require upper case, lower case and a digit, only 12 characters (4 of
  them different). If your own settings set `Identity__Password__RequireDigit` and the like, they still apply; remove
  them to follow ASVS. Existing passwords keep working. New passwords that are easy to guess (a common password, a
  keyboard run, the person's own name) are turned down with a message saying why. Each password is hashed again, with
  210,000 iterations instead of 100,000, when its owner next signs in; share-link passwords when the link is next
  unlocked.
- **Sessions.** A sign-in now ends 30 days after it began, however much it is used: browsers signed in for longer
  than that before the upgrade are signed out at their next request. The browser extension's sign-in starts its 30
  days at its next refresh. Signing other browsers out, creating tokens or API keys, adding a password, linking or
  unlinking Microsoft or another provider, downloading one's data and deleting one's account ask people to sign in
  again if they signed in more than 15 minutes earlier. The limits are settings
  ([sign-in.md](sign-in.md#sessions-and-signing-in-again)).
- **HSTS** now lasts a year and covers subdomains. If Nabu is served from your domain itself (`https://example.com`
  rather than `https://nabu.example.com`), every site under that domain must serve HTTPS, or set
  `Hsts__IncludeSubDomains=false` before upgrading: browsers remember HSTS for the whole year.
- **Cookies** all carry the `__Host-` prefix. Visitors who unlocked a share link with its password give it once more.
- **Recovery codes** are stored as hashes from the first time one is used; nothing changes for anyone.
- **API calls over plain HTTP** through the proxy now get `400` instead of a redirect to HTTPS; clients must call
  `https://`. Pages still redirect.
- Responses that say nothing about caching are sent with `Cache-Control: no-store`, signing out clears the browser's
  cache and storage for Nabu, and `TRACE` requests get `405`.
- The new `user sign-out <email>` and `user sign-out --all --yes` commands sign people out everywhere.

**Each guide and page knows its language (L10N-03).** The migration `GuideAndPageLanguage` adds a `Language` column
to guides and pages. Existing ones take their owner's language from their profile, which is the language Nabu wrote
their step text in, or English when the owner never chose one. Nothing else changes. The language can be changed with
`language` in `PATCH /api/v1/guides/{id}`; exports and workspace exports carry it, and AI suggestions are written in it.

**AI help, off until you turn it on (AI-01 to AI-08, ADR 0062).** The migration `AiSettingsUsageAndSuggestions` adds
four empty tables (`WorkspaceAiSettings`, `AiUsage`, `AiSuggestions`, `AiPromptOverrides`); nothing existing changes,
and with the shipped settings Nabu makes no AI calls and shows no AI controls. The development flag `Features:Ai` is
gone: `AI:Enabled` replaces it. To use AI, set `AI:Enabled=true` and a provider in `AI:Default` (its key as
`AI__Default__ApiKey`), then turn it on in each workspace under Administration → AI ([ai.md](ai.md)). Behind a proxy
that only lets known addresses out, allow the provider's address. With AI on, **Make a document with AI** (AI-06)
drafts a new page from selected guides; it adds no table, and nothing is published until someone does it.

**Settings with new names.** A few settings take the names the v1 design gives them. The old names still work, and
are used instead of the new ones while they are set, so nothing changes until you move them; Nabu logs a warning at
start-up for each old name it finds. The Docker image and `Install-Nabu.ps1` already use the new names.

| Old name | New name |
|---|---|
| `Storage:RootPath` | `Storage:LocalDisk:RootPath` |
| `Storage:AzureBlob:ServiceUri` | `Storage:AzureBlob:AccountUrl` |
| `OpenTelemetry:Enabled` | `Telemetry:Enabled` |
| `OpenTelemetry:ServiceName` | `Telemetry:ServiceName` |

New settings, all off or unchanged unless you set them: `Telemetry:OtlpEndpoint` (instead of
`OTEL_EXPORTER_OTLP_ENDPOINT`), `Storage:AzureBlob:UseManagedIdentity` (default `true`, as before),
`Webhooks:AllowPrivateNetworkTargets` (default `false`), `Redaction:Ocr:Engine` (`Tesseract`, or `None`) and
`Redaction:Ocr:TessdataPath`. See [install.md](install.md#settings-you-may-want-to-change).

**Security and administration (ADR 0075).** Two migrations, both adding columns and changing no existing data:
`LinkPolicy` adds `RequirePublicLinkPassword` (off) and `MaxLinkExpiryDays` (none) to `Workspaces`, and
`ShareLinkEmbedSites` adds a nullable `EmbedOrigins` to `ShareLinks`. Nothing to do; what people notice:

- **Sharing rules.** Admins find two more settings under **Sharing outside the workspace**: a password on every link
  anyone can open, and the most days a link may work. They apply to links made or opened to anyone from then on;
  existing links are left as they are, and the page says how many do not meet the rules. A share link can also list
  sites of its own that may embed its guide or page, besides the workspace's. The rules cover pages' links too.
- **Members.** An admin can sign a member out of every browser and the browser extension without deactivating them
  (**Sign out everywhere** on the Members page, or `POST /api/v1/workspace/members/{userId}/sign-out`).
- **People's data.** The download from the profile is now a zip: the same JSON (`personal-data.json`), the person's
  profile picture, and the screenshots of their recordings that never became guides. `user export` writes the same zip
  and now takes a file: `dotnet Nabu.Web.dll user export someone@example.com data.zip`.
- **Redaction.** **Review all** lists every area waiting for review in a guide, and, for admins, in the whole
  workspace ([redaction.md](redaction.md#reviewing-what-was-blurred)).
- **Dashboard and branding.** The dashboard counts pages and their files and charts the last 30 days of recordings
  (Chart.js, served by Nabu). The branding settings warn, without stopping the save, when text in the chosen colour
  cannot be read on white.
- **Sign-in.** Other OpenID Connect providers can be listed in `Authentication__OidcProviders__0__...`, can be limited
  to email domains and can add people automatically ([sign-in.md](sign-in.md)); links made before keep working and
  gain the provider's issuer at the next sign-in. An optional check of new passwords against Have I Been Pwned is off
  unless `Identity__Password__BreachedPasswordCheck__Enabled=true`. Microsoft sign-in also reads
  `Authentication__Microsoft__ClientCertificate__...` and `ClientSecretExpiresUtc` ([microsoft-setup.md](microsoft-setup.md)).

**SQL Server 2025 in the Docker install.** The `sqlserver` service is now built on SQL Server 2025 (with Full-Text
Search, as before), and its image is tagged `nabu-sqlserver-fts:2025`. `docker compose up -d --build` builds it, and
the first time it starts on your `nabu_sqldata` volume SQL Server upgrades both databases to its own format. This
cannot be undone: SQL Server 2022 cannot open them afterwards, and backups made from then on restore only on 2025 or
later. So take the backup in step 2 before you upgrade; to go back to the previous Nabu, you need that backup and the
previous version's `deploy/sqlserver`. Nothing else changes, and the Express edition still applies when
`MSSQL_PID=Express`. Once the new image runs, `docker image rm nabu-sqlserver-fts:2022` frees the old one. Installs
on Windows Server, or with a database you run yourself, are not affected: SQL Server 2019 or later still works.

**Pages as guides (ADR 0074).** The migrations `PageCallouts`, `PageGuideVersions`, `WorkspacePageTemplates` and
`BulkActionPages` add columns and tables; existing pages, blocks and bulk actions keep what they hold. Pages get
callouts, dividers, guides pinned to a version, templates of the workspace, tags, favourites, moving between folders,
access given on the page, and bulk actions. The new setting `Pages__AllowExternalVideos` (true by default) can limit
video blocks to uploaded files ([install.md](install.md)). API clients: page calls now name the scopes `pages:read`
and `pages:write`; tokens with `guides:read` and `guides:write` are given them by the upgrade (see **Token scopes**
below), so they keep reaching pages. `GET /api/v1/pages`
still answers up to 100 pages by default, now with `X-Total-Count` and the `page`, `pageSize`, `sort`, `owner`, `tag`,
`favourites`, `from`, `to` and `status` parameters of the guide list. `apiMinorVersion` is 4. The migration
`PageVersions` gives pages a status, set to Published for every existing page (everyone could read them), and adds
their versions; in a folder that requires approvals, readers get a page's published version. The migration
Editors compare page versions in the page editor's **History** panel, the guides' panel, or with
`GET /api/v1/pages/{id}/versions/{number}/diff`, which answers as the guides' comparison does. The migration
`PageReviews` adds the tables of page reviews; guide reviews do not change. The migration `PageShareLinks` lets a
share link open a page: `ShareLinks.GuideId` may now be empty for a page's link, which has `PageId` instead; existing
links keep their guide and keep working, and "turn off every link" now covers pages' links too. The migration
`PageExports` lets an export be of a page: `ExportFiles.GuideId` may now be empty for a page's export, which has
`PageId` instead; existing exports keep their guide. API clients: an export's answer (and the progress hub's message)
has `pageId` beside `guideId`, one of them empty, and a bulk export in PDF, Word, HTML or Markdown now holds the
pages it names.
Webhooks gain the events `page.created`, `page.updated`, `page.published` and `page.deleted`; a webhook receives them
only once someone ticks them on its page (or names them through the API). A webhook that receives `comment.added` now
receives comments on pages too: their message has `data.page` where a guide's has `data.guide`.

`PageViews` adds the tables `PageViews`, `PageViewDays` and `PageViewTotals`, where readings of pages are counted as
those of guides are (ANL-01, ADR 0074). Nothing existing changes, and pages have no readings before the upgrade. In
the workspace's analytics, the rankings now list pages beside guides; in people's data downloads, `pagesRead` comes
beside `guidesRead`.

`PageImageRenditions` adds the computed column `PageBlocks.ImageSourceHash` and its index (GEN-07, ADR 0074): SQL
Server computes it for existing image blocks as the migration runs. Page images then get smaller renditions in
`srcset`, made the first time each size is asked for.

**Pages, exports, analytics and search (ADR 0080).** Three migrations, all additive:

- `PageSearchText` adds the table `PageSearchTexts`, with every word of each page, and two triggers that keep it up to
  date. The migration fills it for the pages there are. At the next start a full-text index is made on it and filled
  in the background: until it has caught up (minutes for many pages), a search may miss pages.
- `GuideViewMode` adds the nullable column `GuideViews.Mode`: how a guide was shown when it was read. Readings from
  before the upgrade have none, and the report's count of each way leaves them out.
- `ViewEventId` adds the nullable column `EventId`, with a unique index, to `GuideViews` and `PageViews`.

Readings are now counted by the job worker, a moment after a guide or page is read, through the outbox (ADR 0063's
amendment). If every instance runs with `Jobs__WorkerEnabled=false`, nothing is counted until a worker runs.

Other changes you may notice:

- Page images, videos and files come from short-lived signed `/media` addresses; the old page addresses redirect.
  Smaller copies of page images are made in the background when they are uploaded.
- A guide on a page shows the version its readers read, editors included, with a link to the draft for editors.
- The air-gapped overlay sets `Pages__AllowExternalVideos=false`.
- PDF, Word and HTML exports carry "Made with Nabu" unless a workspace admin turned the setting off.
- Print in the viewer opens the PDF's print view in a new tab.
- Exports, the AI allowance message and generated guide titles write dates in the person's language and time zone.
- People's data (`personal-data.json`) also lists the audit entries about them that someone else made, such as an
  admin changing their role or signing them out, in `auditEntriesAboutThem`, without naming who (ADR 0084). The format
  stays version 1: the list is new, nothing else changes.
- API clients: `apiMinorVersion` is 5. A guide's analytics answer `viewerModes`. `GET /api/v1/guides` answers
  `nextCursor` and `GET /api/v1/pages` the `X-Next-Cursor` header, for the `cursor` parameter ([api.md](api.md)).
  Paging by `page` works as before.

**Readers search the published version (COL-04, ADR 0058).** The migration `PublishedSearchTextCol04` adds the tables
`GuidePublishedSearchTexts` and `PagePublishedSearchTexts`, two triggers and two small filtered indexes; it changes
no existing row. Readers of guides and pages in folders that require approvals now find them by the words of the
version they read, not the draft's; editors still search the draft. At the next start full-text indexes are made on
the new tables, and a background job writes the words of the versions published before the upgrade, 100 guides and
100 pages at a time: until it has, those readers do not find such guides and pages by search (seconds, or minutes
with many published versions), and never by words that are only in the draft.

**The desktop app of each guide (LIB-05).** The migration `GuideSourceApp` adds the nullable column `SourceApp` to
`Guides`; it changes no existing row. Guides made from the Windows desktop recorder from now on keep the app they were
recorded in, and the library filters by it. API clients see `sourceApp` in a guide and can send `app` to
`GET /api/v1/guides`.

**Background work that failed (NFR-08, ADR 0022).** The migration `JobWorkspace` adds the nullable column
`WorkspaceId` to `Jobs` and two small filtered indexes; it changes no existing row. Jobs that fail for good are no
longer only in the log: `docker compose exec web nabu jobs list` lists them (`jobs list --all` also counts what waits
and runs), and `jobs retry <ID>` or `jobs retry --failed --yes` puts them back in the queue (on Windows,
`.\Invoke-NabuCommand.ps1 jobs list`; [install.md](install.md#background-work-that-failed-nfr-08)). Owners and admins
see their workspace's failed work of the last 30 days on its dashboard, with **Try again**. Jobs queued before the
upgrade have no workspace, so only the operator sees them. Events whose delivery to the audit log, notifications and
webhooks failed for good in the 30 days before the upgrade are delivered again in the first hours after it, once each
(`Outbox__RedeliverAfter`, 6 hours by default). A recording whose guide could not be made now keeps its screenshots for
7 days, so it can be tried again.

**Honey traps (SEC-20, ADR 0091).** Nothing to do: they are off until you set `HoneyTraps__Enabled=true`
([honey-traps.md](honey-traps.md)). The migration `HoneyTraps` adds two empty tables, `HoneyTrapIncidents` and
`AccessBlocks`; it changes no existing row. `Audit__ServerWorkspace` now also says whose Owners see the honey traps.

**Extension sign-ins listed one by one (SEC-12, ADR 0038).** Nothing to do. Each sign-in of the browser extension or the
desktop recorder from now on is listed on **Signed-in devices** with the browser and address it came from, and signs out
alone. Extensions that signed in before the upgrade show as "Unknown browser" until they sign in again.

**Token scopes (SEC-08, ADR 0084).** The migration `AdminScopeAndPageScopesForGuideTokens` changes the scopes stored
with personal access tokens and API keys, and removes none:

- `workspace:admin` is now called `admin`, as in the brief. Tokens that had it have `admin`, and a script or form that
  still names `workspace:admin` when it makes a token gets `admin`.
- `guides:read` and `guides:write` no longer reach pages. Tokens that had them are given `pages:read` and `pages:write`,
  so every existing token keeps reaching what it reached. A token made after the upgrade with only the guide scopes
  reaches no pages: tick the page scopes too.

The OpenAPI document now names the scope of each call. A call refused for a missing scope names `admin` in its
`WWW-Authenticate` header where it named `workspace:admin`.

**The trash in the API (LIB-08, ADR 0084).** Nothing to do. `apiMinorVersion` is 6: `/api/v1/trash` lists, restores
and deletes forever what the Trash page does, with its rules ([api.md](api.md#the-trash-lib-08-adr-0084)), so the
trash entry that deleting a page or folder answers with can now be restored through the API. Deleting a guide still
answers 204; with `Prefer: return=representation` it answers its trash entry as well. A Guest's restore or "delete
forever" on the Trash page now answers 404, as the page itself always did for them.

**Failed sign-ins that match no account (ADM-04, ADR 0084).** A password tried with an address no account has, and
someone Microsoft or another provider vouched for but Nabu turned away, are now in the audit log of the Owners of the
server's workspace: on the page, in the CSV and through the API, with the client address and browser, and for a
provider's identity the address the provider gave. On a server with one workspace, that is its Owners, and there is
nothing to do. On a server with several, nobody sees them until you name the workspace in `Audit__ServerWorkspace`
(its slug, as in `/w/{slug}`). Entries recorded before the upgrade show too, without a provider's address. The address
typed at the sign-in page is still never recorded.

## How upgrades are tested

Each release's own code made a test install with representative data (people, invitations, recorded and edited
guides, blurred screenshots, shares, links, exports, encryption at rest on). On every change, CI restores that install,
upgrades it with the new code and checks that every person, guide, step, screenshot, link and export is still there
and that every person can do exactly what they could before, nothing more and nothing less. See ADR 0021.

v0.5 was never released on its own, so there is no install made by its code. CI also builds the database a v0.5 install
had: the v0.1 install upgraded only as far as v0.5's last database change, with v0.5's own data added (a team, a
Restricted folder shared with it, a tag, a comment, a favourite). It upgrades that too, and checks that nothing is lost
and that the team still decides who sees the folder's guide.
