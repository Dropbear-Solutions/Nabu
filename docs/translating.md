# Translating Nabu

Nabu can show its pages, emails and messages, and write the text of new steps, in any language that has a
translation (L10N-01, [ADR 0029](adr/0029-localisation.md)). English is the only language that ships today; this page
explains how to add another. You need no programming to translate, and a native speaker should review each language
before it is released.

## What there is to translate

| File | What it holds |
|---|---|
| `src/Nabu.Web/Resources/SharedResource.resx` | The server: pages, emails, messages, and the sentences Nabu writes for new steps and titles ("Click the {0} button") |
| `src/Nabu.Web/Resources/ClientResource.resx` | Text the pages' scripts show (the editor, dialogs, toasts) |
| `src/extension/public/_locales/en/messages.json` | The browser extension |

Each text's English wording is also its name (its key), so when the English wording changes, translators see a new
text, which is what should happen. The documentation in `docs/` and the Windows desktop recorder are English only for
now.

## Rules for each text

- **Keep the placeholders.** `{0}`, `{1}` (in the extension, `$COUNT$`) stand for a value Nabu fills in: a name, a
  number, a date. Every placeholder of the English text must be in the translation, once or more; their order may change
  (`Step {0} of {1}` can become `{1} 中的第 {0} 步`).
- **Keep markup.** `<strong>{0}</strong>` stays as it is; translate only the words around it.
- **Names of keys on the keyboard are words too:** `Ctrl`, `Esc`, `Page Up` are written as your language writes them.
- **Two texts for plurals.** English has `1 step` and `{0} steps`; translate each as your language says it for one and
  for more. Languages with more plural forms use the most natural wording for the second.
- **Leave a text out rather than leave it empty.** A text that is missing shows in English; an empty one is an error.
- **Formal or informal:** use the form your language uses in business software. Say which in your pull request, so the
  next translator keeps it.

## With Crowdin

`crowdin.yml` at the root of the repository tells Crowdin where the English files are and where each translation goes
(`SharedResource.de.resx`, `_locales/de/messages.json`, with `pt-BR`, `zh-Hans` and `zh-Hant` for the languages
that need a region or script). The maintainer connects the Crowdin project to GitHub with Crowdin's GitHub
integration; translators then work in Crowdin's editor, and Crowdin opens pull requests with the translations. The
project ID and token are set in Crowdin's integration or as `CROWDIN_PROJECT_ID` and `CROWDIN_PERSONAL_TOKEN`, never in
the repository.

## With Weblate

Create one component for each file, with these settings:

| Component | File format | Monolingual base language file | File mask |
|---|---|---|---|
| Server | .NET resource file (RESX) | `src/Nabu.Web/Resources/SharedResource.resx` | `src/Nabu.Web/Resources/SharedResource.*.resx` |
| Scripts | .NET resource file (RESX) | `src/Nabu.Web/Resources/ClientResource.resx` | `src/Nabu.Web/Resources/ClientResource.*.resx` |
| Extension | WebExtension JSON | `src/extension/public/_locales/en/messages.json` | `src/extension/public/_locales/*/messages.json` |

Set the language code style to match the files (`pt-BR` for the server, `pt_BR` for the extension).

## By hand

1. Copy `SharedResource.resx` to `SharedResource.de.resx` (with your language's code) and `ClientResource.resx` to
   `ClientResource.de.resx` in the same folder. Translate each `<value>`; leave each `name` as it is.
2. For the extension, copy `_locales/en` to `_locales/de` and translate each `"message"` (leave the `"description"`,
   which explains the text to you).
3. Check the files:
   ```bash
   dotnet test --project tests/Nabu.UnitTests --filter "FullyQualifiedName~Localization"
   ```
   `TranslationFilesTests` names any text that is not in the English file, has lost a placeholder or is empty, and any
   file named after a language .NET does not know.
4. Run Nabu (see [CONTRIBUTING.md](../CONTRIBUTING.md)): the language is found when the app is built, with no code
   change. Choose it under **Language and region** in your profile and look at the pages you translated; long words
   can break a layout.
5. Open a pull request.

## For developers

How text enters the resource files, and the test-only pseudo-language that proves every text can be translated, are in
[CONTRIBUTING.md](../CONTRIBUTING.md#text-translations-and-colour-modes).
