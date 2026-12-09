# 75. Security and administration gaps: signing members out, sharing policy, embed sites per link

- Status: Accepted
- Date: 2026-12-09
- Requirement: SEC-12, ADM-03, SHR-05, SHR-06
- Builds on: ADR 0035 (deactivating members), ADR 0038 (server-side sessions), ADR 0060 (share-link passwords,
  expiry and embeds), ADR 0073 (ASVS level 2)

## Context

The v1 gap report left a few security and administration features part-done. This record keeps the decisions that
are not obvious from the code.

## Decision

### Signing a member out everywhere (SEC-12)

ADR 0038 let people end their own sessions, and ADR 0073 gave the server's operator a command to sign anyone out. A
workspace admin could only end a member's sign-ins by deactivating them, which also hands their content over.

- **Owners and Admins sign a member out** from the Members page or `POST /api/v1/workspace/members/{userId}/sign-out`.
  It does what the operator's command does: their sessions are deleted (each browser is signed out at its next
  request), a new security stamp keeps any older cookie out, and their extension authorizations and tokens are
  revoked, refresh tokens included. Their membership, role and content are untouched; they can sign in again at once.
- **It is account-wide.** A sign-in is to the server, not to a workspace, so there is nothing narrower to end. The
  harm an admin can do with it is to make someone sign in again, and it is audited (`member.signed_out`, with the
  number of browser sessions), so the rules of every other member change are enough: an Admin never signs out an
  Owner, and nobody signs themselves out this way (their Sessions page does that, keeping the browser they use).
- **Personal access tokens stay.** They are not sign-ins: scripts use them, and the person revokes them on their
  Tokens page (deactivation revokes them, ADR 0037).
