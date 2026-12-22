# 91. Honey traps: bait that blocks whoever touches it, here and at Cloudflare

- Status: Accepted
- Date: 2026-12-22
- Requirement: SEC-20
- Builds on: ADR 0022 (events), ADR 0035 (ending an account's access), ADR 0038 (server-side sessions), ADR 0084 (what
  belongs to no workspace, for the server's workspace), ADR 0088 (the Cloudflare Tunnel), ADR 0089 (emails)

## Context

A server on the internet is probed all day: scanners ask for other systems' configuration files and sign-in pages,
crawlers copy whatever they reach, and someone who got hold of an account or an old file looks around for more. Rate
limits (SEC-11) slow them down, and the audit log records some of it, but nothing stops them or tells the operator. The
aim: bait that nobody using Nabu normally ever touches, so that whoever does is blocked at once, by account, by IP
address or both, on this server and in Cloudflare Zero Trust, with an email that says what happened; all of it with one
switch, off by default.

Three things make this harder than it looks. Traps on `GET` addresses can be sprung in someone else's name: any page can
hold `<img src="https://nabu.example.com/.env">`. Blocking the wrong address shuts out everybody behind it. And whoever
attacks has more addresses than the operator has patience for emails.

## Decision

**Six traps** (`HoneyTrapKind`), each with a switch of its own. Three work at once: decoy addresses (`DecoyAddresses`:
what scanners ask for, and nothing people or browsers ask for by themselves), a hidden link on every page with a
`robots.txt` that warns crawlers off it, and a hidden field on the public forms. Three need bait of the operator's:
accounts, API tokens, and guides or pages. Bait can never be something real: a decoy address is only looked at when no
endpoint answers the request, an account or token only once it is found not to exist, and seeing a decoy guide in the
library, which loads its thumbnail, is not opening it (`OpensItemAttribute` marks what is).

**A trap blocks the account when someone is signed in, otherwise the IP address** (`HoneyTraps:Block`; `Both`, `User`,
`Address` and `None` are the others, also per trap). Not both by default: an account can be blocked without shutting out
the colleagues who share its address.

**A block is a row in `AccessBlocks`, not a change to the account.** Deactivation (ADR 0035) hands someone's content to
someone else, for good; a honey trap must be able to be wrong. The account's sessions and extension sign-ins end, and it
is refused wherever it is used: at sign-in (`CanSignInAsync`), and on every request once it is known who makes it, which
covers access tokens and API keys. Those are not revoked, so letting the account back in restores them.

**"On the server" is Nabu itself.** Through the tunnel every request comes from the `cloudflared` container, so a
firewall on the host never sees the visitor's address; Nabu does (`CF-Connecting-IP`, DEP-18). Blocked addresses are
refused first of all, before any file or page, from a list in memory (`BlockList`) that is read again at once after a
change here and every ten seconds for changes made elsewhere. An IPv6 visitor is their /64 network, as for the rate
limits. Addresses are let back in after 7 days unless set otherwise: they change hands, and Cloudflare's lists are not
endless.

**At Cloudflare, a Zero Trust IP list.** Nabu keeps the list; an Access policy on Nabu's hostname, which the operator
makes once, refuses who is on it before any login page. The list is compared with the blocks there are and only the
difference is sent (`CloudflareAddressList`), so a failed try, a block that ran out, one that was lifted and an entry
someone deleted by hand are all put right by the next comparison: after each incident, and every hour. Entries say whose
they are; others' are never removed. IPv6 networks go in a request of their own: Cloudflare refuses a whole request for
one entry it does not take, and documents networks on such lists for IPv4 only. The API token needs one permission (Zero
Trust: Edit). Cloudflare is called by a background job with a worker of its own, never while a visitor waits, and its
failure delays neither the block nor the alert.

**Only what a visitor does themselves blocks them.** Browsers say when another page made a request (`Sec-Fetch-Site` and
`Sec-Fetch-Dest`) and when they load a link ahead of time (`Sec-Purpose`), and no page can change that: something
embedded or loaded ahead is ignored, a link that was followed is reported and blocks nobody. The hidden link names its
visitor, encrypted, so a copy sent to someone else does not work on them. The form field, accounts and tokens are safe
by nature: another site cannot send Nabu's antiforgery token or an `Authorization` header.

**Some are never blocked:** addresses on private networks and of trusted proxies, which are more likely everybody's than
a visitor's, and those the operator lists. The operator can always let someone back in from the command line, for the
only Owner who tries a trap while signed in.

**Alerts** go to one configured address (or several), and their subject and signature both start with a configured
prefix, `[ALERT]`. Each says what, who, from where, who is blocked and how to undo it. What the visitor sent is written
so that no mail app makes a link of it. At most 20 an hour, then one summary an hour.

**The people who run the server** see it all: the Honey traps page and the incidents of strangers in the audit log are
for the Owners of the server's workspace (ADR 0084, now `ServerWorkspace`).

## Consequences

- A program that sends such headers itself (`Sec-Fetch-Site: cross-site`) escapes the traps that are addresses. It could
  as well leave the bait alone, which is public in this repository; the operator's own bait is not.
- A link opened from a mail app cannot be told from an address typed by hand, so someone can be tricked into being
  blocked. The alert comes at once, and letting them back in is one click.
- The Access policy cannot be checked by Nabu, whose token may not read policies. Without it the list does nothing,
  which the guide says in bold and `honey-traps test` cannot tell.
- Everyone is refused with a 403 page that says so and shows their address, rather than with silence: some of them are
  there by mistake.
- At most 10,000 addresses are blocked at once, the latest: someone with a large IPv6 network could otherwise make the
  list grow until reading it slowed everybody down.
- Two new tables, `HoneyTrapIncidents` (kept 90 days, part of a person's data) and `AccessBlocks`.

## Alternatives considered

- **The host's firewall** (`iptables`, `ufw`, fail2ban). It would block the tunnel, or nothing: see above.
- **Cloudflare's IP Access Rules or a WAF custom rule** instead of a Zero Trust list. They would need no Access
  application, but they live in the zone's settings rather than the Zero Trust console, need a token that can change the
  zone's firewall, and would not show next to the tunnel that Nabu is reached through.
- **Nabu making the Access application and policies.** Fewer steps, but a token that can change who reaches every
  application of the account, and a mistake that shuts everyone out. Making one policy by hand is safer.
- **Identity's lockout** (`LockoutEnd`) for accounts. Resetting the password lifts it, it does not stop access tokens, and
  it would tell the person that they failed to sign in too often.
- **Revoking tokens and API keys.** Safer if the account is taken over, but not to be undone; the page and the guide say
  to look through them before letting someone back in.
