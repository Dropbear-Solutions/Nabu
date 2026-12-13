# The Nabu browser extension

The extension records a process in Chrome, Microsoft Edge or Firefox and sends it to your own Nabu server, which turns
it into a step-by-step guide. Its side panel shows the guides for the site you are on. It talks only to the server you
give it: nothing goes to the Nabu project or anyone else.

## For administrators: let the extension sign in

The extension signs in on your server's own sign-in page (OpenID Connect with PKCE, SEC-09), so the server must know
the address the browser sends people back to after signing in. That address depends on the extension's ID:

1. Install the extension (below) on one computer and open its **Settings** page (it opens by itself after installing).
2. Under **For your administrator**, copy the line shown, for example
   `Authentication__Extension__RedirectUris__0=https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org/`.
3. Add it to the server's settings (`deploy/web.env`, next to `.env`) and restart the server:
   `docker compose up -d`.

Each way of installing gives the extension its own ID, so each needs its own line: add `__1`, `__2` and so on. The
same ID is used on every computer that installs the extension the same way (for example, from your organisation's
own package), so this is done once per package, not once per person. People who sign in with Microsoft need nothing
extra: the server's sign-in page offers the Microsoft button.

In Firefox the address is `https://<SHA-1 of the extension's ID>.extensions.allizom.org/`. For the Firefox package of a
Nabu release (ID `nabu@benringrose.github.io`) it is
`https://641f41350b3c807305bc652e76e01a79d58f7dc4.extensions.allizom.org/`; the settings page shows it too.

## Installing

