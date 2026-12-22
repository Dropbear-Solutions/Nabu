# Honey traps

Honey traps are bait: addresses, links, form fields, accounts, tokens and guides that nobody using Nabu normally ever
touches. Whoever does is up to something, so Nabu blocks them, tells you by email, and has Cloudflare turn their IP
address away too (SEC-20, [ADR 0091](adr/0091-honey-traps.md)).

They are **off** until you turn them on.

## Turn them on

In `deploy/.env`:

```bash
HoneyTraps__Enabled=true
HoneyTraps__Alerts__To=security@example.com
```

then, in the `deploy` folder:

```bash
docker compose up -d
```

`HoneyTraps__Enabled` is the switch for all of it. Set it back to `false` and it is as if there were none: no trap is
set and everyone who was blocked is let in again. If you use [Cloudflare](#blocking-at-cloudflare-too), leave its
settings as they are: a few minutes later, Nabu takes its addresses off the list there.

Check it without blocking anybody. This emails a test alert and, if you set up Cloudflare, puts two addresses that
nobody has on the list there and takes them off again:

```bash
docker compose exec web nabu honey-traps test
```

**Try the traps from another network and without signing in**, such as a phone on mobile data: they work on you too. If
you lock yourself out, see [Letting someone back in](#letting-someone-back-in).

## The traps

Three work at once:

| Trap | Who falls into it |
|---|---|
| **Decoy addresses** | Scanners that ask every web server for `/.env`, `/.git/config`, `/wp-login.php`, `/phpmyadmin`, `/backup.sql` and dozens more that Nabu does not have. You can add your own |
| **Hidden link** | Crawlers. Every page has a link that nobody can see, and `robots.txt` tells crawlers to leave it alone |
| **Hidden form field** | Bots that fill in every field they find. The sign-in, registration, password reset and "send the confirmation link again" forms have one that nobody can see |

Three need bait of your own, planted where only an intruder finds it:

| Trap | How to plant it |
|---|---|
| **Decoy accounts** | Email addresses that no account has, such as `backup-admin@example.com`, left in an old document or configuration file. Signing in with one, or resetting its password, triggers the trap. An address that does have an account never does |
| **Decoy API tokens** | `nabu honey-traps new-token` makes a token that looks real and never works. Leave it in a repository, a wiki or a script. Calling the API with it triggers the trap, and tells you that somebody found that place |
| **Decoy guides and pages** | A guide such as "Domain admin passwords", with nothing real in it. Anyone but its owner who opens, edits, prints or exports it, in the browser or through the API, triggers the trap. Seeing it in the library does not. Tell your administrators which guides are bait |

They go in `deploy/web.env` (create it next to `.env`), numbered from 0:

```bash
HoneyTraps__DecoyAddresses__Paths__0=/payroll/*
HoneyTraps__DecoyAccounts__Emails__0=backup-admin@example.com
HoneyTraps__DecoyTokens__Tokens__0=nabu_key_...
HoneyTraps__DecoyGuides__Ids__0=01a29d99-57f2-7951-aeac-4d2ee606a7d4
```

In your own decoy addresses `*` stands for any text. Choose something nobody would type by mistake: not `/admin`. An
address that Nabu does answer is never bait, whatever you write here.

## Who is blocked

By default the **account**, when someone is signed in, and otherwise the **IP address**. `HoneyTraps__Block` changes
that:

| Value | Blocks |
|---|---|
| `UserOrAddress` | The account when someone is signed in, otherwise the IP address (the default) |
| `Both` | The account, when someone is signed in, and the IP address |
| `User` | The account only: strangers are reported, not blocked |
| `Address` | The IP address only |
| `None` | Nobody: you only get the alert. A good way to start |

One trap can differ from the rest, for example `HoneyTraps__DecoyGuides__Block=Both`.

**A blocked account** is signed out of every browser, the browser extension and the desktop recorder, and cannot sign in
again in any way. Its access tokens are refused; so is an API key that fell into a trap. It stays blocked until someone
lets it back in.

**A blocked IP address** gets nothing from this server but a page that says so. With IPv6 that is the visitor's whole
network (a /64), because they can pick any address in it. It ends by itself after 7 days
(`HoneyTraps__AddressBlockDuration`), because addresses change hands.

Nabu blocks addresses itself rather than in the server's firewall: through the Cloudflare Tunnel, every visitor reaches
the server from the tunnel's own address, so a firewall there never sees theirs.

### Who is never blocked

- **Whom you list.** Your office's address, so that one infected laptop does not shut out the whole office, and an
  account to get in with when all else fails. They are still reported.

  ```bash
  HoneyTraps__NeverBlockAddresses__0=198.51.100.0/24
  HoneyTraps__NeverBlockUsers__0=breakglass@example.com
  ```

- **Addresses on a private network**, and those of the proxies Nabu trusts. Such an address is most likely a proxy with
  everybody behind it.
- **People who were led there.** Anyone can put a link to `https://nabu.example.com/.env` on a page, or an image with
  that address. Browsers say when another page made them ask, or when they load a link ahead of time, and Nabu does not
  block for it; you do get an alert about a link that was followed. A link opened from another program, such as a mail
  app, looks the same as an address typed by hand: be careful with an email that wants you to click a strange address on
  your own Nabu.

## The alerts

Each incident is one email to `HoneyTraps__Alerts__To` (several addresses: separate them with commas). It says which
trap it was and what was asked for, who was signed in, the IP address, the country and Ray ID that Cloudflare gave, the
browser, who is blocked and until when, whether Cloudflare has the address yet, and how to undo it. When nobody was
signed in, it names accounts last used from the same address.

- **The subject and the signature** start with `HoneyTraps__Alerts__Prefix`, `[ALERT]` unless you change it, so that a
  mail rule can sort them.
- **At most 20 an hour** (`HoneyTraps__Alerts__MaxPerHour`). After that, one summary an hour tells of the rest, so an
  attack from many addresses cannot fill your inbox or use up your mail server's quota.
- What the visitor sent is written so that no mail app makes a link of it (`http[:]//evil[.]example`): an attacker
  chooses those words.

## Blocking at Cloudflare too

Nabu puts each blocked IP address on a list in **Cloudflare Zero Trust**, and takes it off again when the block ends. An
**Access policy** on Nabu's address, which you make once, refuses everyone on that list before they reach your server.
**Without that policy the list does nothing**: Nabu still refuses them, but Cloudflare lets them through to it.

### 1. An API token

In the Cloudflare dashboard open **My Profile > API Tokens > Create Token > Create Custom Token**:

- **Permissions:** Account, **Zero Trust**, **Edit**. Nothing else.
- **Account Resources:** your account only.

Your **account ID** is the 32 characters after `dash.cloudflare.com/` in the dashboard's address.

### 2. The settings

In `deploy/.env`:

```bash
HoneyTraps__Cloudflare__Enabled=true
HoneyTraps__Cloudflare__AccountId=0123456789abcdef0123456789abcdef
HoneyTraps__Cloudflare__ApiToken=your-token
```

The token is a secret; it can also be a [Docker secret](install.md#secrets-in-files-docker-secrets) named
`HoneyTraps__Cloudflare__ApiToken`. Restart Nabu, then have it make the list:

```bash
docker compose up -d
```

```bash
docker compose exec web nabu honey-traps test
```

The list **Nabu blocked addresses** now shows under **Zero Trust > Reusable components > Lists**.

### 3. The Access policy

In **Zero Trust > Access controls > Applications**:

**If people reach Nabu without a Cloudflare login today** (the usual install): choose **Create new application**,
**Self-hosted and private**, add Nabu's address as its public hostname, and give it these two policies:

| Policy | Action | Include | Exclude |
|---|---|---|---|
| Everyone but those blocked | **Bypass** | Everyone | IP list: Nabu blocked addresses |
| Those blocked | **Block** | IP list: Nabu blocked addresses | |

Everyone else goes on to Nabu as before, with no Cloudflare login. Someone on the list does not match the Bypass policy,
so the Block policy refuses them.

**If Nabu already has an Access application:** add the **Block** policy above, before the Allow policies. If it also has
Bypass or Service Auth policies, add the list to their **Exclude**: Cloudflare looks at those first.

A mistake here can shut everyone out or let everyone in, and Cloudflare's documentation has no example of a list
excluded from a Bypass policy. So **test it**: open Nabu from your own network, then put a phone's address on the list
by hand and see that Cloudflare refuses the phone.

### Good to know

- **Let people back in through Nabu**, not in Cloudflare's console. Nabu compares the list with its own blocks every
  hour and puts back what is missing.
- Entries you add to the list yourself are left alone. So are those of another Nabu server that shares it.
- Cloudflare's lists hold 1,000 entries (5,000 on Enterprise: set `HoneyTraps__Cloudflare__MaxEntries`). When yours is
  full, the latest are on it; Nabu itself refuses all of them.
- An IPv6 visitor goes on the list as a network, such as `2001:db8:1:2::/64`. Cloudflare's documentation shows networks
  on such a list for IPv4 only; `honey-traps test` says so if yours takes no IPv6 ones. Nabu then blocks those alone.
- When Cloudflare does not answer or refuses, the visitor is blocked by Nabu all the same, the alert and the Honey traps
  page say what is wrong, and Nabu keeps trying.

## Letting someone back in

**On the web:** the Owners of the server's workspace have **Administration > Honey traps**, with who is blocked, what
was triggered lately, and **Let back in** next to each. That is the server's only workspace, or the one that
`Audit__ServerWorkspace` names ([install.md](install.md#settings-you-may-want-to-change)). With several workspaces and
none named, nobody has the page, and the command line is the way.

**On the server**, in the `deploy` folder:

```bash
docker compose exec web nabu honey-traps list
```

```bash
docker compose exec web nabu honey-traps unblock someone@example.com
```

```bash
docker compose exec web nabu honey-traps unblock 203.0.113.7
```

`honey-traps unblock --all --yes` lets everyone back in. The running server follows within seconds.

If the person did nothing wrong, someone else may have their password or a token of theirs: have them change it, and
look through their access tokens and signed-in devices.

## What is kept

An incident holds an IP address, a browser and maybe an account, so it is deleted after 90 days
(`HoneyTraps__RetentionDays`). It is part of a person's data when they download or erase it. The audit log records each
incident and each time someone is let back in, under **Sign-in and accounts**: those of people who were signed in for
the Owners and Admins of their workspaces, those of strangers for the Owners of the server's workspace only.

## If the wrong people are caught

- **A mail filter or link checker** that crawls the pages it is sent to may follow the hidden link:
  `HoneyTraps__HiddenLink__Enabled=false`.
- **A browser extension that looks for `/.git` or `/.env`** on every site, as some security testers use, gets its user
  blocked.
- **An old site at the same address** may still have visitors asking for its pages. Set
  `HoneyTraps__DecoyAddresses__UseBuiltIn=false` and list your own decoys.

## Settings

Set them in `deploy/.env` (those already listed there) or `deploy/web.env` (all others), then run `docker compose up
-d`. If one cannot work, Nabu refuses to start and `docker compose logs web` names it.

| Setting | Default | What it does |
|---|---|---|
| `HoneyTraps__Enabled` | `false` | The switch for all of it |
| `HoneyTraps__Block` | `UserOrAddress` | Whom a trap blocks: `UserOrAddress`, `Both`, `User`, `Address` or `None` |
| `HoneyTraps__AddressBlockDuration` | `7.00:00:00` | How long an IP address stays blocked (days.hours:minutes:seconds); `00:00:00` until someone lets it back in |
| `HoneyTraps__NeverBlockAddresses__0` (`__1`, ...) | none | IP addresses and networks that are only reported |
| `HoneyTraps__NeverBlockUsers__0` (`__1`, ...) | none | Email addresses of accounts that are only reported |
| `HoneyTraps__RetentionDays` | `90` | Days an incident is kept |
| `HoneyTraps__Alerts__To` | none | Who gets the alerts; required when honey traps are on |
| `HoneyTraps__Alerts__Prefix` | `[ALERT]` | What the subject and the signature of every alert start with |
| `HoneyTraps__Alerts__MaxPerHour` | `20` | The most alerts in an hour, before the hourly summary |
| `HoneyTraps__Cloudflare__Enabled` | `false` | Also list blocked IP addresses in Cloudflare Zero Trust |
| `HoneyTraps__Cloudflare__AccountId`, `HoneyTraps__Cloudflare__ApiToken` | none | Your Cloudflare account and the API token (a secret) |
| `HoneyTraps__Cloudflare__ListName` | `Nabu blocked addresses` | The Zero Trust list; Nabu makes it if there is none |
| `HoneyTraps__Cloudflare__MaxEntries` | `1000` | The most entries the list may hold |
| `HoneyTraps__DecoyAddresses__UseBuiltIn` | `true` | Whether the built-in decoy addresses are bait |
| `HoneyTraps__DecoyAddresses__Paths__0`, `HoneyTraps__DecoyAccounts__Emails__0`, `HoneyTraps__DecoyTokens__Tokens__0`, `HoneyTraps__DecoyGuides__Ids__0` (`__1`, ...) | none | Your own bait |
| `HoneyTraps__<trap>__Enabled` | `true` | One trap: `DecoyAddresses`, `HiddenLink`, `HiddenField`, `DecoyAccounts`, `DecoyTokens` or `DecoyGuides` |
| `HoneyTraps__<trap>__Block` | as `HoneyTraps__Block` | Whom that trap blocks |
