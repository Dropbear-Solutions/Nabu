# Publishing the browser extension to the stores (OSS-08)

Every release builds three packages of the browser extension (`nabu-extension-chrome-VERSION.zip`,
`nabu-extension-edge-VERSION.zip` and `nabu-extension-firefox-VERSION.zip`) and attaches them to the GitHub release.
CI checks that each is ready for its store (`python3 eng/stores.py check src/extension/dist`): manifest version 3, the
release's version number, the name and description within the stores' limits, icons of 16, 32, 48 and 128 pixels,
nothing the stores refuse (a `key`, an `update_url`, scripts from other sites), Firefox's add-on ID, minimum version
and data declaration, and an explanation below for every permission.

Publishing needs the maintainer's own developer accounts, so it is done by hand, with the texts on this page:

| Store | Account | Fee | Review |
|---|---|---|---|
| [Chrome Web Store](https://chrome.google.com/webstore/devconsole) | A Google account registered as a developer | A one-time registration fee (US$5 when this was written) | Usually a few days |
| [Microsoft Edge Add-ons](https://partner.microsoft.com/dashboard/microsoftedge/overview) | A Microsoft Partner Center account | None | Up to 7 working days |
| [Firefox Add-ons](https://addons.mozilla.org/developers/) | A Mozilla account | None | Automatic signing, then human review of listed add-ons |

Organisations do not need the stores: they can install the packages from the release with their own browser policies
([extension.md](extension.md#managed-configuration)).

## Listing

| Field | Text |
|---|---|
| Name | Nabu |
| Summary (132 characters at most) | Record a process in your browser and turn it into a step-by-step guide on your own Nabu server. |
| Category | Productivity (Chrome: Workflow & Planning) |
| Language | English |
| Website | https://github.com/benringrose/Nabu |
| Support | https://github.com/benringrose/Nabu/issues |
| Privacy policy | https://github.com/benringrose/Nabu/blob/main/docs/extension-stores.md#privacy-policy |
| Licence (Firefox) | GNU Affero General Public License v3.0 only |

**Description:**

> Nabu turns what you do in your browser into a step-by-step guide. Press Record, go through the process as usual,
> and press Stop: each click and each page becomes a step with its own screenshot and an instruction written for
> you. Edit the guide, blur what should not be seen, and share it with your colleagues or as a PDF, Word document or
> web page.
>
> Nabu is open source and self-hosted: the extension works with your organisation's own Nabu server, and sends
> recordings to that server and nowhere else. Passwords are never recorded, sensitive text can be blurred before it
> leaves your computer (strict mode), and your administrator can choose which sites may be recorded.
>
> You need a Nabu server to use the extension. To run one, see https://github.com/benringrose/Nabu.

**Screenshots** (1280 by 800): the recording indicator on a page, the finished guide in the editor, the side panel
with guides for the current site, and the options page. The README's screenshots are made by
`DocumentationScreenshots` in the end-to-end tests; take the store's at 1280 by 800 the same way.

## Permissions

Reviewers ask why the extension needs each permission. The check above fails if a permission is added without a line
here.

| Permission | Why Nabu needs it |
|---|---|
| `activeTab` | Takes the screenshot of the page the person is recording when they start, click or press the screenshot shortcut. |
| `scripting` | Adds the recorder to the page, and to its frames, when the person starts recording, so it sees their clicks and typing. Nothing runs on pages that are not being recorded. |
| `storage` | Keeps the address of the person's Nabu server, their sign-in to it, and the steps of a recording until they are uploaded. |
| `unlimitedStorage` | A recording waiting for the network to come back (several screenshots a step) can be larger than the default quota; without this it would be lost. |
| `identity` | Signs in to the person's own Nabu server through its sign-in page (OAuth 2.0 with PKCE), so the extension never sees a password. |
| `tabs` | Follows a recording from one tab to the next, and reads each page's address and title for the step's text. |
| `alarms` | Wakes the extension to try an upload again after the network failed. |
| `webNavigation` | Finds the frames of the page being recorded and notices when one loads, so steps inside frames are recorded too. |
| `sidePanel` | (Chrome and Edge) Shows the guides of the person's Nabu server that match the site they are on. Firefox uses its sidebar, which needs no permission. |
| `<all_urls>` | Optional, asked for when the person first records on a site or connects to their server: recording works on any site they choose, and their Nabu server can be at any address. |

**Single purpose (Chrome):** record a process in the browser and send it to the person's own Nabu server, which turns
it into a step-by-step guide.

**Remote code:** none. Every script is in the package; the content security policy allows only the package's own
scripts.

## Data the extension handles

| What | When | Where it goes |
|---|---|---|
| Screenshots of the pages being recorded | Only while recording | The person's own Nabu server |
| The addresses and titles of those pages, and what was clicked or typed there (never password fields) | Only while recording | The person's own Nabu server |
| The address of the Nabu server and the sign-in tokens for it | While signed in | Kept in the browser |

Nothing is sent to the Nabu project or to anyone else. There is no analytics, advertising or tracking.

- **Chrome Web Store, Privacy practices:** declare "Website content", "Web history" and "User activity"; certify that
  the data is not sold, not used or transferred for purposes unrelated to the extension's single purpose, and not used
  to determine creditworthiness.
- **Edge Add-ons:** the same declarations as Chrome.
- **Firefox:** the manifest declares `browsingActivity`, `websiteActivity` and `websiteContent` as required data
  collection, which Firefox shows before installing (Firefox 142 or later).

## Privacy policy

The Nabu browser extension records, while the person using it records a process, screenshots of the pages they visit,
those pages' addresses and titles, and the clicks and typing that make up the process (never the contents of password
fields). It sends them only to the Nabu server that person (or their organisation) connects it to, over HTTPS, and
keeps them in the browser only until they are uploaded. It keeps the server's address and the sign-in tokens for that
server in the browser. The Nabu project receives no data from the extension: no analytics, no crash reports, no
advertising. What happens to the recordings on the server is decided by whoever runs that server; Nabu's server lets
people export and erase their data.

## Notes for the reviewers

The extension needs a Nabu server. In each store's notes for the reviewers, give the address of a test server and a
test account (an Editor in a workspace with nothing confidential), with these steps:

1. Open the extension's options, enter the server address and choose **Connect**; sign in with the test account.
2. Open any website, choose **Record** in the extension's menu, click through a few pages and choose **Stop**.
3. The recording opens on the server as a guide with a step and a screenshot for each click.

## Each release

1. Download the three packages from the GitHub release (their SHA-256 are in `SHA256SUMS`).
2. Chrome Web Store: the item, **Package**, **Upload new package**; then **Submit for review**.
3. Edge Add-ons: the extension, **Packages**, **Replace**; then **Publish**.
4. Firefox Add-ons: **Upload New Version**, listed; then submit. Mozilla may ask for the source code: link the release's
   tag; `npm ci && npm run package` in `src/extension` gives the same package byte for byte (ADR 0048).
5. Update a permission's line above, and the store's privacy answers, whenever the extension asks for a new one.
