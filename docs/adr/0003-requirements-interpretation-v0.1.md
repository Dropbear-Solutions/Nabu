# 3. How the v0.1 brief maps onto the requirement IDs

- Status: Accepted
- Date: 2026-12-06

## Context

The v0.1 build brief asks for some behaviour that the requirements document tagged `v1`, uses two IDs the
document did not define (SEC-16, SEC-17), and leaves some `MVP` items unmentioned.

## Decision

The requirements document was updated to version 0.3:

- **New IDs:** SEC-16 (Microsoft Entra ID sign-in) and SEC-17 (password and lockout policy from configuration),
  both `MVP`.
- **Moved to MVP** because the brief requires them: CAP-17 (delete the last step while recording), GEN-07
  (thumbnails, WebP), IMG-08 (non-destructive annotations), SEC-11 (rate limiting and lockout).
- **Split:** CAP-10 now covers select, checkbox and radio changes (`MVP`); keyboard shortcuts moved to the new
  CAP-26 (`v1`).
- **Reworded:** SEC-04 now covers OIDC providers other than Microsoft (`v1`). ADM-10 is a read-only email panel
  with a "Send test email" button; the provider is configured in `appsettings.json`, not in the database.
- **ANL-07** (privacy-friendly analytics, `MVP`) is met by shipping no third-party scripts or trackers, enforced
  by the Content Security Policy. View counts arrive with ANL-01 (`v1`).
- **SEC-10** encryption at rest is supported through an optional AES-256-GCM blob store decorator (ADR 0006).
- **First user:** the first account (local or Microsoft) becomes Owner only after entering a one-time setup code
  printed in the server log, so a freshly exposed instance cannot be claimed by a stranger.
- **Guide visibility:** guides are private to their owner by default. Owners and Admins can view and edit every
  guide in the workspace; Editors record and see their own guides plus guides shared with them; Viewers cannot
  record and see only what is shared with them. A user's role caps what a share can grant.
- **Invitations and Microsoft sign-in:** as the brief specifies, a pending invitation is accepted when the email
  claim of a Microsoft sign-in matches the invited address. The maintainers accepted the residual risk that a
  tenant administrator can set a user's mail attribute to someone else's address; the tenant allow-list
  (`AllowedTenantIds`) is the recommended mitigation.

## Consequences

Feature checkboxes are ticked against the updated document. Items outside this list stay out of v0.1.
