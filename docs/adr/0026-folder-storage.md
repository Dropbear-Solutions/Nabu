# 26. Folder storage: parent ID with a materialised path

- Status: Accepted; the folder commands were added in M5 (see "Commands" below)
- Date: 2026-12-07
- Requirement: LIB-03, USR-06, NFR-03

## Context

Folders nest (LIB-03), permissions are inherited down the tree with Restricted folders breaking inheritance (ADR 0025),
and the library must filter by permission inside SQL for 100,000 guides (NFR-03). The brief asked to choose between a
parent ID with a materialised path and a closure table.

## Decision

- Each folder has `ParentId` and `Path`: `/` followed by each ID from the top level down to the folder, as 32
  lower-case hexadecimal digits and `/` (for example `/0193…/0194…/`). The folder's ancestors are in its own path, and
  its subtree is every folder whose path starts with it, one indexed prefix query. Depth is limited to 10, so a path
  always fits its column (`varchar(331)`, ASCII).
- Each folder also stores `BoundaryPath`: the path of the nearest Restricted folder at or above it (itself if it is
  Restricted), or null. A grant on folder G reaches folder F when `F.Path` starts with `G.Path` and, if F has a
  boundary, `G.Path` starts with `F.BoundaryPath`. The role default applies when `BoundaryPath` is null.
- Moving a folder or changing whether it is Restricted rewrites `Path` and `BoundaryPath` for its subtree in one
  set-based statement, in the same transaction (LIB-03 milestone).
- A closure table was not chosen: it needs a row per ancestor pair, more writes on every move, and a join where a prefix
  comparison does.

## Consequences

- Reading permissions needs no recursion; writing a move touches every folder below the moved one, which is cheap for
  realistic trees.
- Paths contain IDs only, so renaming a folder changes nothing else.

## Commands (M5, LIB-03)

- **Create.** Editors and above, at the top level or in a folder where they may add things (outside Restricted
  folders, or with Edit inside one). The folder takes its parent's boundary. Whoever makes a folder gets a Manage
  grant on it, as the owner of a guide manages the guide; that grant reaches what others later put in the folder.
  At most ten levels deep (`Folder.MaxDepth`).
- **Rename** needs Edit; **move**, **delete** (to the trash, ADR 0031) and **Restricted** need Manage. A personal space
  is never renamed, moved, deleted or opened up.
- **Move** rewrites `Path` and `BoundaryPath` for the whole subtree in one statement: boundaries inside the subtree
  move with it, the others become the new parent's. A folder cannot go into itself or below itself, and the deepest
  folder of the subtree must stay within the depth limit. Grants on the folder and below it move with it; what folders
  above passed down now comes from the new place.
- **Restricted on** sets the boundary of every folder below that had none, or one above this folder, to this folder;
  **off** gives the folders whose boundary was this folder the parent's boundary. Restricted folders further down keep
  their own.
- **Moving a guide** needs Manage on the guide and the right to add guides to the folder.
- Every change to the shape of the tree (create, move, Restricted, delete, restore, purge) holds an application lock
  per workspace (`sp_getapplock`) for its transaction.
- The tree shows each person the folders they can see (`IPermissionService.VisibleFolders`, which agrees with the
  per-item rule). A folder whose parent they cannot see is shown at the top level, so nothing of the hidden parent
  shows. Moves and Restricted changes are audited (`folder.moved`, `folder.restriction_changed`, `guide.moved`).
