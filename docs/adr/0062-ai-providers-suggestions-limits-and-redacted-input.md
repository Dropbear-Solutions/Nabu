# 62. AI: optional providers, suggestions that change nothing until accepted, monthly limits, and only redacted input

- Status: Accepted
- Date: 2026-12-09
- Requirement: AI-01 to AI-08, L10N-03 (the AI part)
- Builds on: ADR 0020 (feature flags), ADR 0022 (domain events and the outbox), ADR 0043 (flattened blurs), ADR 0057
  (versions), ADR 0059 (pages), ADR 0065 (SSRF defence)

## Context

WP-13 asks for AI help in the editor: better step text (AI-02), a title, description and summary (AI-03), names for
controls the recorder could not name, read from screenshots (AI-04), tips, warnings and prerequisites (AI-05), and a
document page written from guides (AI-06). Admins must be able to turn it on and off, choose the provider and model and
cap a workspace's use each month (AI-07). The AI may only ever see masked text and flattened screenshots (AI-08), and
should write in the guide's language (L10N-03).

Three constraints shape the design. Every AI feature is optional: with AI off Nabu must work as before and make no AI
call at all. A guide is the work of the people who wrote it, so AI output must never overwrite it silently. And AI
providers are services outside the server: whatever is sent leaves the organisation, so what is sent has to be decided
by code, not by care.

## Decision

**Off by default, twice.** `AI:Enabled` (false as shipped) switches AI on for the server; each workspace's admin then
switches it on for the workspace (off until they do). While either is off, no AI control, page, menu link or endpoint
exists (the endpoints answer 404), and no AI client is ever made: a test proves it with a provider that counts the
clients it makes. The `Features:Ai` flag of ADR 0020 is removed, as that ADR says, now that the feature is finished;
`AI:Enabled` replaces it.

**Providers (AI-01).** Microsoft.Extensions.AI's `IChatClient` is the one interface. `IAiClientFactory` makes it for
an OpenAI-compatible service (OpenAI, Ollama, LM Studio, vLLM; OpenAI's own library), Azure OpenAI (the same library,
through Azure's v1 API at `https://{resource}.openai.azure.com/openai/v1/`) or Anthropic (Anthropic's official C#
library, which implements `IChatClient` itself). All four packages are MIT or Apache-2.0; none sends anything unless
Nabu calls it. The server's provider is set in `AI:Default` (its key only from an environment variable, a Docker
secret or user-secrets; the CI check knows `AI:Default:ApiKey`). If `AI:AllowWorkspaceProviders` is true (the default),
a workspace's admin may use the workspace's own provider and key instead. The key is encrypted with Data Protection
(purpose `Nabu.Ai.ApiKeys.v1`), never sent back to the page, and its changes are audited as "replaced" or "removed",
never the key. A workspace's endpoint is reached through its own HTTP client that, like webhooks (ADR 0065), uses no
proxy, follows no redirect and connects only to public addresses unless the operator lists the host in
`AI:AllowedPrivateHosts` (an Ollama server on the network, say); the server's own provider is the operator's choice and
may be anywhere. Calls time out after `AI:TimeoutSeconds` (120) and are retried once by the client library.

