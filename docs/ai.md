# AI help (optional)

Nabu can use an AI model to suggest better step text, a guide's title, description and summary, tips, warnings and
prerequisites, and names for controls the recorder could not name, and to draft a page (a procedure, a training manual,
a runbook…) from several guides. **It is off as Nabu ships**, and while it is off
Nabu makes no AI calls at all and shows no AI buttons, pages or menu items. The design is ADR 0062.

## What the AI sees

- **Text is masked first.** Steps go as their number, action, page title and text, with email addresses, phone
  numbers, card numbers, IBANs, national ID numbers and the workspace's own patterns replaced by `••••••` (the
  workspace's **Administration → Redaction** settings; Nabu's defaults when auto-redaction is off). Page addresses,
  selectors and recorded values are not sent.
- **Screenshots are sent as readers see them**, with every blur and redaction drawn in, and only for "Name the controls
  of steps marked label unknown": the part of the screenshot around what was clicked, at most 1024 pixels a side.
- Masking catches what its rules match. A name or a secret no rule matches is sent as written. If that is not
  acceptable, leave AI off, or use a model on your own network (Ollama, LM Studio, vLLM).

Every call is logged (who, what for, model, tokens, how long), and shown on the workspace's AI page.

## Nothing changes until someone accepts it

The editor's **AI** button opens a panel. Each request makes suggestions, shown with the change word by word; each has
**Accept** and **Reject**. Accepting applies it as the person's own edit, after Nabu keeps the guide as it was as a
version ("Before an AI suggestion was accepted" in the history). A suggestion for text someone edited since cannot be
accepted. Asking again replaces the suggestions of that kind nobody decided on.

The AI writes in the guide's language (its **Language** setting). A new wording of a step keeps the callouts inside the
step as they are: the AI is not sent them and does not rewrite them.

## A document from guides (AI-06)

