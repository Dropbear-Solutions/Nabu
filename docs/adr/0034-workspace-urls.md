# 34. Workspace addresses: library and admin pages under /w/{slug}

- Status: Accepted
- Date: 2026-12-07
- Requirement: USR-11 (the v1 plan's D14; with USR-08 for who is an active member, SEC-15 for the 404 rule);
  supersedes how ADR 0008 chooses and switches the active workspace

## Context

A person could belong to several workspaces since v0.1, but no address said which one. The library was `/`, the
trash `/trash` and the admin pages `/Workspace/…`, all showing the "current workspace": a cookie
(`__Host-nabu-ws`) set by a form in the user menu. A link to a folder, a bookmark or a second browser tab opened
whatever workspace the cookie named at the time, and the API calls a page's scripts made went to the cookie's
workspace even when the page showed another one, because another tab had switched since.

USR-11 asks for a workspace switcher in the navbar. The v1 plan (D14) settled the shape: library and admin pages
move under `/w/{slug}/…`; guide and page links stay ID-based and resolve their own workspace; old library URLs
redirect; the `X-Nabu-Workspace` header stays for API clients. Workspaces have a `Slug` column (unique when set,
empty for workspaces from before); this milestone adds no other schema.

## Decision

**Addresses.**

| Page | Address | Before |
|---|---|---|
| Library: all guides, a folder, favourites, search, filters and order (all in the query string, as before) | `/w/{slug}` | `/` |
| Trash | `/w/{slug}/trash` | `/trash` |
| Members, settings, tags, teams: every page of `Pages/Workspace` | `/w/{slug}/members`, `/w/{slug}/settings`, … | `/Workspace/Members`, … |
| Guide, editor, share link, account pages, the API | unchanged: `/guides/{id}`, `/guides/{id}/edit`, `/s/{token}`, `/Account/…`, `/api/v1/…` | |

One Razor Pages route convention (`WorkspaceRouteConvention`, registered in `NabuWebSetup`) moves the pages, rather
than each page's `@page` line, so a new page in the Workspace folder moves too (its route parameters are kept:
`Workspace/Teams/{teamId?}` becomes `w/{slug}/teams/{teamId?}`). It keeps each page's old route for GET and HEAD
only. A slug in an address is matched whatever its case.

**The address decides the workspace.** `CurrentWorkspace` works out the workspace of a request, in this order:

1. the slug in a library or admin address;
2. the `X-Nabu-Workspace` header (API clients such as the extension, and the scripts of a page, below);
3. on a guide's pages, the guide's own workspace;
4. otherwise the current workspace: the one the cookie names, or else the first the person joined.

Only active memberships count: a membership deactivated in that workspace (USR-08) is as good as none. A middleware
before authorisation handles library and admin addresses. Someone who is not an active member of the workspace in
the address gets 404, as for any item they cannot see (ADR 0011): nobody can tell a workspace they are not in from
one that does not exist. For a member, the workspace becomes their current one (the cookie is updated when it
names another). A visitor is sent to sign in, and comes back to the same address.

**Old addresses redirect.** A GET or HEAD of `/`, `/Index`, `/trash` or `/Workspace/{page}` is answered with 302 to
the same page of the person's current workspace, with the query string unchanged, so `/?folder=…&q=…` keeps its
view. The redirect is temporary and `no-store`, because where it leads depends on who asks. Other methods at an old
address get 405: every form is rendered with the new addresses. Visitors at `/` are still sent to sign in (or to
set-up on a new server), and someone in no workspace stays at `/`, which tells them so.

**Links name the workspace.** Endpoint routing reuses route values only for links to the same page, so
`asp-page="/Trash"` on the library page would lose the slug, and a link from a guide or account page has none to
reuse. `WorkspaceUrlHelperFactory` wraps the URL helper that `asp-page`, `Url.Page` and `RedirectToPage` use: a
link to a library or admin page that names no workspace gets the request's (in the order above). A page filter
works the request's workspace out before the handler runs, so links never wait for the database. With no workspace
to name (a visitor), a link to the library goes to `/`. So on a guide of Globex, opened while Acme is current,
"All guides" and the navbar lead to `/w/globex`, and moving the guide to the trash returns to Globex's library;
opening a guide does not change the current workspace.

