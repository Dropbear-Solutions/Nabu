# 70. Search at 100,000 guides

- Status: Accepted; amended 2026-12-09 (the 95th percentile of 20 runs; 2,000,000 steps); amended 2026-12-10 (readers
  of published versions)
- Date: 2026-12-08
- Requirement: NFR-03 (search returns results in under 500 ms for libraries of up to 100,000 guides)
- Builds on: ADR 0014 (library search with SQL Server Full-Text Search), ADR 0024 (permissions in SQL), ADR 0058
  (approvals)
- Amends: ADR 0014 (what the full-text index covers)

## Context

Search and the library's lists were never measured at scale. A test (`SearchPerformanceTests`) now copies one guide,
made the usual way, into 100,000 guides with 300,000 steps in ten folders (five Restricted, one granted to an Editor),
with made-up words spread so that a search matches every guide, about 2,700 or about a hundred. Its first run, on a
container with SQL Server 2022:

| | Owner | Editor |
|---|---|---|
| First page | 280 ms | 3,460 ms |
| Page 2,000 | 1,390 ms | 8,146 ms |
| A word in about 100 guides | 4,056 ms | 11,742 ms |
| A word in every guide | 1,065 ms | 4,048 ms |
| The library page, searching | 3,494 ms | 5,685 ms |

Four causes: the permission rule was evaluated for every guide (it walks folder paths and grants); a guide in a folder
that requires approvals was checked against every such folder, for every guide; a search asked `CONTAINS` of each
guide's title and of each of its steps, which SQL Server answered by merging a match for every step; and a page took
its guides' owners and step counts before skipping to the page.

## Decision

**Permissions per folder, not per guide.** Which folders a person reads in depends on folders and grants alone. It is
worked out once (a handful of folders), and so are the guides granted to them one by one and the folders in the trash;
the guides are then filtered on short lists of IDs (`VisibleGuidesAsync`). Lists stay short by nature; past 1,000 IDs
(one SQL parameter each) the rule stays in SQL as before. `VisibleGuides` and `EditableGuideIds`, used for single
guides, compute the same folders as subqueries. The rule itself is unchanged, and the permission matrix and IDOR suites
prove it.

**Approvals only where there are any.** The folders under one that requires approvals are found first; with none,
nothing is checked for each guide.

**Every word of a guide in one column.** `Guides.SearchText` holds the title, the description and the text of every
step not in the trash (headings and callouts too), and the full-text index is on that column alone: a search is one
lookup in one index, where merging 300,000 step matches into 100,000 guides took most of a second. Two triggers keep
the column up to date whatever writes the rows (EF, bulk updates, imports, restores), so no code path can forget it; EF
does not map it, and knows about the triggers (`HasTrigger`) so that it saves those tables without the `OUTPUT` clause
a trigger forbids. The migration `GuideSearchText` fills it for the guides there are; at the next start the full-text
index moves to it and is populated again in the background. The steps' own index stays, unused by search.

**Each word once, into a temporary table.** A search's words are looked up with `CONTAINSTABLE`, each once, into a
temporary table of the request's connection, with a plan made for that word (`OPTION (RECOMPILE)`): a plan made for a
word in every guide, reused for a rare one, took 800 ms instead of 4. The count and the page then join the table,
whose statistics tell SQL Server how many guides it holds. The table is made in a batch of its own, since one made
inside a parameterised batch (`sp_executesql`) would vanish with it.

**IDs first, details for the page.** The page's 24 guide IDs come from the sorted list on their own; owners, step
counts and images are then read for those 24.

**No plain OUTPUT clause on guides.** Two updates of a guide read its new row version with `OUTPUT inserted.RowVersion`;
SQL Server refuses a plain `OUTPUT` on a table with triggers, so they write it `INTO` a table variable and read that.

The result on the same machine, the median of five runs after a warm-up:

| | Owner | Editor |
|---|---|---|
| First page | 87 ms | 75 ms |
| Page 2,000 | 102 ms | 88 ms |
| A word in about 100 guides | 145 ms | 119 ms |
| A word in every guide | 388 ms | 360 ms |
| The library page, searching | 218 ms | 244 ms |

Every request of the test answers in under 500 ms; the test fails if one does not.

## Consequences

- The test runs on its own (`--filter Category=Performance`, the **Performance** workflow on pushes to `main`, every
  Monday and on request): seeding and indexing take several minutes. With `NABU_TEST_SQL_SERVER` pointing at a running
  server, `NABU_PERF_DATABASE` seeds a database once and reuses it, and `NABU_PERF_TRACE` writes each request's
  database commands and their times to a file: how this work was done.
- `total` in the API stays exact. Counting is cheap once the words' guides are in their tables.
- Search results follow an edit as soon as Full-Text Search has indexed it, a few seconds, as before.
- After upgrading, the index is populated again: until it has caught up (minutes for a large library), a search may
  miss guides. `docs/upgrading.md` says so.
- Installs without Full-Text Search keep the simple matching of ADR 0014; the 500 ms target applies with Full-Text
  Search, which the bundled image and the Windows installer provide.

## Amendment (2026-12-09): the 95th percentile, and 2,000,000 steps

The brief's NFR-03 asks for 100,000 guides with about 2 million steps, and for the first page in under 500 ms at the
95th percentile. The test above took the median of five runs, with three steps a guide. It now:

- times each request **20 times after two to warm up**, and fails if the **95th percentile** (by nearest rank: the
  second slowest of the 20) is 500 ms or more. It reports the 95th percentile and the median of every request, for
  the Owner and the Editor;
- copies a template guide of **20 steps**, so 100,000 guides have 2,000,000 steps. The steps' words come from the upper
  half of the made-up vocabulary, so that the searches keep the spread above: one word in every guide, one in about
  2,700, one in about a hundred. The steps are inserted 10,000 guides at a time, so no transaction holds 2,000,000
  rows, and the wait for Full-Text Search grows with them (35 minutes at most);
- takes `NABU_PERF_GUIDES` to seed fewer guides, to try the test itself quickly. The target is for 100,000.

`Guides.SearchText` holds every step's words, so a guide's text is longer and the index larger; a search still looks
up each word once in that one column, and the page reads details for its 24 guides only.

Measured on a shared 4-CPU development container, scaled down (the full test runs in the Performance workflow):

| Guides (steps) | Slowest 95th percentile, Owner | Slowest 95th percentile, Editor | Whole test |
|---|---|---|---|
| 5,000 (100,000) | 171 ms (the library page, searching) | 201 ms (the library page, searching) | 2 minutes |
| 20,000 (400,000) | 152 ms (two words) | 177 ms (a word in every guide) | 3.5 minutes |

Seeding and indexing grew in step with the rows, which puts the full test at about ten minutes. Its numbers at 100,000
guides come from the Performance workflow's first run.

## Amendment (2026-12-10): readers of published versions search their words

ADR 0058 (amended 2026-12-10) has readers of guides and pages in folders that require approvals match the words of
the published version rather than the draft's. The query keeps the shape above where it matters most: in a workspace
without such folders, and for Admins, nothing changes, so the measurements above stand (the performance test has no
such folders). Where there are some, each word fills a second temporary table from `GuidePublishedSearchTexts` (or
`PagePublishedSearchTexts`), with the same `CONTAINSTABLE` and plan per word, and the filter that already held back
unpublished guides (the few folders found first, `EditableGuideIds` in SQL) picks, for each guide, which of the two
tables it must be in. The published words are only those of guides with a published version, so that index is small,
and nothing is filtered in memory.
