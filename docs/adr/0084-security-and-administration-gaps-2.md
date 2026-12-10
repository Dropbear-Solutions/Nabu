# 84. Security and administration gaps (2): scopes as the brief names them

- Status: Accepted
- Date: 2026-12-10
- Requirement: SEC-08
- Amends: ADR 0037 (the scopes), ADR 0074 (the guide scopes no longer reach pages)

## Context

An audit of Nabu against its v1 brief found gaps in security and administration. This record collects the decisions
taken to close them, one section each.

**Scopes (SEC-08).** The brief lists the scopes `guides:read`, `guides:write`, `pages:read`, `pages:write` and `admin`.
Nabu called the last one `workspace:admin`. And when pages got scopes of their own (ADR 0074), the guide scopes kept
reaching pages (`ApiScopes.Satisfies`), so that tokens made before then kept working. A person who made a token with
only `guides:read` for a script that reads guides could therefore read every page they can open as well, which is not
what the checkbox says.

## Decision

### Scopes (SEC-08)

- **`admin` is the scope's name.** It is the name listed on the token pages, declared by the endpoints, stored with new
  tokens, named in `WWW-Authenticate` and in the OpenAPI document. `workspace:admin` stays a synonym: a token made with
  it (a script that fills the form, a test) gets `admin`, and a stored value that still holds it reads as `admin`
  (`ApiScopes.Normalize`), so nothing that names the old scope stops working.
- **Each scope reaches only its own calls.** `ApiScopes.Satisfies` is gone: a token has a scope or it does not. The
  guide scopes reach no pages, as the page scopes already reached no guides. Starting a bulk export that names pages now
  needs `pages:read` as well, since exporting reads them.
- **Existing tokens keep what they had, through a data migration.** The forward-only migration
  `AdminScopeAndPageScopesForGuideTokens` rewrites the stored scopes once: `workspace:admin` becomes `admin`, and a
  token with `guides:read` or `guides:write` is given `pages:read` or `pages:write`. Nothing is removed. The table is
  small (one row per token), so it runs inside the migration rather than as a background job. Down puts the old name
  back and leaves the page scopes, which older versions know.
- **The OpenAPI document names each call's scope** as the role name of its bearer security requirement (OpenAPI 3.1
  allows role names for any scheme), and the bearer scheme's description lists every scope with what it allows.

Keeping the synonym only, without the migration, was the other choice for the name. It would have left two spellings
in the database for good, and every place that reads scopes would have to know both. The migration makes the stored
data say what the pages show; the synonym only protects callers. Keeping `Satisfies` for old tokens only (a flag per
token) was the other choice for the guide scopes; giving them the page scopes outright says the same thing in the one
place every check already reads, and a person who wants a token without pages can now untick them.

This tightens what a scope allows, which ADR 0064's versioning policy keeps for a new major version. It is a security
fix, which the policy allows within version 1, and no existing token loses anything: only tokens made after the
upgrade with the guide scopes alone reach less than they would have.

## Consequences

- A token made with only the guide scopes reaches no pages. Scripts that make tokens through the form and then read
  pages must tick the page scopes.
- Every token made before the upgrade has the page scopes if it had the guide scopes. The upgrade test
  (`UpgradeFromV05Tests`) holds a v0.5 token and checks it still reads and makes pages and reaches the members API.
- `docs/api.md` and `docs/upgrading.md` describe the scopes; the token pages list `admin`.