**Scripts act on their page's workspace.** The layout puts the page's workspace in
`<meta name="nabu-workspace">`, and `site.js` sends it as `X-Nabu-Workspace` with every same-origin call to
`/api/`. A tab left open on one workspace keeps acting on it after another tab opens another workspace (which
changes the cookie).

**The switcher.** People in more than one workspace get a dropdown at the start of the navbar: a button showing the
current workspace's name (its accessible name is "Workspace: {name}"), and a menu labelled by it with every
workspace they are an active member of, the current one marked (Bootstrap's `active` class, `aria-current="true"`
and a check mark). Each entry is a link to that workspace's library; opening it makes it the current workspace. It
uses Bootstrap's classes only, so it follows the colour mode (ADR 0030), and its text is localised (ADR 0029). It
replaces the switch forms in the user menu; the `Account/SwitchWorkspace` form keeps working and now opens the
chosen library.

**Slugs.** `WorkspaceSlugs` makes a slug from the workspace's name:

- compatibility-decomposed (NFKD) so accents drop off (é is e, full-width letters become ASCII); ß, æ, œ, ø, ł, đ,
  ð, þ and ı become ss, ae, oe, o, l, d, d, th and i; apostrophes are left out;
- lower-case ASCII letters and digits, with one hyphen for every run of anything else (letters of other scripts
  included), none at either end;
- at most 48 characters, cut between words where that keeps most of the name;
- `workspace` when nothing is left (a name in Cyrillic or Japanese, say);
- unique on the server: when taken, `-2`, `-3`, … is added (up to the column's 60 characters);
- `new`, `create`, `join` and `switch` are kept free for addresses Nabu may add next to workspaces under `/w/`, and
  always get a suffix.

A workspace gets its slug when it is created, in the transaction that creates it with its owner's account. A
workspace from before gets one when the server starts, oldest first, so the oldest of several with one name keeps
the slug without a suffix. One still without a slug at its first use (made by a server of an earlier version during
a rolling upgrade, say) gets it then. Each slug is written by one statement that only fills an empty slug, and the
unique index decides between two workspaces that want the same one: the other tries the next candidate. Several
servers starting together therefore never give one slug twice, nor two slugs to one workspace.

**Slugs do not change.** Renaming a workspace keeps its slug, and the settings page shows the address and says so.
Owners cannot change a slug in v1: with no record of old slugs (and no schema for one in this milestone), every
link, bookmark and history entry with the old address would stop working, with a 404 that looks like a removed
workspace. If people need it later, a table of former slugs that redirect to the workspace's current address, and a
field on the settings page, can be added without changing anything here. A server administrator who must change a
slug can update `Workspaces.Slug` in the database (lower-case letters, digits and single hyphens, unique),
accepting that the old addresses stop working.

## Consequences

- An address now names its workspace: a link to a folder (`/w/acme?folder=…`) opens that workspace for any member,
  whichever was current, and opening it makes it the current one.
- Bookmarks and links to the old addresses keep working through the redirect, and open the current workspace, as
  they always did.
- Reverse proxies need no change, unless they only pass some paths on; `/w/` must then be added. The redirects are
  temporary and not cached.
- A form left open in a browser across the upgrade posts to an old address and gets 405; reloading the page fixes
  it.
- API clients are unchanged: the header names the workspace, and without it the current one is used. A plain link
  from a page to an API address (the zip of a bulk export) carries no header, so it uses the current workspace.
- `--migrate-only` gives no slugs: the next start of the server does, or the workspace's first use.
- Pages added to `Pages/Workspace` move under `/w/{slug}` without further work; a library or admin page added
  elsewhere is added to `WorkspaceRoutes.IsWorkspacePage`.
