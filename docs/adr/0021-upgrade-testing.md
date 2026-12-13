# 21. Upgrade testing from released versions

- Status: Accepted; amended 2026-12-09 (a v0.5 database built from v0.5's last migration, as v0.5 was never released)
- Date: 2026-12-07
- Requirement: DEP-13, DEP-05

## Context

Every existing install must upgrade without losing data: migrations go forward only, are tested from a v0.1 database,
and never drop user data. v1 changes how much of the data is stored (permissions, image keys, trash, sessions), so
the test has to start from what a released version really wrote, not from a schema rebuilt by today's code.
Commit `2b11f4c` is v0.1 (it is not tagged: a `v0.1.0` tag would start the release and Docker image workflows, which is
the maintainer's call).

## Decision

**A baseline per released version, made by that version's code.** `tests/Nabu.IntegrationTests/Upgrade/Baselines/v0.1`
holds:

- `database.bak.gz`: a SQL Server backup, compressed;
- `blobs.zip`: the blob store's files exactly as stored (encrypted at rest with a test-only key);
- `manifest.json`: what the install held and what its own API answered.

`V01BaselineGenerator` makes it by driving the v0.1 application through the flows people use: the setup page,
invitations (accepted, pending, withdrawn), a recording uploaded through the extension's API with a masked password,
editor changes (text, layers with blur and crop, a duplicated and then deleted step, a manual step with a pasted
image, a reorder), shares, an "anyone" link, a workspace link and a revoked one, a deleted guide, exports, a recording
still being uploaded, a linked Microsoft sign-in, a profile picture, a logo, and a person in two workspaces. Storage
encryption is on, so the key ring and every blob are encrypted as on a recommended install. The manifest records, for
every person and every guide, the permission the v0.1 API reported.

The generator was run from a worktree of `2b11f4c` with only the test harness added, and refuses to run when the
database has migrations newer than v0.1's last. It is skipped unless `NABU_GENERATE_BASELINE=v0.1` is set. A v0.5
baseline is made the same way from the v0.5 release.

**The upgrade test** (`UpgradeFromV01Tests`, category `Upgrade`) restores the backup as a new database, unpacks the
blobs, starts the current application on them (which applies every newer migration) and runs the queued jobs to the
end. It then checks the facts, not the shape:

- every v0.1 migration is still applied first and every newer one is applied;
- people keep their profiles, sign-ins, memberships and passwords (each signs in);
- workspaces, invitations, recordings and exports are unchanged; files keep the same decrypted SHA-256;
- guides keep their text, step order, layers and original screenshots (compared by content, so re-keying images in
  M3 does not break the check);
- deleted guides and steps stay hidden;
- **every person has exactly the permission they had on every guide**, as the API reports it;
- share links open as before and can still be copied (the Data Protection key ring survived);
- tables of people's data keep every row.

When a milestone changes how a fact is stored, it updates the check to find the same fact in the new shape, in the
same pull request as the migration. A check is never deleted to make an upgrade pass.

**CI** runs these tests in their own job ("Upgrade from v0.1 and v0.5") on every push; the integration job excludes them.

## Consequences

- The repository carries about 1.2 MB of binary test data per baseline. It is made once per release and changes only
  if the generator is improved, which means running it again on that release's commit.
- A backup made by SQL Server 2022 restores only on 2022 or later, which is what the test image and the Compose file
  use.
- The baseline's passwords, link tokens and storage key are test data, published on purpose; they protect nothing.

## Amendment (2026-12-09): a v0.5 database, built from v0.5's last migration

A baseline "made the same way from the v0.5 release" cannot be made: v0.5.0 was never tagged or released
(`CHANGELOG.md` still lists it as unreleased), and the repository's history was squashed into one commit after it, so
no commit holds v0.5's code to run a generator from. (v0.1's commit `2b11f4c` is not in the history either; its
baseline files are what remain of it.)

v0.5's last migration is known, though: `20261207150857_RecordingApiV11` (M11; M12 and M13 added none, and `Callouts`
is M14's). So `UpgradeFromV05Tests` (category `Upgrade`) builds the nearest thing to a v0.5 install:

1. the v0.1 baseline is restored and upgraded with this repository's migrations only as far as v0.5's last one, as a
   v0.1 install upgraded to v0.5 was;
2. what v0.5 added is written into v0.5's tables in SQL: a team, a Restricted shared folder granted to the team to
   view, a v0.1 guide moved into it, a tag, a comment and a favourite;
3. the current application starts on it, which applies every later migration.

It checks that every later migration is applied on top of v0.5's, that no table of the v0.5 database loses a row, that
the team's grant on the Restricted folder still decides who sees the guide (its owner and an Admin manage it, a team
member views it, an Editor outside the team does not see it), that the folder, team, grant, tag, comment and
favourite are kept, that the guide's language is its owner's, and that every word of its steps is in the column
search reads.

What this does not prove, and a baseline made by v0.5's code would: that v0.5's code wrote its rows the way step 2
writes them, and that v0.5's migrations are byte for byte the ones in the repository now. Migrations are never edited
once merged, so the second holds by rule. If the maintainer has a v0.5 build or an install made by one, a baseline can
still be made from it as for v0.1 (`Baselines/README.md`), and this test then becomes a second check beside it.
