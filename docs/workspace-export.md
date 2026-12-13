# Exporting and importing a workspace

A workspace file holds one whole workspace (EXP-08, ADR 0051). Use it to move a workspace to another Nabu server, to
split a server's workspaces apart, or to keep a copy of one workspace. It is not a backup of the server: a
[backup](backup.md) holds every workspace, both databases (the audit log included) and every file, and puts them back
exactly as they were. A workspace file is imported as new content, with new IDs, next to whatever the server already
holds.

## What is in the file

| In the file | Not in the file |
|---|---|
| The workspace's name, logo and settings (sharing policies, the sites that may show guides, the colour and footer text of exports, trash retention, two-factor policy, redaction settings and rules) | Anything in the trash |
| Members and their roles, deactivated members too, by name and email address | Pending invitations |
| Teams and their members | Share links (their addresses would change anyway) |
| Tags, and what they are on | Favourites and notification settings, which are personal |
| Folders, personal spaces, Restricted folders, and every grant to a person or a team | The audit log: it stays in the server's audit database, and in its backups |
| Guides: text, section headings, screenshots with their editing layers (crop, highlight, blurs, redactions), redaction reviews still open, and the originals kept for Owners and Admins | Exports already made, recordings, notifications |
| Comments: threads, replies, resolved threads and mentions | The guides' version history (ADR 0057): an imported guide's history starts at its first change |
| Pages: their headings, text, callouts, dividers, guides, videos (YouTube and Vimeo addresses, and uploaded MP4 files), images and files (ADR 0059, ADR 0074) | Pages in the trash, and a page's block that shows a guide not in the file |

The screenshots are written decrypted and with their layers, not flattened, and the file holds the unredacted
originals the workspace keeps for its Owners and Admins. **Keep a workspace file as safe as a backup**, and delete it
when it has been imported. Writing one is recorded in the workspace's audit log ("Workspace exported").

## Exporting

The server keeps running. With Docker Compose, the `tools` service writes the file to the `backups` volume:

```bash
docker compose --profile tools run --rm tools workspace export acme /backups/acme.nabu-workspace.zip
```

`acme` is the workspace's slug: its name in addresses, as in `/w/acme`. The command says how many guides, steps,
comments and files it wrote, and names any stored file it could not find (those steps have no screenshot in the file).
An existing file is replaced only with `--overwrite`. Copy the file out of the volume as for a backup:

```bash
docker run --rm -v nabu_backups:/backups -v "$PWD":/out alpine cp /backups/acme.nabu-workspace.zip /out/
```

Without Docker: `dotnet Nabu.Web.dll workspace export acme acme.nabu-workspace.zip`, with the server's own settings
(its connection strings, storage settings and encryption key).

### Sealed with ML-KEM

