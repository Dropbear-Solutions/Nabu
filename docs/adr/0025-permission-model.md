# 25. Permission model: roles, grants, teams, inheritance, Restricted folders, guests

- Status: Accepted
- Date: 2026-12-07
- Requirement: USR-05, USR-06, USR-07, SEC-15, WP-1 (permission service), WP-3 (amended for M6); supersedes the guide rule of ADR 0003 and ADR 0011

## Context

v0.1 had one rule for guides (ADR 0003): private to the owner unless shared, Owners and Admins see everything, a share
gives View or Edit, the role caps it. v1 adds nested folders, teams, guests, Restricted folders and inherited grants,
and the brief asks for one permission service that every page, endpoint, search, media URL, export and hub uses. The
maintainer chose the role defaults on 2026-12-07.

## Decision

**Levels**, from least to most: None, View, Comment, Edit, Manage (share, change permissions, move, delete, restore,
transfer). Each includes those below. Stored as numbers.

**The rule** (`PermissionRules.Resolve`, pure code, unit-tested by example and by property):

1. Not a member of the item's workspace, or the item (or a folder above it) is deleted: None.
2. Owners and Admins: Manage on everything, Restricted folders and personal spaces included.
3. Role default, only where no Restricted folder is at or above the item: Editors and Viewers can View. Guests get
   nothing by default.
4. The item's owner: Manage.
5. Grants, to the person or a team they belong to, on the item or on any folder above it, inherited downwards. A
   Restricted folder stops everything from above it: inside it only grants on it or below it count. (We read "only
   explicit grants apply" strictly, as "inheritance is broken here", which is the safe reading for a privacy feature.)
6. The highest of these, capped by the role: Viewers and Guests reach at most Comment; Editors and above, Manage.
7. **No deny rules.** Giving more never takes anything away; a property test checks it for every combination.

Creating items in a folder needs the Editor role or above, and either a folder outside Restricted folders (the Editor
default: "View, plus create") or Edit on the folder. Unredacted originals (PRV-07) are for Owners and Admins only.

**Personal spaces.** Each person has a personal folder per workspace (kind Personal, Restricted, Manage granted to
them), made on first use. New guides go there until a folder is chosen. The v0.1 upgrade moves every guide into its
owner's personal space and turns every share into a grant of the same level on the guide, so **nobody can see or do
more or less after upgrading**; the upgrade test checks every person against every guide. v0.1's `GuideShares` table is
kept, unused, for one release and then dropped.

**Guests** are workspace members with the role Guest (stored as -1, below Viewer, so every `>=` check stays right). They
reach items only through grants on the item or a folder above it, to them or to a team they are in, and see them only
through a "Shared with you" list: never the folder tree, search beyond what is shared, or the member list. Workspace
share links do not open for Guests.

**The service.** `IPermissionService` (scoped, results cached for the request) resolves one item, many guides at once
(lists, a fixed number of queries whatever their number), loads a guide with its level for the guide policies, and
gives `VisibleGuides`, an `IQueryable` filter that applies the same rule inside SQL (NFR-03): owner, or role default
with no Restricted folder (`BoundaryPath` null), or a grant on the guide, or a grant on a folder whose path is a prefix
of the guide's folder path and lies at or below the boundary. The guide policies, the media authoriser, the share-link
page, the library and search, and the export job all use it.

**Membership ends access.** Removing a member deletes their grants and team memberships in that workspace, as v0.1
deleted their shares.

## Amendment (M6, 2026-12-07): giving access, teams and guests

- **Who gives access.** Anyone who manages an item (its owner, Manage on it or on a folder above it, owners and
  admins) gives people and teams View, Comment, Edit or Manage on it, changes their level and takes it away, through
  the item's share dialog or `/api/v1/{guides|folders}/{id}/access` (`GrantService`). Someone who can see the item but
  not manage it gets 403; someone who cannot see it, 404 (both IDOR suites cover every route). Personal spaces are not
  shared this way. A grant is one row per item and person or team, written with one `MERGE`, and every change raises
  `access.granted` (with the previous level) or `access.removed` for the audit log. The SHR-01 `/shares` routes stay
  for people only, with View or Edit, and keep raising `share.created` and `share.removed`.
- **Caps when giving.** A person is offered only up to what their role allows (Viewers and Guests: Comment), and a
  request for more is refused rather than silently lowered. Owners and admins already manage everything, and a
  guide's owner already manages it, so none of them is offered. A team can be given any level: each member is still
  capped by their own role when access is worked out (rule 6), so a team never lifts anyone above their role.
- **What the dialog shows.** Access given on the item, then the access reaching it from the folders above (down to the
  nearest Restricted folder, as rule 5 reads), read-only and named by folder. The name of a folder the person asking
  cannot see is left out.
- **Teams (USR-05).** Admins create, rename and delete teams on the Teams page and choose who is in them (active
  members only, Guests included). Deleting a team deletes the access it was given; its members keep their own. Every
  change is audited (`team.*`).
- **Guests (USR-07).** Admins invite Guests like anyone else. The member policy of the API now admits Guests, because
  everything behind it is filtered by this service: the guide list and search show only what is shared with them, the
  tag list only the tags on those guides, and the folder tree is empty; folder pages answer 404. The member list, the
  Teams page, sharing and recording stay closed to them. Guests can be found and shared with in the share dialogs and
  in bulk sharing.

## Amendment (2026-12-09): Guests have "Shared with you", and 404 everywhere else

v0.5's acceptance criterion 3 says a Guest gets 404 on the library, search and the member list. Until now a Guest
opened the library and its search, filtered to what was shared with them. Now:

- **Their home is "Shared with you"** (`/w/{slug}/shared`): the guides and pages that grants reach (on the item or a
  folder above it, to them or to a team they are in), newest first, a page at a time. No folder tree, no search, no
  filters. Signing in, the navbar, the logo and the workspace switcher take a Guest there: a link to the library of a
  workspace where the person is a Guest is made to point to this page, in one place (the URL helper and the redirect
  from the old addresses). Anyone else who opens it is sent to the library.
- **404 for the rest.** The library (`/w/{slug}`, any folder, view or query) and the trash answer 404 to a Guest.
  `GET /api/v1/guides`, `/api/v1/pages` and `/api/v1/folders` need a new policy, `LibraryReader` (Viewer or above).
  When any role policy refuses a Guest (the member list, the member and team APIs, the admin pages, the bulk share
  candidates, creating and recording), the answer is 404, not 403 or the access-denied page: to a Guest, what is not
  shared with them does not exist.
- **Unchanged.** A shared guide or page opens as before, with its comments (at most Comment). The tag list and the
  favourites routes stay open, limited to what is shared. The extension's side panel uses the guide list, so it shows
  a Guest nothing.

## Consequences

- One rule, tested once as pure code and once across every surface (the permission matrix integration test checks the
  API, the viewer page, images, editing, sharing, exports and the library against the rule for 297 combinations,
  with grants to people and to teams at every level, and the folder, guide and page actions by level).
- A Viewer who owns a guide (after a demotion) can now comment on it, not only read it: the cap is Comment.
- A grant on a folder costs one row however many guides it holds; checking it costs a prefix comparison.
