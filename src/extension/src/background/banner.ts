/**
 * CAP-16 (ADR 0076): the banner in a page of a site Nabu never records, while the recording is paused there. It says why
 * nothing is recorded and how to carry on.
 *
 * Both functions run in the page: `scripting.executeScript` sends their source, so they use nothing but their
 * arguments and the page's DOM, and import nothing. The banner is the only thing Nabu puts in a page of a blocked site:
 * it reads nothing of the page and listens only to its own Hide button. Like the recording indicator it lives in a
 * closed shadow root on a host whose style is inline and !important, so the page can neither read nor restyle it; it
 * follows the light or dark colour scheme of the computer.
 */
export interface SiteBannerText {
  title: string;
  why: string;
  how: string;
  hide: string;
}

/** What the extension keeps of the banner in its own (isolated) world of the page, out of the page's reach. */
export interface SiteBannerHandle {
  host: HTMLElement;
  root: ShadowRoot;
}

/** Shows the banner at the top of the page, in place of one already there. */
export function showSiteBanner(text: SiteBannerText): void {
  const scope = globalThis as typeof globalThis & { __nabuBanner?: SiteBannerHandle };
  scope.__nabuBanner?.host.remove();
  const host = document.createElement('nabu-site-banner');
  host.setAttribute('style', [
    'all: initial',
    'position: fixed',
    'top: 0',
    'left: 0',
    'right: 0',
    'z-index: 2147483647',
    'display: block',
    // Only the banner itself takes clicks: the page beside it stays usable.
    'pointer-events: none',
  ].map((rule) => `${rule} !important`).join('; '));
  const root = host.attachShadow({ mode: 'closed' });
  const style = document.createElement('style');
  style.textContent = `
:host { all: initial; }
* { box-sizing: border-box; font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; }
.banner { display: flex; align-items: flex-start; gap: 16px; margin: 8px auto; max-width: 760px; padding: 12px 16px; pointer-events: auto;
  border: 1px solid #ffe69c; border-radius: 8px; background: #fff3cd; color: #664d03; font-size: 14px; line-height: 20px;
  box-shadow: 0 4px 12px rgba(0, 0, 0, 0.2); }
.text { flex: 1; }
.title { display: block; margin-bottom: 4px; font-weight: 600; }
p { margin: 0 0 4px; }
button { all: unset; cursor: pointer; padding: 4px 12px; border-radius: 6px; border: 1px solid currentColor; font-size: 13px; line-height: 20px; }
button:hover { background: rgba(0, 0, 0, 0.08); }
button:focus-visible { outline: 2px solid #0d6efd; outline-offset: 2px; }
@media (prefers-color-scheme: dark) {
  .banner { border-color: #997404; background: #332701; color: #ffda6a; }
  button:hover { background: rgba(255, 255, 255, 0.12); }
  button:focus-visible { outline-color: #6ea8fe; }
}
`;
  const banner = document.createElement('div');
  banner.className = 'banner';
  // A live region that is in the page before its text, so screen readers say the text when it arrives.
  banner.setAttribute('role', 'status');
  const content = document.createElement('div');
  content.className = 'text';
  const title = document.createElement('strong');
  title.className = 'title';
  title.textContent = text.title;
  const why = document.createElement('p');
  why.textContent = text.why;
  const how = document.createElement('p');
  how.textContent = text.how;
  content.append(title, why, how);
  const hide = document.createElement('button');
  hide.type = 'button';
  hide.textContent = text.hide;
  hide.addEventListener('click', () => {
    host.remove();
    if (scope.__nabuBanner?.host === host) {
      delete scope.__nabuBanner;
    }
  });
  root.append(style, banner);
  // First in the page, so it is also the first thing the keyboard reaches.
  (document.body ?? document.documentElement).prepend(host);
  scope.__nabuBanner = { host, root };
  setTimeout(() => banner.append(content, hide), 50);
}

/** Removes the banner, if the page has one. */
export function hideSiteBanner(): void {
  const scope = globalThis as typeof globalThis & { __nabuBanner?: SiteBannerHandle };
  scope.__nabuBanner?.host.remove();
  delete scope.__nabuBanner;
}
