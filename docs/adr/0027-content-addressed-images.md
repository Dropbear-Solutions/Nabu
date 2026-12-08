# 27. Content-addressed images, media URLs that name their item, and safe clean-up

- Status: Accepted
- Date: 2026-12-07
- Requirement: WP-1 (content-addressed images), SEC-15, PRV-02, DEP-06, DEP-13
- Amends: ADR 0011 (media authorisation), ADR 0018 (storage housekeeping)

## Context

v0.1 stored each step's screenshot under a random key in its guide's folder, `guides/{guideId}/{random}.webp`.
The media endpoint found the guide from that prefix; duplicating a step copied the file; deleting a step deleted
its file at once. v1 needs one image to be shown by many things at once (copies of a step now, version snapshots
and pages later), and the brief asks for content addressing (`sha256/{hash}.{ext}`).

## Decision

**Keys.** A step's original screenshot is stored once under `sha256/{64 lowercase hex digits}.webp`, the SHA-256
of the stored (re-encoded) bytes, and never changes. Duplicating a step shares the key. Exports (`exports/`),
recording uploads (`recordings/`), workspace logos (`logos/`) and profile pictures (`avatars/`) keep their own random
keys: they belong to one row each, are short-lived or public by signature, and gain nothing from sharing.

**Media URLs name their item.** Because a blob can belong to many guides, a signed URL for guide content carries
`ctx=g{guideId}`, covered by the HMAC with the key, expiry and audience. On every request the endpoint checks that
the named guide still shows that blob (an original of one of its steps, or a current rendition of one, ADR 0028)
and that the audience may still see that guide; originals still need Edit and never go through a share link. A URL
edited to name another guide fails the signature; a URL signed for another guide that shows the same picture is
refused unless the audience may see that guide. Without a context the signed message is exactly v0.1's, so logo and
avatar URLs issued before an upgrade keep working. Keys are never accepted from clients: a row only ever gets a key
the server computed from bytes it stored or read from another row.

**Registration before use.** `Blobs` registers every content-addressed file (key, length, created, orphaned). The
only way to store one is `ContentStore.StoreAsync`, which (1) creates or renews the registration with a
`MERGE … WITH (HOLDLOCK)` that clears `OrphanedUtc`, (2) writes the file if it is missing, and only then (3) lets the
caller save a row that refers to the key. Code that gives a row a content key it did not just read from another live
row (version restore, page images, later) must go through it too.

**Deletion only under the lock, only after a grace period.** Deleting a step or purging a deleted guide removes rows
only. Once a day the clean-up:

1. clears `OrphanedUtc` of registered files a step (deleted or not) shows again, and sets it on those nothing shows;
2. for each file marked at least `OrphanGracePeriod` (one day) ago, opens a transaction, takes
   `UPDLOCK, HOLDLOCK` on the registration, checks again that it is still marked and still unused, deletes the file,
   deletes the registration and commits.

A store of the same picture during step 2 waits on the lock, then registers the key again and, finding the file
gone, writes it again. A store that ran first cleared the mark, so the clean-up leaves the file. A content file with
no registration (a save that failed after writing) is deleted by the daily listing sweep under the same lock, which
then covers the gap where its registration would be. Tests hold the lock by hand to prove a concurrent store waits
and rewrites the file.

The grace period is one day rather than the trash retention: trashed guides and deleted steps are still rows that
refer to their images, so the period only has to cover work in flight.

**Moving v0.1 images (DEP-13).** `RekeyStepImagesJob` moves steps with `guides/…` keys in batches of 50 ordered
by step ID, each batch queueing the next with a cursor, so it survives restarts and never holds a long transaction.
For each step it reads the old file (decrypting it, so with encryption at rest the new file is sealed under its new
key as associated data), stores it through `ContentStore`, reads the new file back and checks its hash, and only
then points the step at it, with `WHERE ImageBlobKey = old` so an image replaced meanwhile is left alone. The row
version changes, so an editor with that step open gets one conflict and reloads. It queues `RenderStepImagesJob`
for every guide it touches. A step whose old file is missing keeps its key and is logged. The job is queued at
start-up and checked hourly while any old key remains. The old files stay until the daily sweep finds nothing refers
to them. The media endpoint serves both key forms meanwhile.

## Consequences

- Identical screenshots (a step and its copies, the same screen recorded twice) are stored once.
- Deleting a step or a guide no longer frees space at once: about one to two days later.
- With encryption at rest, someone holding only the blob storage can see which images are identical and confirm a
  guessed image by its hash. The brief asks for `sha256/{hash}`, so this is accepted; a keyed hash would close it at
  the cost of moving storage between servers.
- `Steps.ImageBlobKey` is indexed, so the clean-up's "does anything show it" checks are seeks.
