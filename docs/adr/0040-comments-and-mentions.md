# 40. Comments, mentions and Markdown-lite

- Status: Accepted
- Date: 2026-12-07
- Requirement: COL-01, COL-02, COL-03 (with SEC-14)
- Builds on: ADR 0022 (domain events), ADR 0024 (items), ADR 0025 (permission model)

## Context

The v1 brief asks for comments on a guide or a single step, in threads, written in Markdown-lite text that is
sanitised; threads that can be resolved and reopened; and edits and deletions of one's own comments (COL-01, COL-03).
People can @mention others: the typeahead lists people who can see the item, the mentioned person is notified, a mention
never gives access, and the author is warned when the person cannot see the item (COL-02). The gap report settles one
ambiguity (C9): the typeahead lists people with access; another member of the workspace can still be mentioned, with
the warning; guests and people outside the workspace never can.

## Decision

**Model.** One `Comments` table for every kind of item, named by type and ID as tags and favourites are (ADR 0024):
guides now, pages in v1.0. A comment is on the item as a whole or on one of its steps. Threads are one level deep: a
reply carries the ID of the comment that started the thread (`ThreadId`), and only that first comment can be resolved.
There is no foreign key to the item: the item's purge removes its comments, as it removes its tags and grants. A step
deleted later leaves its comments in place, shown as "on a step".

**Who may do what.**

- Reading the comments needs View on the item; anyone else gets 404, as for the item itself.
- Writing, replying and resolving or reopening need the Comment level (ADR 0025), which a guest can be given. A new
  `GuideComment` policy checks it.
- Only the author edits a comment, while they may still comment.
- The author, or someone who manages the item, deletes a comment. Deleting is audited (`comment.deleted`), because it can
  be someone else's words.
- A deleted comment's text is cleared at once. The first comment of a thread that has replies stays, as "This comment
  was deleted.", so the thread still reads; otherwise it disappears.
- A reply in a resolved thread reopens it.

**Markdown-lite.** Nabu's own small renderer (`MarkdownLite`, no dependency). Markdig was allowed (Q10), but comments need
only a few constructs, and a renderer that writes nothing but its own elements cannot pass HTML through. Supported:
paragraphs and line breaks, bulleted and numbered lists, bold, italic, inline code, links to http, https and mailto
addresses (opened in a new tab, without a referrer), bare http and https addresses, and mentions.

- The text is stored as typed (at most 5,000 characters) and rendered when it is read, so a mention shows the person's
  current name, and a fix to the renderer reaches old comments.
- Every character typed is HTML-encoded. The output is sanitised again (HtmlSanitizer, already used for rich text) with
  an allow-list of exactly the elements the renderer writes, as a second line of defence.
- The browser inserts only this sanitised HTML; everything else in the panel is set as text.

**Mentions.** A mention is written `@[Name](user:{id})`; the comment box shows "@Name" and turns it into the token when
the comment is sent.

- The typeahead offers, for what is typed after `@`, up to eight people who can see the item, then up to five other
  members of the workspace, marked "can't see this guide". Guests who cannot see it, people of other workspaces, API keys
  and deactivated people are never offered.
- When a comment is saved, each mention is checked again. It stays a mention for an active member who is not an API key
  and who either can see the item or is not a guest. Anything else becomes the plain text "@Name".
- The people a comment mentions are kept (`CommentMentions`). Those who can see the item, other than the author, are
  named in `comment.added`, and the notifications subscriber tells them (ADR 0041). Members who cannot see it are named
  back to the author with a warning: a mention never gives access. An edit notifies only people it mentions for the
  first time (`comment.edited`).

**Events.** `comment.added`, `comment.edited`, `comment.deleted` (audited), `comment.resolved` and `comment.reopened`.
They carry IDs, never the text, so neither the outbox nor the audit log holds what people wrote.

**Where.** A panel beside the guide in the viewer and the editor, opened by a Comments button that shows the number of
open threads. In the viewer each step has a comment button with its own count, which opens the panel on that step's
threads. A link to `#comment-{id}` opens the panel on that comment, for notifications. The API is under
`/api/v1/guides/{id}/comments` (scopes `guides:read` to read, `guides:write` to write, ADR 0037).

## Consequences

- One comments model serves pages in v1.0 without a new table.
- Purging an item, and erasing a person's data (ADM-09, M10), must deal with comments: the first is done here; the
  second will clear the text of the person's comments and keep the threads readable.
- Comments are not in exports, and the panel does not update by itself while someone else writes: it reloads after each
  action, and new comments reach people through notifications (ADR 0041).
- Reactions, attachments and images in comments are not part of v1.
