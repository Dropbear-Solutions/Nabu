# 31. Trash, retention and purge

- Status: Accepted; amended 2026-12-10 (ADR 0084: the trash in the API)
- Date: 2026-12-07
- Requirement: LIB-08 (with LIB-03's folder deletion); supersedes the deleted-guide purge of ADR 0018

## Context

v0.1 soft-deleted guides: a deleted guide was invisible to everyone and removed for good by the storage clean-up
after `Storage:DeletedGuideRetentionDays` (30). Nobody could see or restore it in the meantime. v1 has folders, so a
deletion can take a whole subtree, and LIB-08 asks for a trash with restore and a retention each workspace can set.

Three things make this harder than a flag:

- A folder can be deleted after some of its guides were deleted on their own. Restoring the folder must not bring
  those guides back, and restoring one of those guides must not need the folder.
- Restoring must never give anyone access they did not have. Putting an item back into a folder that has since
  been deleted would hide it again; putting it at the top level could expose it to everyone.
- Purging must keep the database consistent (guides reference folders, folders reference their parents) and must
  not take items that belong to someone else's, still-restorable deletion.

## Decision

**One entry per deletion.** `TrashEntries` holds one row per deletion: the item that was deleted (a guide or a
folder), when, and by whom. Every item deleted with it carries the entry's ID in `TrashEntryId`, next to its
`DeletedUtc`. A database check constraint ties the two together (`CK_Guides_TrashEntry`, `CK_Folders_TrashEntry`):
an item is in the trash exactly when it carries its entry, so nothing can be hidden without being restorable and,
in time, purged.

- Deleting a guide makes an entry and marks the guide.
- Deleting a folder (Manage needed; never a personal space) makes an entry and marks the folder and everything below
  it that is not in the trash already, in one transaction. Items deleted on their own before keep their own entries.
- Every existing query that leaves out `DeletedUtc` rows keeps working: library, search, viewer, editor, API, media
  URLs, share links and exports all treat the items as gone, and the permission rule answers None for them.

**Who sees an entry.** Whoever could manage the deleted item if it were not deleted: owners and admins everything,
the guide's owner, and people with a Manage grant on the item or on a folder above it (down to the nearest
Restricted folder, as ADR 0025). `IPermissionService.ManageableTrash` is that rule in SQL for the list, and
`GetLevelsIgnoringTrashAsync` answers it per item; a test checks they agree. Anyone else gets "not found", as for
any item they cannot see. Restoring and "Delete forever" need the same.

**Restore puts things back, or somewhere private.** A restore clears exactly the items carrying the entry. The root
item goes back where it was. If that folder is itself in the trash, the item goes into the personal space of the
person restoring it instead (a folder moves there with its subtree, paths and boundaries rewritten). A personal
space is Restricted, so this never widens access: grants on the item and below it still count, role defaults and
grants from the old folders do not. The person is told where it went.

**Purge.** An entry leaves the trash for good when its workspace's retention ends: `Workspace.TrashRetentionDays`
(1 to 3650, set by admins on the settings page), or `Storage:DeletedGuideRetentionDays` when the workspace has no
setting of its own. `TrashPurgeTask` runs with the hourly maintenance, oldest entries first, two minutes at most per
run. A purge removes the entry's guides (with their steps, share links and exports, and the export files), its
folders, and the grants, tags and favourites that pointed at them; recordings only lose their link to the guide.
Screenshots and renditions are not deleted here: they may be shared with other guides (ADR 0027), and the storage
clean-up removes them once nothing has shown them for a day. "Delete forever" is the same purge, now.

A folder is purged with everything below it, so its subtree must hold nothing of another entry. Such entries are
always older (nothing inside a deleted folder can be deleted again), so with one retention per workspace they are
purged first, in the same run. "Delete forever" on a folder that still holds one is refused with an explanation.

**Concurrency.** Deleting, restoring and purging folders take an application lock per workspace
(`sp_getapplock`) for their transaction, as moving folders will (LIB-03), so two of them never rewrite the same
paths at once. A guide deleted by two people at once makes one entry: the second sees it already deleted.

**Upgrade.** Guides deleted before the upgrade each get an entry (deleted by: unknown) with their original deletion
time, so they appear in the trash and can be restored until their retention ends. No row is dropped.

## Consequences

- Deleted guides and folders can be restored for the whole retention; the "Undo" after a deletion is a restore.
- `StorageCleanupTask` no longer deletes guides; it only sweeps files. Its old setting keeps working as the default
  retention, so installs that changed it keep their number of days.
- Shortening a workspace's retention removes older items at the next purge, within the hour; the settings page
  says so.
- Pages (PAG-01, v1.0) join the trash as a third item type: the entry and the check constraint carry over unchanged.

*Amended 2026-12-10 (ADR 0084):* the trash is in the API too. `GET /api/v1/trash`, `POST /api/v1/trash/{entryId}/restore`
and `DELETE /api/v1/trash/{entryId}` do what the Trash page does, with the same rule (Manage on the item, as if it were
not deleted), for entries of the request's workspace only; Guests get 404 there and from the page's handlers. Deleting
a guide through the API answers its trash entry when asked with `Prefer: return=representation`.