Until the extension is published in the browsers' stores ([extension-stores.md](extension-stores.md) has the listing
and the steps), install it from a package. Each release has three:
`nabu-extension-chrome-<version>.zip`, `nabu-extension-edge-<version>.zip` and `nabu-extension-firefox-<version>.zip`.
Anyone can build them again from the release's sources and get the same files, byte for byte (see
[Building from source](#building-from-source)); the release's `SHA256SUMS` file lists each package's SHA-256.

### Chrome and Edge (120 or later)

1. Download the Chrome (or Edge) package from the release, or build it (below), and unzip it.
2. Open `chrome://extensions` (or `edge://extensions`), turn on **Developer mode**, choose **Load unpacked** and pick
   the unzipped folder.
3. Pin Nabu to the toolbar.

### Firefox (142 or later)

Firefox installs only extensions that Mozilla has signed; only Firefox ESR, Developer Edition and Nightly can be set to
install unsigned ones.

- **To try it out:** open `about:debugging`, choose **This Firefox**, then **Load Temporary Add-on…** and pick the
  Firefox package. Firefox removes it when it restarts.
- **Firefox ESR, Developer Edition or Nightly:** in `about:config`, set `xpinstall.signatures.required` to `false`. Rename
  the package to `.xpi`, open `about:addons`, choose the gear button, then **Install Add-on From File…**.
- **For an organisation:** sign the package as an unlisted add-on on addons.mozilla.org (free; Mozilla checks and signs
  the package, and nothing about your users is sent), then install it for everyone with a policy (below). An organisation
  that builds its own package can give it its own ID with `NABU_FIREFOX_ID`.

### For everyone in an organisation

Browser management installs the extension on every computer, and keeps its ID the same everywhere.

- **Chrome and Edge:** the `ExtensionSettings` policy with `"installation_mode": "force_installed"`. A package from
  outside the stores must be a `.crx` you pack yourself (`chrome://extensions`, **Pack extension**; keep the key, which
  fixes the ID) and serve with an update manifest. On Windows, Chrome and Edge force-install extensions from outside
  their stores only on computers joined to Active Directory or Microsoft Entra ID (or, for Chrome, enrolled in its
  cloud management).
- **Firefox:** `ExtensionSettings` in `policies.json` (see [Managed configuration](#managed-configuration)) with the
  address of the signed `.xpi`.

## Connecting and signing in (CAP-25, SEC-09)

1. In the extension's **Settings**, enter your server's address, for example `https://nabu.example.com`, and choose
   **Add server**. The browser asks to let Nabu reach that address. Only `https://` addresses are accepted
   (`http://localhost` is allowed for development).
2. Choose **Sign in**. Your server's sign-in page opens; sign in as usual. The extension receives a token from the
   server, never your password.
3. If you belong to more than one workspace, choose the one to record into.

You can add several servers and switch between them. **Sign out** revokes the extension's token on the server. When
your organisation has set the server (see [Managed configuration](#managed-configuration)), Settings shows it as **Set
by your organisation**: choose **Connect to …** with its address, then sign in; no other server can be added. If your
organisation only suggests the server, it is marked **Suggested by your organisation**, and you can still add others.

## Recording (CAP-01 to CAP-17, CAP-26)

1. Open the page where the process starts and click the Nabu toolbar button, then **Start recording** (or press
   **Alt+Shift+R**). The first time, the browser asks to let Nabu read the pages you record; Nabu asks once, for all
   sites, because a process often moves between sites, and the browsers only allow screenshots with access in that form.
2. The page counts down 3, 2, 1. Press **Esc** to cancel.
3. Work through the process. The toolbar badge shows **REC**, and a small indicator in the corner of the page shows the
   number of steps, with **Pause** and **Stop** (drag it aside if it covers something). Every click is a step with a
   screenshot; text you type is one step when you leave the field; dropdowns, checkboxes, page changes and keyboard
   shortcuts (such as Ctrl+S) are steps too, and so is Enter when it submits a form from a text field ("Press Enter to
   submit"). Nabu never records what you type key by key. The countdown and the indicator are hidden before every screenshot, so they
   are never in your guide.
4. Clicks and typing inside embedded frames (a payment form, a report) and inside web components count as steps too,
   highlighted where they are on the page. See [Frames and web components](#frames-and-web-components).
5. Moving to another tab or window of the browser is a step too ("Switch to tab: …"), and the recording follows you
   there. Tabs that show the browser's own pages, Nabu's pages, protected sites or sites Nabu does not record are not
   followed or captured. On a site Nabu does not record, recording pauses by itself until you leave it (see
   [Site lists](#site-lists)).
6. Use **Pause** and **Resume** to leave something out, **Take screenshot** (**Alt+Shift+S**) for a step that shows the
   page as it is, and **Delete last step** (**Alt+Shift+Z**) to remove a mistake.
7. Choose **Stop and upload** (or press **Alt+Shift+R** again). The recording uploads, the server writes the guide, and
   the guide opens in a new tab.

When the popup shows **Strict mode**, sensitive data is blurred on your computer before anything is uploaded (see
[Strict mode](#strict-mode)); it says who asked for it.

### Keyboard shortcuts (CAP-12)

| Shortcut | Does |
|---|---|
| Alt+Shift+R | Start recording the page you are on (with the countdown), or stop and upload |
| Alt+Shift+S | Take a screenshot step of the page you are on |
| Alt+Shift+Z | Delete the last step |

The popup lists them. Change them at `chrome://extensions/shortcuts` (`edge://extensions/shortcuts` in Edge), or with
**Change shortcuts** in the popup. In Firefox, open `about:addons`, choose the gear button, then **Manage Extension
Shortcuts**.

### Pending uploads (CAP-09)

A recording stays on your computer (in the extension's own storage) until your server confirms its guide, so a lost
network, a server that is down, closing the browser or a restart of the extension loses nothing. Several recordings
can wait, and you can start a new one while they do.

- The popup's **Pending uploads** list shows each one with its progress, or why it is waiting.
- Nabu retries by itself when the network or the server is back: after 30 seconds, then waiting twice as long each time
  (up to an hour), and at once when the browser goes back online, also after the browser restarts.
- **Retry now** tries straight away. **Discard** (it asks first) deletes the recording from your computer.
- If your sign-in expired, sign in again in **Settings**: the upload then continues by itself. If the server refused
  the recording, the message says why; fix it, then choose **Retry now**.
- Large screenshots go up in pieces, so a slow or unstable connection resumes where it stopped instead of starting the
  screenshot again. Guides finished long after you stopped recording open in a tab in the background.
- Key presses, tab switches and screenshot steps need a Nabu server of version 0.5 or later. An older server gets the
  rest of the recording.

## Frames and web components

CAP-14 and CAP-15 (ADR 0046, ADR 0076). The recorder runs in every frame of the page that shows a site Nabu may
record, from the same site or another one, and in frames that load later. While you record, the browser starts it in
each frame as the frame loads (all frames, including frames made by the page itself, such as `blob:` and `about:`
frames); it records only in the tabs you record. A step in a frame is placed on the page you see: its highlight is
where the frame shows it, and the step has the page's address and title. Its selector starts with the frames' own,
joined with ` >>> `, for example `#checkout >>> #pay`.

Some frames cannot be reached: the browser keeps extensions out of a few sites, other extensions' pages and pages that
your organisation blocks for extensions. A click into such a frame is still a step, a click on the frame with its
highlight, and the guide editor marks it: **Check this step: it happened inside a frame from another site that the
extension could not reach**. What you did inside that frame is not recorded. A frame of a site on a list of sites never
recorded is left out altogether (see [Site lists](#site-lists)).

Inside web components, the step is about the element you used, not the component around it, and its label is read
where the element is. Components that close their content to the page (a closed shadow root) are recorded as the
component itself: Nabu cannot see inside them.

## Site lists

CAP-16 (ADR 0046). Nabu can be kept off some sites, or kept to some. A site is written as a host:

- `intranet.example` is that site only.
- `*.bank.example` is `bank.example` and every site under it, such as `online.bank.example`.

An address such as `https://online.bank.example/login` is read as its host. Ports, paths and `http`/`https` play no
part. On a blocked site, Nabu never records, follows a tab or takes a screenshot; when a blocked site is shown in a
frame of another page, that frame is blurred whole in every screenshot, and nothing in it is recorded. Starting a
recording on a blocked site says why it cannot.

When you go to a blocked site while recording, in the recorded tab or by moving to a tab of one, recording **pauses by
itself** (ADR 0076). A banner at the top of the page says why and how to carry on, and the popup shows **Paused on a
blocked site**. Nothing is captured while recording is paused. Go back to the page you were recording, or on to another
site, and recording carries on by itself; the banner goes. **Hide** closes the banner, and stopping the recording from
the toolbar button works as always. If you had paused recording yourself, it stays paused until you resume it. The
banner is the only thing Nabu puts in a page of a blocked site: it reads nothing of the page.

There are three lists, and each can only make recording stricter:

| List | Set by | Where |
|---|---|---|
| Your own | You | The extension's **Settings**, under **Privacy**: **Sites never recorded** and **Only record on these sites** |
| The workspace's | Owners and admins | The workspace's **Redaction** page, as rules of kind **Blocked site** and **Allowed site** ([redaction.md](redaction.md#custom-rules)) |
| The organisation's | IT, through browser policy | `blockedSites` and `allowedSites` (see [Managed configuration](#managed-configuration)) |

A site blocked on any list is blocked: blocking wins over everything. A list of allowed sites keeps recording to the
sites on it; when more than one list has allowed sites, a site must be on each of them. Your settings show the sites
the workspace and your organisation already block or allow. With no lists at all (the default), Nabu records on any
web page. A change to your own list or the organisation's applies at once, also to a recording in progress; a change
to the workspace's applies from the next recording.

## Strict mode

PRV-04 and PRV-05 (ADR 0047). In strict mode, Nabu blurs sensitive data on your computer before anything is kept or
uploaded:

- Before each screenshot it reads the text of the page, and of every frame and open web component in it, and finds
  what the workspace's detectors find: email addresses, phone numbers, card numbers, IBANs, national ID numbers, API keys
  and the workspace's own patterns. Field values, placeholders and chosen options count too. Password fields are blurred
  whole, without being read.
- It blurs each of them in the screenshot with the same blur the server uses, which leaves nothing to read back. The
  pixels under the blur never leave the computer.
- It masks them as `••••••` in what the step says: typed text, the chosen option, the element's label and text, and the
  page's address and title.
- A frame it could not read in time, or all through, is blurred whole; if the page itself could not be read, the whole
  screenshot is blurred. When the page does not answer at all, the step is kept without a screenshot.

Strict mode is on when any of these asks for it, and none of them can turn it off for the others:

- you, with **Always record in strict mode** in the extension's Settings;
- the workspace, when an owner or admin turns on **Require strict mode** on the Redaction page
  ([redaction.md](redaction.md#strict-mode-in-the-browser-extension));
- your organisation, with `strictMode` (see [Managed configuration](#managed-configuration));
- until Nabu has read the workspace's recording rules for the first time (for example when it could not reach the
  server since it was installed), because the workspace may require it.

**CSS selector rules** apply with or without strict mode. What a workspace's or an organisation's selector names, for
example `#account-number`, is blurred in every screenshot, on your computer, and its text is left out of the steps.

The server still reads every screenshot it receives with its own detectors, as without strict mode, so what the
extension misses can still be blurred there. What the extension blurred cannot be unblurred by anyone, owners and
admins included: if it blurred something by mistake, record that step again or add a screenshot by hand. Strict mode
finds text, not pictures of text: a value shown as an image or drawn on a canvas is left to the server's OCR, or to a
selector rule.

## The recording policy

ADR 0047. The extension reads the rules of the workspace it records into from
`GET /api/v1/recordings/policy`, with the workspace in the `X-Nabu-Workspace` header, as for the other recording calls.
It needs a token with the `recordings:write` scope (the extension's own has it) of an editor, admin or owner of the
workspace; anyone else gets 403. The answer is never cached by the browser.

```json
{
  "strictMode": false,
  "detectors": {
    "automaticRedaction": true,
    "emails": true, "phones": true, "cardNumbers": true, "ibans": true, "apiKeys": true,
    "nationalIdFormats": ["us-ssn", "uk-nino", "es-dni"],
    "patterns": [{ "id": "3f1c2a9e-8d4b-4c7e-9a51-0e6b7d2f4c18", "pattern": "EMP-\\d{5}" }]
  },
  "selectors": ["#account-number"],
  "windowNames": [],
  "sites": { "blocked": ["*.bank.example"], "allowed": [] }
}
```

Only rules that are turned on are listed, without their names. Strict mode uses the detectors as ticked even when the
workspace's automatic redaction is off. `windowNames` are for the Windows desktop recorder of version 1.0. Servers that
have this call say `"apiMinorVersion": 2` (or later) in `GET /api/v1/server-info`; with an older server the extension
records without a workspace policy.

The extension keeps each workspace's policy on the computer, so a recording started without a network follows the
policy last seen. It reads the policy again when a recording starts, when you sign in or choose a workspace, and every
10 minutes while the popup is open.

## Managed configuration

ADM-08 (ADR 0047, ADR 0082). IT can set the extension up for everyone through browser policy. These settings only
ever make recording stricter: none can turn strict mode off, unblock a site or remove a selector rule.

| Setting | Type | What it does |
|---|---|---|
| `serverUrl` | string | The Nabu server, for example `https://nabu.example.com`. People cannot add or choose another one, unless `lockServerUrl` is `false`. They still connect to it in Settings (which lets the extension reach it) and sign in. |
| `lockServerUrl` | boolean | `false`: `serverUrl` is only suggested. Settings offers it, and it is used until the person chooses another, but people can add, choose and remove servers. `true` or not set: `serverUrl` is the only server. The desktop recorder's `LockServerUrl` policy works the same way. |
| `strictMode` | boolean | `true`: every recording is in strict mode. `false` or not set: the workspace and the person decide. |
| `blockedSites` | list of strings | Sites never recorded, added to the workspace's and the person's. |
| `allowedSites` | list of strings | When set, Nabu records only on these sites, whatever the workspace and the person allow. |
| `selectorRules` | list of strings | CSS selectors blurred in every screenshot and left out of steps, added to the workspace's. |

A value of the wrong type is ignored, as is a site or selector Nabu would not accept (a selector cannot contain `{`,
`}`, `<` or `>`). Chrome and Edge apply a change at once, also to a recording in progress; Firefox reads its policies
when it starts.

The policies below are for the extension's ID. In Chrome and Edge, it is the 32 letters shown on `chrome://extensions`
or `edge://extensions` with developer mode on; it stays the same for every computer that installs the same package. In
Firefox it is `nabu@benringrose.github.io`, unless you built the package with your own `NABU_FIREFOX_ID`.

### Windows: registry and Group Policy

Chrome reads an extension's policy from
`HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Google\Chrome\3rdparty\extensions\<extension ID>\policy`, and Edge from
`HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Edge\3rdparty\extensions\<extension ID>\policy`. Text is a string
value, `strictMode` and `lockServerUrl` a DWORD (1 for true, 0 for false), and each list a subkey whose values are
named `1`, `2`, `3` and so on. For Chrome, as a `.reg` file (with `lockServerUrl` 0, people may choose another server;
1, or leaving it out, locks the server):

```reg
Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Google\Chrome\3rdparty\extensions\abcdefghijklmnopabcdefghijklmnop\policy]
"serverUrl"="https://nabu.example.com"
"lockServerUrl"=dword:00000001
"strictMode"=dword:00000001

[HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Google\Chrome\3rdparty\extensions\abcdefghijklmnopabcdefghijklmnop\policy\blockedSites]
"1"="*.bank.example"
"2"="hr.example.com"

[HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Google\Chrome\3rdparty\extensions\abcdefghijklmnopabcdefghijklmnop\policy\selectorRules]
"1"="#account-number"
"2"=".salary"
```

For Edge, replace `Google\Chrome` with `Microsoft\Edge`. With Group Policy, deploy the same values with **Group Policy
Preferences**: in the Group Policy Management Editor, under **Computer Configuration**, **Preferences**, **Windows
Settings**, **Registry**, add one registry item for each value (the browsers' administrative templates have no setting
for an extension's own policy).

### Intune

On Windows, install the extension with the settings catalog: **Microsoft Edge**, **Extensions**, **Configure extension
management settings** (or Chrome's **Extension management settings**, from Google's templates), with JSON such as:

```json
{
  "abcdefghijklmnopabcdefghijklmnop": {
    "installation_mode": "force_installed",
    "update_url": "https://files.example.com/nabu/updates.xml"
  }
}
```

The settings catalog has no place for an extension's own policy, so set Nabu's settings with a platform script
(**Devices**, **Scripts and remediations**, **Platform scripts**; run it with the system's credentials, not the
signed-in person's, in 64-bit PowerShell). For Edge (use `Google\Chrome` for Chrome):

```powershell
$policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge\3rdparty\extensions\abcdefghijklmnopabcdefghijklmnop\policy'
if (Test-Path $policy) { Remove-Item -Path $policy -Recurse -Force }
New-Item -Path $policy -Force | Out-Null
New-ItemProperty -Path $policy -Name serverUrl -Value 'https://nabu.example.com' -PropertyType String | Out-Null
New-ItemProperty -Path $policy -Name lockServerUrl -Value 1 -PropertyType DWord | Out-Null   # 0: people may choose another server
New-ItemProperty -Path $policy -Name strictMode -Value 1 -PropertyType DWord | Out-Null
$lists = @{ blockedSites = @('*.bank.example', 'hr.example.com'); selectorRules = @('#account-number', '.salary') }
foreach ($name in $lists.Keys) {
    $key = New-Item -Path "$policy\$name" -Force
    $n = 1
    foreach ($entry in $lists[$name]) {
        New-ItemProperty -Path $key.PSPath -Name "$n" -Value $entry -PropertyType String | Out-Null
        $n++
    }
}
```

On macOS, use a **Preference file** profile (**Devices**, **Configuration**, **Create**, **macOS**, **Templates**,
**Preference file**) with the preference domain `com.google.Chrome.extensions.<extension ID>` for Chrome or
`com.microsoft.Edge.extensions.<extension ID>` for Edge, and the keys of the plist below, without the `<plist>` and
`<dict>` around them, as Intune asks.

### macOS

Chrome and Edge read an extension's policy from the managed preferences of the domain
`com.google.Chrome.extensions.<extension ID>` (Chrome) or `com.microsoft.Edge.extensions.<extension ID>` (Edge). Deliver
it with your device management as a configuration profile for that domain, with these keys:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>serverUrl</key>
  <string>https://nabu.example.com</string>
  <key>lockServerUrl</key>
  <true/>
  <key>strictMode</key>
  <true/>
  <key>blockedSites</key>
  <array>
    <string>*.bank.example</string>
    <string>hr.example.com</string>
  </array>
  <key>selectorRules</key>
  <array>
    <string>#account-number</string>
    <string>.salary</string>
  </array>
</dict>
</plist>
```

### Linux

Chrome reads every `.json` file in `/etc/opt/chrome/policies/managed/`, Chromium those in
`/etc/chromium/policies/managed/` and Edge those in `/etc/opt/edge/policies/managed/`. Add a file such as
`nabu.json`, readable by everyone and writable only by root:

```json
{
  "3rdparty": {
    "extensions": {
      "abcdefghijklmnopabcdefghijklmnop": {
        "serverUrl": "https://nabu.example.com",
        "lockServerUrl": true,
        "strictMode": true,
        "blockedSites": ["*.bank.example", "hr.example.com"],
        "selectorRules": ["#account-number", ".salary"]
      }
    }
  }
}
```

### Firefox

Firefox reads `policies.json` from the `distribution` folder of its installation (`C:\Program Files\Mozilla
Firefox\distribution\` on Windows, `Firefox.app/Contents/Resources/distribution/` on macOS), and on Linux also from
`/etc/firefox/policies/`. The extension's settings go under `3rdparty`; `ExtensionSettings` installs it:

```json
{
  "policies": {
    "ExtensionSettings": {
      "nabu@benringrose.github.io": {
        "installation_mode": "force_installed",
        "install_url": "https://files.example.com/nabu/nabu-extension-firefox-0.5.0.xpi"
      }
    },
    "3rdparty": {
      "Extensions": {
        "nabu@benringrose.github.io": {
          "serverUrl": "https://nabu.example.com",
          "lockServerUrl": true,
          "strictMode": true,
          "blockedSites": ["*.bank.example", "hr.example.com"],
          "selectorRules": ["#account-number", ".salary"]
        }
      }
    }
  }
}
```

### Checking a policy

Open `chrome://policy` (`edge://policy` in Edge, `about:policies` in Firefox): the extension's settings are listed with
its ID. In the extension's Settings, a server the organisation set is marked **Set by your organisation** (or
**Suggested by your organisation** with `lockServerUrl` false), and the **Privacy** section says which sites the
organisation blocks or allows and whether it requires strict mode.

## The side panel

GUI-01 and GUI-02 (ADR 0049). Choose **Guides for this site** in the popup to open Nabu's side panel (the sidebar in
Firefox). It lists the guides of your workspace for the site in front of you, those recorded on that very site first,
then published before in review before drafts, newest first. It follows you from tab to tab. The search box searches
the whole library: titles, descriptions and the text of steps. Each guide opens in a new tab.

Everything in the panel works with the keyboard: Tab moves between the search box and the guides, Enter searches or
opens a guide, and Esc clears the search. While the panel is open it sends your server the host name of the page in
front (for example `expenses.example.com`), never the page's content, and only to find its guides.

You choose in the extension's **Settings**, under **Privacy**, what the panel sends (GUI-01, ADR 0076):

- **Only the site's name** (the default): the host name, as above. The panel lists the guides with a step recorded
  on the site, including guides that started on another site (for example on a sign-in page).
- **The page's address**: also the page's address without anything after `?` or `#` (for example
  `https://expenses.example.com/claims/new`), which often holds search words, ids or tokens. Guides with a step on
  that very page come first, marked **On this page**. A server older than this version ignores the address and lists
  the site's guides as before.

## Capture for a step

EDT-10 (ADR 0076). In the guide editor, each step's **⋯** menu has **Capture for step N**. It asks the extension for a
new screenshot of that step from a tab you choose:

1. Open the page you want in a tab of the same browser, as you want it to look.
2. In the editor, choose **Capture for step N** in the step's menu.
3. The extension opens a small window of its own that lists your tabs (all but the editor's). Choose one with the
   mouse or the arrow keys and press **Capture this tab**. Cancel, Esc or closing the window gives the editor nothing.
4. The tab comes to the front for a moment and is captured; then the editor is back in front and the screenshot
   replaces the step's, as a pasted image would. The step's blurs, crop and annotations start again, as they do when
   you replace an image.

The screenshot is taken with your workspace's rules, as a recording is: strict mode when the workspace or you ask for
it (sensitive data blurred on your computer before upload), the CSS selector rules, and frames of blocked sites
blurred. A tab of a site the [site lists](#site-lists) keep Nabu off is shown in the list but cannot be chosen. The
server then checks the new screenshot for personal data as it does every screenshot added in the editor
([redaction.md](redaction.md)). It cannot be used while you are recording: finish the recording first.

It needs the extension installed in the browser you edit in and signed in to the server the guide is on. If it is not,
the button opens a dialog that says how to get it: install the extension, add the server in its settings, sign in, and
reload the editor. The extension asks for access to all sites before the first capture, as before the first recording,
if it does not have it yet.

How the page and the extension talk:

- The extension adds a small bridge script only to the pages of servers you added in its settings (it has their
  access since you added them), and only to the top page, not to frames. No other site can talk to the extension.
- The bridge answers two questions from the page: whether the extension is there and signed in to this server, and
  "capture for step N". It takes them only from the page's own window and address, and a capture only within moments
  of a click on the page (the browser's user activation); it never runs anything for the page.
- Nothing is captured until you choose the tab in the extension's own window, which no web page can reach. The
  screenshot goes back only to the editor tab that asked, and only if it still shows the same server; the extension
  does not keep it.

## Language and colours

The extension shows its text in the browser's language when it has it, and in English otherwise (only English so
far): its popup, settings and side panel, the countdown and recording indicator in the page you record, the last step
in the popup, and its error messages. What your server says (why it refused an upload, for example) is shown as the
server said it. Its pages are light or dark as you chose in the web app (**Light**, **Dark**, or **System** to follow your
device), and follow the device until you sign in.

## What the extension sees and keeps (PRV-01)

- The recorder runs only in the tabs you record in (the one you started in, tabs opened from it, and tabs you move to
  while recording), in the frames of those tabs that show sites Nabu may record, and only while recording. It is
  removed when you stop. While a recording runs, a page that loads in another tab starts the recorder too, only to ask
  whether its tab is recorded; it is not, so it stops there and records nothing. Nothing of Nabu's recorder runs in
  any page while nothing is recorded. The pages of your own Nabu server get the small bridge of
  [Capture for a step](#capture-for-a-step), which reads nothing of them.
- For each step it keeps the kind of action, the page address and title, the element's role, label and position,
  and a screenshot of the visible part of the tab. A screenshot is taken only while the recorded tab is the one on
  screen: a step that happens while you are looking at another tab, or with the window minimised, is kept without
  one, so no other tab is ever captured.
- **Passwords are never read.** For password fields, fields marked as current or new passwords or one-time codes,
  fields that were ever password fields (a "show password" button turns them into text fields) and fields whose name
  says they hold a secret (PIN, CVV and similar), the step is recorded as "Enter your password in …" without the
  value. The server drops such values again if one ever arrives. Screenshots show what is on screen, and password
  fields show dots; the server then blurs what its detectors find, and in [strict mode](#strict-mode) the extension
  blurs it first.
- Keyboard shortcuts are recorded as their keys (for example Ctrl+S), never as text: keys without Ctrl, Alt or Cmd
  are typing, which is recorded only as the field's final value. Nothing you press in a password field is recorded.
- Typed values longer than 1,000 characters are cut.
- Your sign-in token is kept in the browser's extension storage: the short-lived access token in memory only, the
  refresh token on disk. No password is ever stored.
- The workspace's recording policy and your own settings are kept in the extension's storage on this computer.

### Permissions

| Permission | Why |
|---|---|
| Access to all sites (asked for before the first recording or capture) | Recording the pages you work in, and taking screenshots of them |
| `activeTab`, `scripting`, `tabs` | Starting the recorder in the tab you record and in its frames as they load, and following you to other tabs; the bridge in your server's pages and the list of tabs for [Capture for a step](#capture-for-a-step) |
| `webNavigation` | Listing a recorded tab's frames, and noticing when one loads, so the recorder runs in them |
| `storage`, `unlimitedStorage` | Settings, the sign-in, and recordings waiting to upload |
| `identity` | Signing in on your server's own page |
| `alarms` | Retrying uploads, also after the browser restarts |
| `sidePanel` (Chrome and Edge) | The side panel |

Firefox also shows, before installing, that the extension sends pages' addresses, what you do in them and screenshots
of them while recording: to your own Nabu server.

## Building from source

```bash
cd src/extension
npm ci
npm run typecheck
npm test                    # Vitest unit tests
npm run build               # dist/chrome, dist/edge and dist/firefox
npm run package             # the same, plus the three .zip packages
npm run check:reproducible  # builds the packages twice and checks they are the same, byte for byte
```

The packages are reproducible: the same sources, the same `package-lock.json` and the same Node.js major version (22,
as in CI) give the same `.zip` files. `check:reproducible` prints each package's SHA-256; compare it with the
release's `SHA256SUMS`. Set `NABU_FIREFOX_ID` to build the Firefox package with an ID of your own.

`npm run build:e2e` builds `dist/e2e` and `dist/e2e-firefox`, used by the end-to-end tests: they are granted host
access at install, because a test cannot click the browser's permission prompt, and the Chrome one has a fixed key (so
a known extension ID). Never distribute them. The end-to-end tests (`tests/Nabu.E2ETests`) start the server on HTTPS,
load the Chrome build into Playwright's Chromium, sign in, record processes and check the guides and what was uploaded;
see [CONTRIBUTING](../CONTRIBUTING.md). The Firefox test drives Firefox with Selenium WebDriver and geckodriver: set
`NABU_FIREFOX` and `NABU_GECKODRIVER` to their paths if they are not on the `PATH`; without them the test is skipped.
With `NABU_E2E_CHANNEL=msedge` the tests load `dist/e2e` into an installed Microsoft Edge
instead of Playwright's Chromium; CI runs the extension tests that way too (CAP-18).

## Troubleshooting

| Problem | Cause and fix |
|---|---|
| Sign-in says the redirect URI is not allowed | The server does not know this extension's ID. Add the line from **For your administrator** to the server settings (above). |
| "This address did not answer like a Nabu server" | Check the address (no path needed) and that the server is reachable from this computer. |
| "This page cannot be recorded" | Browser pages (`chrome://`, `edge://`, `about:`), extension stores and other extensions are protected by the browser. |
| "Nabu does not record on this site" | The site is on a list of sites never recorded, or not on a list of the only sites recorded: yours, the workspace's or your organisation's. Your Settings show all three. |
| Steps have no screenshot | Another tab was in front, or the window was minimised, when the step happened, or the page did not answer in time. Nabu only takes screenshots of the tab it is recording; keep it in front while you work. |
| Part of a screenshot is blurred that should not be | In strict mode, something there looked like sensitive data, or a frame could not be checked in time. A workspace's or organisation's CSS selector rule may also name it. |
| A step inside a web component names the component, not the button | The component keeps its content closed to the page (a closed shadow root), so Nabu cannot see inside it. |
| The popup shows **Strict mode** and you did not turn it on | Your workspace or organisation requires it, or Nabu has not read your workspace's rules yet; the popup says which. |
| You cannot add or choose a server | Your organisation set the server through browser policy. |
| "Sign in to your Nabu server again" | The sign-in expired, your password changed, or an administrator signed you out. Sign in from Settings: the upload continues by itself. |
| A recording stays in **Pending uploads** | The server or the network is down. Nabu retries by itself; the list says when. Choose **Retry now** to try at once. |
| A keyboard shortcut does nothing | Another extension or the system may use it. Change it at `chrome://extensions/shortcuts` (in Firefox, **Manage Extension Shortcuts** in `about:addons`). |
| The side panel is empty for a site | No guide was recorded on that site; guides written by hand have no site. Search for them instead. |
