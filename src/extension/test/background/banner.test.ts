import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { hideSiteBanner, showSiteBanner, type SiteBannerHandle, type SiteBannerText } from '../../src/background/banner';

/**
 * CAP-16 (ADR 0076): the banner in a page of a site Nabu never records, while the recording is paused there. The
 * functions run in the page, so they are tested in a page here.
 */
const text: SiteBannerText = {
  title: 'Nabu paused recording',
  why: 'This site is on a list of sites Nabu never records.',
  how: 'Go back to the page you were recording.',
  hide: 'Hide',
};

/** What the extension keeps in its own world of the page; the page itself cannot reach the closed shadow root. */
function handle(): SiteBannerHandle | undefined {
  return (globalThis as { __nabuBanner?: SiteBannerHandle }).__nabuBanner;
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 100));

beforeEach(() => {
  document.body.innerHTML = '<a href="#top">Top</a><main>Bank</main>';
});

afterEach(() => hideSiteBanner());

group('the banner on a blocked site (CAP-16)', () => {
  it('is first in the page, in a closed shadow root the page cannot reach or restyle', () => {
    showSiteBanner(text);
    const host = document.body.firstElementChild as HTMLElement;
    expect(host.tagName.toLowerCase()).toBe('nabu-site-banner');
    expect(host.shadowRoot).toBeNull();
    expect(host.getAttribute('style')).toContain('position: fixed !important');
    expect(host.getAttribute('style')).toContain('z-index: 2147483647 !important');
    // The strip beside the banner lets clicks through to the page.
    expect(host.getAttribute('style')).toContain('pointer-events: none !important');
    expect(document.body.textContent).toBe('TopBank');
  });

  it('says why nothing is recorded and how to carry on, in a live region screen readers announce', async () => {
    showSiteBanner(text);
    const root = handle()!.root;
    const banner = root.querySelector('[role="status"]')!;
    expect(banner).not.toBeNull();
    await settle();
    expect(banner.textContent).toBe(`${text.title}${text.why}${text.how}${text.hide}`);
    expect(root.querySelector('style')!.textContent).toContain('prefers-color-scheme: dark');
  });

  it('goes away with its Hide button', async () => {
    showSiteBanner(text);
    await settle();
    const button = handle()!.root.querySelector('button')!;
    expect(button.type).toBe('button');
    button.click();
    expect(document.querySelector('nabu-site-banner')).toBeNull();
    expect(handle()).toBeUndefined();
  });

  it('is shown once however often it is asked for, and removed when recording carries on', () => {
    showSiteBanner(text);
    showSiteBanner(text);
    expect(document.querySelectorAll('nabu-site-banner')).toHaveLength(1);
    hideSiteBanner();
    expect(document.querySelector('nabu-site-banner')).toBeNull();
    hideSiteBanner();
  });
});
