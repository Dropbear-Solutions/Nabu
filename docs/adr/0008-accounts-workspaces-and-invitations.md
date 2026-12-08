# 8. Accounts, workspaces and invitations

- Status: Accepted
- Date: 2026-12-06

## Context

Milestone 3 adds local accounts (SEC-01, SEC-02, SEC-17), workspaces and roles (USR-02, USR-03) and invitations
(USR-04). The brief fixes the provisioning order and asks that sign-in pages never help an attacker, but it leaves
several details open.

## Decision

**Identity store.** Nabu uses `IdentityUserContext<NabuUser, Guid>`: users, logins, claims, tokens and passkeys,
but no Identity roles tables. Roles belong to a workspace membership (`WorkspaceMembers.Role`), not to the user.
The Identity schema (version 3, 128-character keys) is set in one place, `IdentityStore`, used by both the app and
the design-time factory; a unit test fails if the migrations drift from either model.

**Roles are checked against the database on every request.** `CurrentWorkspace` loads the signed-in user's
membership per request, so a role change or removal applies on the next click without waiting for the cookie to
be refreshed. A workspace always keeps at least one Owner: demotions and removals count Owners under
`UPDLOCK, HOLDLOCK`, so two Owners demoting each other at the same moment leave one Owner. Admins manage Editors
and Viewers but cannot create, change or remove Owners. Nobody can change or remove their own membership.

**First account.** While there are no accounts, the server logs a one-time setup code (12 characters, Crockford
base32, about 60 bits) and sends every visitor to `/Setup` (ADR 0003). The first account is created one request at
a time, becomes Owner of a new workspace, and has its email address marked confirmed: email may not be configured
yet, and the person proved control of the server. The code is held in memory, is retired once used, and is
re-issued after a restart while there are still no accounts. Running several web replicas before the first account
exists is not supported.

**Registration.** Invitation-only unless `Authentication:LocalAccounts:AllowSelfRegistration` is true. A
self-registered person becomes Owner of a new, empty workspace of their own and must confirm their email address
before signing in. Joining an existing workspace always needs an invitation.

**Invitations.** 256-bit random tokens; only the SHA-256 hash is stored. They expire after 7 days, inviting the
same address again replaces the earlier invitation, and a withdrawn or accepted invitation stops working. Opening
the link while signed out offers "create an account" for a new address or "sign in to accept" for an existing one.
A signed-in person can only accept an invitation sent to their own address. Creating an account from the link marks
the address confirmed, because the link itself proved the person receives mail there. Microsoft sign-in follows the
order in ADR 0003 and arrives in milestone 4.

**No account enumeration.** A wrong password, an unknown address and a locked account all get the same message.
"Forgot password" answers the same whether or not the address exists. Registering an address that already has an
account shows the same "check your email" page and emails the owner of that address instead. Only someone who knows
the password is told that an address still needs confirming.

**Several workspaces.** The data model lets a person belong to several workspaces. The active one is remembered in
the `__Host-nabu-ws` cookie and checked against the person's memberships on every request; the account menu offers
a switcher. This is the seam for multi-workspace features (USR-11, `v1`).

**Language and time zone.** The profile stores an IANA time zone and a culture. In v0.1 the culture only affects how
dates and numbers are formatted; the interface stays in English until L10N-01.

## Consequences

Role checks cost one indexed query per request, which is acceptable for v0.1 and keeps revocation immediate. The
Identity schema can move to a later version only through a deliberate migration. Account pages avoid confirming
whether an address exists, at the price of slightly less specific messages.
