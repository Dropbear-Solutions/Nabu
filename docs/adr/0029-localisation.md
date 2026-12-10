# 29. Localisation: resources, the script bundle, culture and time zone

- Status: Accepted
- Date: 2026-12-07
- Requirement: L10N-01 (plumbing), L10N-06, USR-01; L10N-03 (templates, amended in M21)
- Decision record: Q6 (no second language yet; every string still moves to resources and a pseudo-language proves it)

## Context

v0.1 wrote every piece of text in English directly in Razor pages, page models, services, emails and scripts. The
profile already stored a culture and a time zone (USR-01), and the request culture formatted numbers, but some dates
were shown in UTC or in the browser's own format. v1 must be translatable (L10N-01) with dates, numbers and time
zones right for each person (L10N-06). The maintainer decided not to ship a second language yet.

## Decision

**The English text is the key.** Text goes through `IStringLocalizer`, keyed by its English wording, the ASP.NET
Core convention: a missing translation falls back to English, and pages read naturally in Razor.

| Where | How |
|---|---|
| Razor | `@L["Save profile"]`, `aria-label="@L["Close"]"`, `@L["{0} steps", count]` (`L` is injected in `_ViewImports`) |
| Text with markup | `@L.Html("Signed in as <strong>{0}</strong>", name)`: arguments are HTML-encoded, the resource's own markup is kept |
| Page models, endpoints, services | constructor parameter `IStringLocalizer<SharedResource> l` (web) or `IStringLocalizer l` (Nabu.Infrastructure); `l["…"]`; `TempData[...] = l["…"].Value` |
| Data annotations | `[Display(Name = "Time zone")]`, `ErrorMessage = "…"`: translated automatically; attributes without a message get a default English template (`LocalizedValidationAttributeAdapterProvider`) |
| Stored values shown as words | `L.Role(role)`, `L.Status(status)`, `L.Access(level)` (`DisplayText`); never `L[value.ToString()]` |
| Scripts | `const t = window.nabu.t;` then `t('Saved')`, `t('Step {0} of {1}', n, total)`; text is set with `.text()` and `.attr()`, never written inside HTML templates |
| Dates and numbers in scripts | `nabu.formatDateTime(iso)` and `nabu.formatNumber(n)`, in the person's culture and time zone |
| Emails | `EmailTemplates` take the localiser; the caller renders them in the recipient's culture (`CultureScope.For(culture)`) and states the time zone of any time |
| Logs, exceptions, configuration errors | stay English: they are for operators |

A key is always a string literal, so the resource files can list it; plurals use two keys (`"1 step"`,
`"{0} steps"`), and sentences are never built by joining translated pieces.

**Two resource files.** `Resources/SharedResource.resx` holds the server's text (pages, page models, endpoints,
services, emails, Identity and validation messages). `Resources/ClientResource.resx` holds the scripts' text: the
layout loads it as `/i18n/{culture}.js?v={hash}`, a small script that sets `window.nabu.strings`, cached for a year
because the hash changes with the content. Both are English, with the key as the value. A unit test
(`ResourceFilesTests`) scans the code and fails when a key is missing, unused or changed; running it with
`NABU_UPDATE_RESOURCES=1` rewrites the files. A second test (`ScriptTextTests`) fails when a script contains text
outside `t()`.

**Languages are discovered.** A translation is a file such as `SharedResource.de.resx` (and `ClientResource.de.resx`);
the build turns it into a satellite assembly, and `UiCultures` offers every language it finds. No code changes.
Translations can come from Weblate or Crowdin, which both read `.resx`.

**Culture and time zone.** The request culture is the person's profile choice, else the browser's
(`Accept-Language`); the UI language follows it where a translation exists, else English. `<html>` carries
`lang`, `data-culture` and `data-time-zone`, so scripts format dates and numbers the same way the server does.

**Proof: a pseudo-language.** Tests register `qps-ploc`, in which every string comes back accented and wrapped in
⟦ ⟧. `PseudoLocaleTests` loads every page (signed in, signed out, setup, error pages, a share link, an invitation,
and forms sent back with errors) and fails on any visible text, label, placeholder, alt text, confirmation question
or validation message that is not wrapped, other than data. The pseudo-language exists only in tests.

## Consequences

- Adding a language is translation work only; L10N-01 stays open until one ships (Q6).
- Each request for a page loads one more small, long-cached script.
- English wording changes change keys: a translator sees the new string as new, which is what should happen.
- Step text generated from templates (L10N-03) and AI text in the guide's language come with M21 and M18.

## Amendment (M21): generated text in the recorder's language (L10N-03)

Step text and guide titles are generated from templates (GEN-02, GEN-04) in a background job, where no request says
which language to use. They are written in the language of the **person who recorded**: the job runs the planner in
that person's profile culture (`CultureScope.For(culture)`), so whoever's request started the job, and whoever reads
the guide later, the stored text is in the recorder's language. Readers see the text as it was written; translating a
guide is L10N-04 (v2).

- **One template per sentence.** `Click the {0} button`, `Type "{0}" into {1}`, `How to create a new {0} in {1}`:
  each is a key of the shared resource, never built from translated pieces, so word order is the translator's. The
  planner and the step text generator (Nabu.Core) ask `ITextTemplates` for them with literal keys (`l["Click {0}"]`),
  which `ResourceFilesTests` finds like any other text; Nabu.Infrastructure answers from the shared resource in the
  current UI culture (`LocalizedTextTemplates`).
- **Names from the page stay as recorded.** Labels, options, page titles, typed values and site names are data:
  they go into the placeholders, HTML-encoded and in bold or as a link, exactly as before.
- **Key names are words Nabu writes**, so they are translated too (`Ctrl`, `Esc`, `Page Up`, the same keys as the
  editor's list of shortcuts). Delete and Insert are written `Del` and `Ins`: the English text is the key, and
  "Delete" and "Insert" are already buttons, which a translator would translate differently from the keys.
- **A broken translation never stops a guide.** A translated template whose placeholders cannot be filled (`{3}` for
  a template with one value) gives the English sentence instead.
- **Proof.** Unit tests run the generator and the planner with a stand-in language that marks every template. An
  integration test (`StepTextLanguageTests`) lets the pseudo-language stand in for a Finnish translation, records a
  guide as a person whose profile is Finnish and finds every word Nabu wrote inside ⟦ ⟧ and every recorded name
  unchanged; the same recording by someone whose profile is in English comes out in English.

AI text (AI-01 to AI-08) will be asked for in the same language when M18 adds it.

*Amended 2026-12-10 (ADR 0085): the Windows desktop recorder's text is translatable too. It is in
`desktop/src/Nabu.Recorder.Core/Properties/Strings.resx`, with names as keys (XAML needs names it can refer to with
`x:Static`, and the generated `Strings` class gives them), a comment for translators on each, and translations as
satellite assemblies beside it. Crowdin and Weblate read it like the server's files. `StringsTests` checks the
windows and the app's code hold no text of their own, and checks translations as `TranslationFilesTests` does.*
