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
NABU_GENERATE_BASELINE=v0.1 NABU_TEST_SQL_IMAGE=nabu-sqlserver-fts:2022 dotnet test tests/Nabu.IntegrationTests --filter Category=UpgradeBaseline
```

and copy the new folder back.
