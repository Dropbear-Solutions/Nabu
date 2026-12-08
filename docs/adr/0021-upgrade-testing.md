# 21. Upgrade testing from released versions

- Status: Accepted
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

**CI** runs these tests in their own job ("Upgrade from v0.1") on every push; the integration job excludes them.

## Consequences

- The repository carries about 1.2 MB of binary test data per baseline. It is made once per release and changes only
  if the generator is improved, which means running it again on that release's commit.
- A backup made by SQL Server 2022 restores only on 2022 or later, which is what the test image and the Compose file
  use.
- The baseline's passwords, link tokens and storage key are test data, published on purpose; they protect nothing.
