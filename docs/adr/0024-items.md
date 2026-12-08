# 24. Items: one permission model for folders, guides and pages

- Status: Accepted
- Date: 2026-12-07
- Requirement: LIB-03, USR-06, PAG-01, COL-01, LIB-08

## Context

v1 adds folders now and Pages in v1.0. Pages need the same folders, tags, permissions, trash, versions, approvals,
comments, sharing and exports as guides; the brief asks for that code to be shared, not duplicated.

## Decision

- An **item** is a folder, a guide or a page, named by `ItemRef(ItemType, Id)`. `ItemType` is stored as a number
  (Folder 0, Guide 1, Page 2) and never renumbered.
- Everything that applies to items in general references `(ItemType, ItemId)`: grants now; tags, favourites, trash,
  comments, versions, approvals, share links, exports and view events as they arrive. Guides and pages keep their own
  tables for their own content.
- Every guide is in a folder (`Guides.FolderId`, required); pages will be too.
- `IPermissionService` answers for any item. Guide-specific code (`GuideAccess`, the guide policies) sits on top of it.

## Consequences

- Pages (M16) plug into permissions, folders and the rest by adding `ItemType.Page` cases rather than parallel code.
- Item references have no foreign key (they point at different tables), so deleting an item also deletes its rows in
  the item tables; the purge code owns that.