**One gateway (AI-07, AI-08).** `AiGateway` is the only code that calls `IAiClientFactory`. It refuses when AI is off
or the month's tokens are used up; it takes only `AiText`, which can be made only by masking text with the workspace's
redaction detectors (PRV-06; Nabu's defaults when the workspace's auto-redaction is off), and `AiImage`, which is made
only from the flattened editor rendition (blurs and redactions drawn in, ADR 0043); it masks the whole filled prompt
once more before it leaves, in case a workspace's own template or a value Nabu wrote carries something; and it writes
every call, answered or not, to `AiUsage` (workspace, person, feature, provider, model, prompt and its version, tokens
in and out, duration, success). Page addresses, selectors and recorded values are not sent: steps go as their number,
action, page title and masked text (a typed value appears only as the step's text shows it, masked). A test replaces the factory with a fake that records every request and checks that no email address or
card number of the guide reaches it, that only JPEG pictures go, and that the stripes under a blur arrive blurred.

**Suggestions, never edits (AI-02, AI-03, AI-05).** The AI is asked for JSON in a schema made from the answer's type
(structured output where the provider has it), and Nabu reads the JSON (also from a code fence or surrounding words)
and checks it: steps it numbers must exist and appear once, texts must be short enough, notes must follow a real step.
An unusable answer is sent back once with what was wrong; a second failure is a message to the person. What the AI
writes is plain text with names in `**double asterisks**`, paragraphs and `- ` lists; `AiMarkup` encodes everything
and adds only `<p>`, `<br>`, `<ul>`, `<li>` and `<strong>`, then the sanitiser runs again, so an answer can never add
markup, links or scripts, whatever a guide's text asked of the model. Each change is an `AiSuggestion` row with the text
it replaces and the new text; the editor's AI panel shows each with its change word by word (the version comparison's
diff, ADR 0057) and an Accept and a Reject button. Accepting applies the change through the same services an edit
uses (so it is audited, announced to webhooks and undoable from history), after keeping the guide as a
`BeforeAiChange` version when it is the first accepted of its request. A suggestion whose text was edited since is
marked stale and cannot be accepted: the person's edit is never overwritten. Asking again replaces the undecided
suggestions of the same kind. Prompts ask the model to treat the guide as data and ignore instructions in it; the
encoding and the "suggestion only" rule are what make that safe when it does not.

**Vision (AI-04).** For steps the generator could not name (GEN-02, "label unknown") Nabu crops the flattened
screenshot around the highlight (at least 200 pixels around it, at most 1024 pixels a side), sends it to
`VisionModel` (the chat model when empty) with the action and element role, and suggests the instruction with the
control's name. The model may answer that it cannot tell, and then nothing is suggested. At most 10 screenshots per
request.

**Documents (AI-06).** A person picks guides they can see, a page template and an instruction; the AI writes headings
and text from the template's outline and the guides' masked steps, and Nabu makes a draft page (ADR 0059) that ends
with a "Sources" section of live guide blocks linking back to every guide used. It is a new page owned by the person,
in Draft (ADR 0074), so nothing existing changes. The template can be one of the workspace's own (PAG-05, ADR 0074):
its headings are the outline and the text under them the hints, masked like the rest; its other blocks are not sent.

**Prompts are files.** Each prompt (`step-text`, `guide-overview`, `tips`, `control-label`, `document`) is a text file
with a `version:` line and `[system]` and `[user]` parts, embedded in the server. An operator can replace them all
with files in `AI:PromptsPath`; a workspace's admin can change one for the workspace. Every call logs the prompt and
its version (`step-text@1`, `tips@workspace`), and the admin page says when Nabu's own wording changed after a
workspace's copy was saved. Placeholders are filled with masked values only; unknown placeholders become empty.

**Language (L10N-03).** Every prompt says "Write in {language}", the English name of the guide's stored language
(`de-DE` becomes "German (Germany)").

**Limits (AI-07).** `AI:MonthlyTokenLimitPerWorkspace` (2,000,000) caps a workspace; its admin can set a lower limit.
Tokens in and out count, per calendar month in UTC. When the limit is reached, the AI buttons are disabled with "This
workspace has used its AI allowance for this month. AI is off until …", and the API answers 409 with the same message.
AI requests are also rate limited per person (`RateLimiting:AiPermitLimit`, 30 per 10 minutes). The admin page shows
the month's use, a chart of tokens per day for 30 days (Chart.js, the analytics chart's style) and the latest 50 calls.

**People's data.** Erasing a person (ADR 0044) removes their name from the usage log and from suggestions; the counts
stay with the workspace. Deleting a workspace or guide deletes its AI rows.

## Consequences

- With AI off, which is how Nabu ships, nothing changes and nothing is called; turning it on is two decisions, the
  operator's and the workspace admin's.
- What leaves the server is decided by types and one gateway, and tested with a recording provider, rather than by
  each feature remembering to mask.
- A model's mistakes cost a click: nothing reaches readers until an editor accepts it, a version comes first, and the
  version history can undo it.
- Masking is as good as the detectors: a name or a secret the workspace's rules do not match is sent as written, and
  the page and docs say so. Workspaces that cannot accept that leave AI off or use a local model (Ollama) on their own
  network.
- Token counts come from the provider; a provider that reports none counts as zero, so its use is limited only by the
  rate limit.
- The four new packages add about 2 MB to the server.