To move a workspace file through places you do not trust (email, a file share, a USB stick), seal it to the ML-KEM-768
public key (FIPS 203, post-quantum; NFR-09, ADR 0087) of whoever imports it. Only the matching private key opens it.
Make the key pair where the file will be imported, as for [sealed backups](backup.md#make-the-key-pair-and-keep-the-private-key-elsewhere),
and copy only the public key to the server that exports:

```bash
docker compose --profile tools run --rm -v "$PWD/import-ml-kem-public.pem:/keys/public.pem:ro" tools workspace export acme /backups/acme.nabu-workspace.zip --seal-to /keys/public.pem
```

The command ends by naming the key:

```text
It is sealed with ML-KEM-768 to the public key with SHA-256 8833ca91...84b6: import it with --ml-kem-private-key and that key's private key.
```

- The zip is sealed as it is written, in one post-quantum envelope (ML-KEM-768, HKDF-SHA256 and AES-256-GCM, in 1 MiB
  chunks): it never reaches the disk unsealed. A sealed file starts with `NPQE` rather than a zip's `PK`; its name
  does not matter, and it may be renamed.
- It needs ML-KEM on the server that exports and on the one that imports; the Docker image has it
  ([post-quantum.md](post-quantum.md)).
- Sealing keeps the workspace secret. It does not prove who wrote the file: anyone with the public key can seal one,
  and the import checks it as it checks any file (below).
- The export of a workspace can only be sealed from the command line: Nabu's web pages and API do not write workspace
  files.

To import it, give the private key as well (readable by uid 1654 in Docker; remove it from the server afterwards):

```bash
docker compose --profile tools run --rm -v "$PWD/import-ml-kem-private.pem:/keys/private.pem:ro" tools workspace import /backups/acme.nabu-workspace.zip --owner olive@example.com --ml-kem-private-key /keys/private.pem
```

The file is opened into a temporary file that only Nabu's user can read and that is deleted when the import ends;
every check of the import then runs on what it holds. Without `--ml-kem-private-key`, the import says the file is
sealed and imports nothing; with another key, or if the file was changed, it says the file does not open with that key
(naming the SHA-256 of the key's public key, to compare with what the export printed) and imports nothing.

## Importing

Copy the file into the `backups` volume of the server it goes to, then either make a new workspace of it:

```bash
docker compose --profile tools run --rm tools workspace import /backups/acme.nabu-workspace.zip --owner olive@example.com
```

or put it inside a workspace that exists already:

```bash
docker compose --profile tools run --rm tools workspace import /backups/acme.nabu-workspace.zip --owner olive@example.com --into acme
```

- `--owner` names the person the import is for. They need an account on the server. A new workspace has them as its
  Owner; to import into an existing workspace they must be one of its Owners or Admins.
- `--name` gives a new workspace another name than the file's. Its address comes from its name, as for any new
  workspace (`acme`, or `acme-2` when `acme` is taken).
- The import is one transaction: if it fails, nothing is imported, and the command says why.

### People

People are matched by email address, never by name. Only an account whose address has been confirmed counts, so
nobody can claim someone else's content by signing up with their address.

- **A new workspace.** The file's members who have an account on this server become members again, in the roles they
  had (Owners included), and deactivated members stay deactivated. Members without an account are not added: invite
  them afterwards.
- **An existing workspace.** Only its members are matched. Nobody is added to it.

What belonged to someone who is not matched goes to the person named by `--owner`: their guides and pages become theirs,
their grants are left out, and their comments are kept with the importing person as the author, starting with the original
author's name in bold. The command lists everyone not matched, with what happened to their content. Mentions of
someone not matched become plain text (`@Name`).

### Where things go

- **A new workspace** gets the file's folders as they were: shared folders, Restricted folders with their grants, and
  the personal space of each matched member.
- **An existing workspace** gets a new Restricted folder, "Imported from *name*", with everything inside it. Only
  Owners and Admins see what is directly in it, so nothing becomes visible to more people than before. Grants inside
  it still count: a Restricted folder shared with a team is still shared with that team. Personal spaces become
  Restricted folders named after their owner, shared with them (to manage) if they are a member. Tags with the same
  name are used rather than made twice; a team whose name is taken gets a number, as "Support (2)". Move the folders
  where they belong, or share the import folder, when you have looked through it. Folders already 10 deep in the file
  do not fit inside the import folder: import such a file as a new workspace.
- If the workspace keeps no originals (PRV-07), the originals in the file are not imported, and screenshots still
  under redaction review keep their review date.

### What the import checks

A workspace file is treated as untrusted, whoever wrote it:

- Entries are read only at the paths `workspace.json` gives, never unpacked to disk, and each has a size limit
  (64 MB for `workspace.json` or one guide, 32 MB for one page, 25 MB for one image; a page's file or video no larger
  than this server allows on a page, `Pages:MaxFileMegabytes` and `Pages:MaxVideoMegabytes`).
- Names, titles, addresses and dates are checked as the pages check them; a time in the future becomes the time of
  the import. Rich text goes through the sanitiser (SEC-14). Redaction rules are checked as the redaction page checks
  them, and an invalid one is left out.
- Every image is decoded and encoded again before it is stored, and its size is the decoded one. Layers are clamped to
  their image. A screenshot whose layers cannot be read is left out, rather than shown without its blurs.
- A page's blocks are checked as the page editor checks them: a YouTube or Vimeo video keeps only an ID its own
  address form accepts, an uploaded video must be an MP4, a file keeps a cleaned name and is only ever offered for
  download, and a block showing a guide that is not in the file is left out.
- An entry that is missing or cannot be read leaves out its guide or image; the command lists each problem as a note.

## The file format

A workspace file is a zip archive, `<slug>.nabu-workspace.zip` (or, [sealed](#sealed-with-ml-kem), that zip in a
post-quantum envelope, purpose `nabu-workspace-file/1`, laid out as in [ADR 0087](adr/0087-post-quantum-ml-kem.md)):

```text
acme.nabu-workspace.zip
├── workspace.json
├── guides/
│   ├── 00001.json
│   └── ...
├── pages/
│   ├── 00001.json
│   └── ...
└── files/
    ├── sha256-<hash>.webp
    └── ...
```

- JSON is UTF-8 with camelCase property names; a property whose value would be `null` is left out. Enumerations are
  strings, also camelCase (`owner`, `keepForAdmins`, `cssSelector`). Times are UTC in ISO 8601.
- IDs are those of the server that wrote the file. They link the entries together; the import gives everything new IDs.
- `files/` holds every screenshot, original, page file and logo once, named after the key it was stored under with `/`
  made `-`.
  Read the path from the JSON rather than building it.
- A reader should ignore properties and entries it does not know, so that later versions can add some.

### `workspace.json`

| Property | Notes |
|---|---|
| `format` | Always `nabu.workspace`. |
| `schemaVersion` | `2` (version 2 added pages; Nabu still reads version 1 files, which have none). A version that changes the meaning of a property gets a new number; adding a property does not. Nabu refuses a version it does not know. |
| `generator`, `exportedUtc` | What wrote the file, and when. |
| `workspace` | `id`, `name`, `slug`, `createdUtc`, `logo` (a path in `files/`) and `settings`: `defaultLinkAccess` (`workspace` or `anyone`), `allowPublicLinks`, `allowGuests`, `requirePublicLinkPassword`, `maxLinkExpiryDays` (ADM-03, left out for no limit), `trashRetentionDays`, `autoZoom`, `requireTwoFactor`, `originalsPolicy` (`keepForAdmins` or `keepNone`), `redactionReviewDays`, `redaction` (the detectors, as the redaction page sets them), and, when they are set, `embedSites` (the sites that may show guides, SHR-06), `brandColour` (`#rrggbb`) and `exportFooter` (BRD-02). An import checks each as the settings page does and leaves out one that fails. |
| `people` | Everyone the file refers to: `id`, `name` and `email`. An erased person (ADM-09) has no `email`. |
| `members` | `person`, `role` (`guest`, `viewer`, `editor`, `admin` or `owner`), `joinedUtc`, and `deactivatedUtc` for a deactivated member. |
| `teams` | `id`, `name`, `createdUtc`, and `members` (person IDs). |
| `tags` | `id`, `name`, `colour`. |
| `redactionRules` | `kind` (`pattern`, `cssSelector` or `windowName`), `name`, `value`, `enabled`. |
| `folders` | Parents before their children: `id`, `parent`, `name`, `kind` (`shared` or `personal`), `owner` (a personal space's person), `restricted`, `requiredApprovals`, `createdUtc`, `tags` (tag IDs) and `grants`. |
| `guides` | The paths of the guide entries. |
| `pages` | The paths of the page entries (version 2). |

A grant is `{ "person": id, "level": "edit" }` or `{ "team": id, "level": "view" }`, with a level of `view`,
`comment`, `edit` or `manage`.

### `guides/NNNNN.json`

| Property | Notes |
|---|---|
| `id`, `folder`, `owner` | The guide, its folder, and its owner (a person ID). |
| `title`, `descriptionHtml`, `status`, `language`, `sourceDomain`, `createdUtc`, `updatedUtc` | As in the [guide file](guide-format.md). `status` is `draft`, `published`, `inReview` or `archived`. A file from before v1.0 has no `language`; the guide is read as `en`. |
| `sourceApp` | Optional: the desktop app the guide was recorded in (LIB-05), e.g. `Notepad`. Files from before v1.0 have none. |
| `tags`, `grants` | As for folders. |
| `steps` | In order. Each has `id`, `kind` (`step`, `section` or `callout`, which also has its `calloutStyle`), `action`, `instructionHtml` (a section's title as one paragraph), `pageUrl`, `pageTitle`, `typedValue`, `target` (what was clicked, as the recorder described it), `needsReview`, `createdUtc`, `updatedUtc`, and for a screenshot: `image` (`path`, `width`, `height`), `view` (the editing layers), `original` (the path of the kept original), `flattenDueUtc` (when an open redaction review ends) and `flattenedUtc`. |
| `comments` | Each thread's first comment before its replies: `id`, `thread` (the first comment's ID, for a reply), `step`, `author`, `body` (Markdown-lite, with mentions written `@[Name](user:id)`; left out once deleted), `createdUtc`, `editedUtc`, `resolvedUtc`, `resolvedBy`, `deletedUtc`, `deletedBy`. |

### `pages/NNNNN.json`

| Property | Notes |
|---|---|
| `id`, `folder`, `owner` | The page, its folder, and its owner (a person ID). |
| `title`, `language`, `createdUtc`, `updatedUtc` | `language` as for guides (L10N-03). |
| `blocks` | In order. Each has `id`, `kind` (`heading`, `text`, `callout`, `divider`, `guide`, `video`, `image` or `file`), `createdUtc` and `updatedUtc`, and the fields of its kind: a heading's `text` and `level` (2 or 3); a text's `html`; a callout's `html` and `calloutStyle` (`tip`, `note`, `warning` or `danger`; a callout without one is imported as a tip); a divider has none; a guide block's `guide` (a guide ID in the file; a block pinned to a version of its guide is written live, since the file carries guides as they are and not their versions); a video's `videoProvider` (`youTube` and `vimeo` with a `videoId`, or `upload` with a `file`); an image's `file`, `width`, `height` and alternative text in `text`; a file's `file` and `fileName`. A video's or file's caption is its `text`. |

Rich text is sanitised HTML as described in the [guide file format](guide-format.md#rich-text). A reader that shows
it must sanitise it again.
