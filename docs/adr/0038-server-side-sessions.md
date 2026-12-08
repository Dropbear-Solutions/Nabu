# 38. Server-side sessions

- Status: Accepted
- Date: 2026-12-07
- Requirement: SEC-12 (with SEC-01, SEC-09, USR-08); the v1 plan's D9
- Amends: ADR 0010 (the "signed-in devices" list it anticipated), ADR 0035 (what ends a session at once)

## Context

SEC-12 asks people to see their active sessions and revoke them. The sign-in cookie held the whole authentication
ticket, so the server kept nothing it could list or delete: a session could only be ended by changing the security
stamp, which signs out every browser at once and only at each one's next stamp check, up to five minutes later. The
extension's sign-ins were already server-side (OpenIddict authorizations, ADR 0010). The schema came first (commit
60a6357): `UserSessions` (random ID, user, ticket, created, last seen, expires, user agent, address).

## Decision

**Tickets in the database.** An `ITicketStore` (`UserSessionStore`) on the application cookie only
(`IdentityConstants.ApplicationScheme`), set through options (`AddOptions<CookieAuthenticationOptions>(…).Configure<UserSessionStore>`)
so the store comes from dependency injection. The external, two-factor and "remember this browser" cookies are
unchanged. Each session is a row: a random version 4 GUID (the only thing the cookie carries, inside the cookie's own
protection), the user, the ticket serialized with `TicketSerializer` and protected with Data Protection (purpose
`Nabu.UserSessions.v1`; the key ring is in the database, ADR 0018, so every server reads it), when it was created,
last seen and expires (the ticket's expiry, sliding over 14 days), and the browser's user agent (cut to 300
characters) and client address (after the forwarded headers of a trusted proxy, DEP-18; IPv4 clients as IPv4).

**On each request** the store reads the session by its key (one lookup by primary key). The last-seen time and the
address are written at most every five minutes, by one conditional update. Renewals (the sliding expiry, the security
stamp check, a refreshed sign-in after a profile or password change) rewrite the ticket; if someone else signs in on a
browser whose session is still open, the session becomes theirs as a new one. A session that was ended is never written
back. Every operation uses a database context of its own, so it never saves changes a request has not saved itself.

**Ending a session deletes its row.** That browser's next request is not signed in, and the cookie is deleted then
(during authentication, so a new sign-in on the same response still wins). Sessions end:

- from the list (below): one, or every other one;
- signing out: this one;
- changing or setting the password (`ChangePassword`): every other one, at once; the browser that did it stays;
- resetting the password from an emailed link: all of them;
- deactivating an account (`MemberDeactivationService`, ADR 0035): all of them, in the deactivation's transaction.
  The existing check of the account on every request (ADR 0035) stays as a second line.

**The list.** `/Account/Sessions` ("Signed-in devices", in the user menu) shows the person's browsers: a name from the
user agent ("Chrome on Windows", "Safari on iPhone"; a few lines of code that tell the common browsers and systems
apart, no library), when they signed in, when they were last active ("Now" for this one), and the address; this
browser is marked. Each has "Sign out" (this browser's signs out here), and "Sign out of every other browser" ends the
rest. The page also lists the person's signed-in browser extensions, the valid OpenIddict authorizations of the
extension's client for them, with when each signed in and was last active (its newest token), and "Sign out", which
revokes the authorization and its tokens: access tokens stop at their next use, because the API checks the
authorization on every request (ADR 0010). Someone else's session or authorization answers 404.

**Clean-up.** An hourly maintenance task deletes sessions whose expiry has passed.

**Upgrade (D9).** Existing cookies hold the whole ticket and no session ID, so they no longer sign anyone in: everyone
signs in again once after upgrading. The extension's tokens are not affected.

## Consequences

- Every request that carries the sign-in cookie costs one more lookup by primary key (with ADR 0035's check of the
  account, two).
- A browser closed without signing out stays listed until its session expires (14 days without use), and can be signed
  out from the list.
- Extensions signed in with the same account and scopes share one authorization (ADR 0010), so they are listed once
  and signed out together; the page says so.
- Losing the Data Protection key ring makes the cookies and the stored tickets unreadable: people sign in again, as
  they would have to with ticket cookies, and the old sessions are deleted when they expire.
- A copy of the database holds the tickets only protected, and a session ID alone signs nobody in: the cookie that
  carries it is protected too.
