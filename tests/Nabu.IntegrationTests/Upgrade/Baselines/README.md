# Upgrade baselines (DEP-13, ADR 0021)

Each folder holds an install made by a released version of Nabu: `database.bak.gz` (SQL Server backup),
`blobs.zip` (the blob store as stored, encrypted with a test-only key) and `manifest.json` (what it held, and what
each person could do with each guide). The upgrade tests restore it and check that the current code keeps every fact.

Everything here is test data, including the passwords, link tokens and storage key in the manifests.

| Folder | Made from | Generator |
|---|---|---|
| `v0.1` | commit `2b11f4c` (v0.1 MVP) | `V01BaselineGenerator` |

To make a baseline again (only needed if its generator changes), check out the release commit in a worktree, copy
the `Upgrade` folder, `Infrastructure/SqlServerFixture.cs` and the test project file into it, then run:

```bash
NABU_GENERATE_BASELINE=v0.1 NABU_TEST_SQL_IMAGE=nabu-sqlserver-fts:2025 dotnet test tests/Nabu.IntegrationTests --filter Category=UpgradeBaseline
```

and copy the new folder back.

## v0.5

There is no `v0.5` folder: v0.5.0 was never released, and no commit in this repository holds its code. Instead,
`UpgradeFromV05Tests` restores the v0.1 baseline, applies the migrations up to v0.5's last one
(`20261207150857_RecordingApiV11`), writes v0.5's own data (a team, a Restricted folder granted to it, a tag, a comment
and a favourite) in SQL, and then upgrades it (ADR 0021, amended). If a v0.5 build turns up, make a `v0.5` baseline
from it as above.