**Make a document with AI**, in the library with guides selected, asks for a page template (standard operating
procedure, onboarding checklist, training manual, runbook, IT ticket response, none, or one of your workspace's own templates) and what you want, in your own
words. Nabu sends the guides' titles, descriptions and step text, masked as above, with the template's headings (and,
for a workspace's template, the text under them as hints; its guides, pictures and files are not sent); no
screenshot is sent. Only guides you can read go, as you read them (in a folder that requires approvals, its published
version unless you can edit it), and at most 10 at a time.

The answer becomes a **new page** of yours: in your own space unless you choose a folder, a draft that nobody else sees
until you move or share it, written in your language. It holds the AI's headings and text, then a **Sources** section
with each guide as a live block, so the page links back to the guides and shows them as they are now. Read it and
correct it like any page before anyone relies on it: the AI is told to use only what the guides say and to mark what is
missing in square brackets, but it can still be wrong.

## Turning it on

1. **The server** (the operator): set `AI:Enabled` to `true` and, usually, a provider in `AI:Default`. The key is a
   secret: set it as the environment variable `AI__Default__ApiKey`, as a Docker secret of that name
   ([install.md](install.md#secrets-in-files-docker-secrets)) or with user-secrets, never in `appsettings.json`.
2. **Each workspace** (its Owners and Admins): **Administration → AI**, then **Use AI in this workspace**. Choose the
   server's provider or, if the server allows it, the workspace's own, and optionally a lower monthly token limit.
   **Test the connection** sends one short question with nothing from the workspace in it.

```jsonc
"AI": {
  "Enabled": true,
  "AllowWorkspaceProviders": true,
  "MonthlyTokenLimitPerWorkspace": 2000000,
  "Default": {
    "Provider": "OpenAiCompatible",       // None, OpenAiCompatible, AzureOpenAi or Anthropic
    "Endpoint": "http://ollama:11434/v1", // empty for OpenAI and Anthropic
    "Model": "<a model you pulled>",
    "VisionModel": "",                    // a model that reads images; empty to use Model for screenshots too
    "ApiKey": ""                          // AI__Default__ApiKey
  },
  "TimeoutSeconds": 120,
  "AllowedPrivateHosts": [],              // private hosts a workspace's own endpoint may reach
  "PromptsPath": ""                       // a folder of prompt files that replace Nabu's
}
```

| Provider | `Endpoint` | `Model` | Key |
|---|---|---|---|
| OpenAI | empty | the model's name, from OpenAI's model list | required |
| Ollama, LM Studio, vLLM | the server's `/v1` address, such as `http://ollama:11434/v1` | the model's name | usually none |
| Azure OpenAI | the resource, such as `https://contoso.openai.azure.com` | the deployment's name | required |
| Anthropic | empty | the model's name, from Anthropic's model list | required |

Choose a model that reads images as `VisionModel` (or `Model`) to name controls from screenshots.

Nabu asks for its answers in a fixed JSON shape (a JSON schema), which Ollama holds the model to, so even a small model
gives answers Nabu can read. Every push is tested against a real Ollama server with a very small model (`qwen2.5:0.5b`)
set up as above (`OllamaTests`); a larger model writes better text.

**Air-gapped servers** (ADR 0054) can use a model on the same network, such as an Ollama server on the same network;
nothing else is contacted.

**A workspace's own provider** is reached without the server's proxy, without following redirects, and only on public
addresses, so a workspace admin cannot point Nabu at something inside your network. List hosts in
`AI:AllowedPrivateHosts` to allow them (for example an Ollama server). Its key is kept encrypted and never shown again.

## Limits

A workspace may use `AI:MonthlyTokenLimitPerWorkspace` tokens (in and out) each calendar month (UTC), or less if its
admin sets a lower limit. When it is reached, AI is off for the workspace until the next month, and the AI panel says
so. Each person may also make 30 AI requests in 10 minutes (`RateLimiting:AiPermitLimit`, `RateLimiting:AiWindow`).

Each call is kept in the usage log (who asked, the feature, the provider and model, the tokens, when). People find
their own calls, and the suggestions they asked for or decided on, in the data they download from their profile
(`aiUsage` and `aiSuggestions` in `personal-data.json`). When a person is erased, the log keeps the calls but no longer
says who made them.

## Prompts

Each task has a prompt file: `step-text`, `guide-overview`, `tips`, `control-label` and `document`. They start with a
`version:` line, then a `[system]` part and a `[user]` part, with placeholders such as `{{language}}`, `{{title}}` and
`{{steps}}`. Every call logs which prompt and version it used.

- **For the whole server**, put files with those names (`step-text.txt` …) in a folder and set `AI:PromptsPath`.
- **For one workspace**, change a prompt on **Administration → AI → Prompts**. **Go back to the server's** removes the
  change. The page says when Nabu's own wording has changed since.

Keep the JSON shape each prompt asks for: Nabu checks every answer against it.

## The API

With the `guides:read` and `guides:write` scopes, for a guide the caller can edit (404 while AI is off):

| Request | What it does |
|---|---|
| `GET /api/v1/guides/{id}/ai/suggestions` | The suggestions nobody has decided on, with their change word by word. |
| `POST /api/v1/guides/{id}/ai/suggestions` `{"kind": "StepText"}` | Asks for suggestions: `StepText`, `Overview`, `Tips` or `ControlLabels` (optional `stepIds`). 409 when the workspace's allowance is used up or it has no provider; 502 when the provider fails. |
| `POST /api/v1/guides/{id}/ai/suggestions/{suggestionId}/accept` | Applies one. 409 if it was decided already or its text was edited since. |
| `POST /api/v1/guides/{id}/ai/suggestions/{suggestionId}/reject` | Turns one down. |
| `POST /api/v1/guides/{id}/ai/suggestions/reject-all` | Turns down all that are waiting. |

And, with `guides:write`, for an Editor, Admin or Owner of the workspace (404 while AI is off):

| Request | What it does |
|---|---|
| `POST /api/v1/ai/documents` `{"guideIds": […], "template": "sop", "instruction": "…", "folderId": null}` | Makes a draft page from up to 10 guides the caller can read (AI-06), and answers 201 with its `pageId` and `editUrl`. The template is `sop`, `onboarding`, `training`, `runbook`, `ticket-response`, `blank`, or the `id` of one of the workspace's own templates (PAG-05). 400 for a guide the caller cannot read; 409 and 502 as above. |
