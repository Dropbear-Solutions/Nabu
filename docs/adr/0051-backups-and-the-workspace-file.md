# 51. Backups, and the workspace file

- Status: Accepted; amended 2026-12-09 (checksums in the backup manifest, checked before a restore)
- Date: 2026-12-07
- Requirement: DEP-09, EXP-08
- Builds on: ADR 0017 (exports), ADR 0023 (the audit database), ADR 0027 (content-addressed images), ADR 0043
  (originals and the redaction review), ADR 0050 (stores); gap report milestone M12 and conflict C15
- Amended by: ADR 0059 (schema version 2 holds pages; version 1 files are still read)

## Context

Two requirements sound alike and are not:

- **DEP-09, backup and restore:** put the server back as it was after a disaster, every workspace and the audit log
  included.
- **EXP-08, full workspace export:** move one workspace somewhere else (another server, or beside other workspaces on
  the same one), with nothing lost that matters to the people who use it. C15 adds that IDs and people differ between
  servers, and that an import may go into a new workspace or an existing one.

The guide file (EXP-09, ADR 0017) cannot serve either: it holds flattened images and no layers, permissions or
comments.

## Decision

### Backups are the databases and the files, as they are

`backup` writes a folder holding SQL Server's own backups of both databases (copy-only, with checksums, so a backup
routine the database administrator runs is not disturbed), every stored file byte for byte (sealed files stay
sealed), and a manifest naming the Nabu version and last migration. `restore <name> --yes` takes each database
offline, restores it over the old one (moving its files to the paths SQL Server uses on this machine), provisions
again so Nabu's login matches, and copies the files back. Both run with the administrator's connection, as
`db provision` does, from the Compose `tools` service; the running server never has that connection.

- A backup restores onto the same version or a newer one; a backup made by a newer Nabu (an unknown migration) is
  refused.
- SQL Server writes its backup files itself, so it must reach the backup folder: in Compose the volume is mounted at
  the same path in both containers; elsewhere `Backup:SqlServerPath` names the folder as SQL Server sees it.

### The workspace file is content, with new IDs on import

A zip archive (`docs/workspace-export.md`): `workspace.json` (settings, people, members, teams, tags, redaction rules,
folders with grants), one entry per guide (steps with their layers, kept originals, open redaction reviews, grants,
comments), and `files/` (screenshots, originals and the logo, decrypted, each once). It is written by
`workspace export` and read by `workspace import`, both run by the operator.

- **One entry per guide** keeps memory bounded both ways: the exporter writes guides a batch at a time, the importer
  reads one at a time. `workspace.json` lists the entries.
- **Layers, not flattened pixels.** Screenshots are exported as stored, with their crop, highlight, blurs and
  redactions as layers, so editing goes on after an import. The file is therefore as sensitive as a backup: writing
  one is audited ("Workspace exported"), and the documentation says to treat it so.
- **Everything gets new IDs.** The file's IDs only link its parts together, so the same file can be imported twice,
  beside its source, without collisions.
- **People are matched by confirmed email address** (C15): to accounts on the server for a new workspace (the file's
  members become members again, in their roles), to members only for an existing one (nobody is added to it). What
  belonged to someone not matched goes to the importing person; their comments are kept, attributed to the importer
  and starting with the original author's name; mentions of them become plain text. The command reports each person
  not matched and what happened to their content.
- **An existing workspace gets a new Restricted folder** with everything inside, so content open to every member of
  the source is seen only by Owners and Admins until they share it. Restricted folders inside keep their own grants.
  Personal spaces there become Restricted folders shared with their person.
- **The file is untrusted input.** Entries are read only by the paths `workspace.json` gives, with size limits,
  never unpacked to disk; every value is checked as the web checks it; rich text is sanitised; every image is decoded
  and encoded again, and its decoded size is the one stored; layers are clamped to the image, and a screenshot whose
  layers cannot be read is left out rather than shown without its blurs. Images are stored first (by content, ADR
  0027); everything else is written in one transaction, so a failed import leaves only unreferenced images, which the
  storage clean-up removes.
- **Left out on purpose:** the trash, share links (their addresses change with the server), pending invitations,
  favourites and notification settings (personal), exports, recordings and notifications, and the audit log (it
  belongs to the server's audit database and its backups; an import is recorded as "Workspace imported").

## Consequences

- Moving a whole server is a backup and a restore; moving or splitting workspaces is the workspace file. The
  documentation of each says when to use the other.
- The workspace file has a schema version of its own. Adding properties keeps version 1; Nabu refuses a version it
  does not know rather than half read it.
- Import is a command, not a web page: an upload of a file this size, run as one long transaction, belongs on the
  server's console. A web export for workspace Owners can be added later as a background job writing the same format.

## Alternatives considered

- **Workspace export as a filtered database backup.** Restoring rows with their IDs collides with the rows already on
  a server, and cannot map people between servers.
- **A file per table (CSV).** Easy to write, but a reader would have to rebuild the tree, the threads and the links
  between them, and nothing would say which version of the schema they follow.
- **Re-using the guide file for each guide.** It holds flattened images by design (PRV-02): reviewers and other
  programs read it, and it must not carry what was blurred.

## Amendment (2026-12-09): checksums in the manifest, checked before a restore

DEP-09 asks for a manifest with the version and checksums, and the restore should not find out halfway through that a
backup is damaged. The manifest (still format version 1: it only gains a property, which older versions ignore) now
holds `checksums`: the SHA-256 of every stored file, worked out as it is copied out, and of both database backups.
SQL Server works out the latter (`HASHBYTES` over `OPENROWSET(BULK ...)`), because it writes those files and, in
Docker, is the only one that may read them (they are `rw-r-----`, owned by `mssql`); it cannot above 2 GB, so then
the value is empty and the command says so.

`restore` checks everything before it changes anything: every listed file against its checksum, each database backup
against its checksum, and SQL Server's own check of both (`RESTORE VERIFYONLY ... WITH CHECKSUM`). Any difference
refuses the restore with a list of what is missing or changed. Only the files the manifest lists are restored. A
backup made before checksums is checked by its files' number and size, which its manifest gives. Scheduled backups
are documented for Docker (systemd or cron) and for Windows (a scheduled task) in `docs/backup.md`.
