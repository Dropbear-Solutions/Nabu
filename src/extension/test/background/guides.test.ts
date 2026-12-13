// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import type { ServerGuide } from '../../src/background/api';
import { guidesForSite, pageAddress, rankGuides, searchGuides, siteHosts, type GuideApi } from '../../src/background/guides';

/** GUI-01 and GUI-02 (ADR 0049): the guides the side panel shows for a site, most relevant first, and a search. */
function guide(id: string, sourceDomain: string, status: string, updatedUtc: string): ServerGuide {
  return { id, title: `Guide ${id}`, status, sourceDomain, owner: { displayName: 'Ada' }, stepCount: 3, updatedUtc };
}

group('siteHosts (GUI-01)', () => {
  it('looks for the page’s host, the same site with or without www, and the domain one level up', () => {
    expect(siteHosts('https://app.expenses.example/claims?id=1')).toEqual(['app.expenses.example', 'www.app.expenses.example', 'expenses.example']);
    expect(siteHosts('https://www.example.com/')).toEqual(['www.example.com', 'example.com']);
    expect(siteHosts('https://example.com/')).toEqual(['example.com', 'www.example.com']);
    expect(siteHosts('http://192.168.1.10:8080/')).toEqual(['192.168.1.10']);
    expect(siteHosts('chrome://extensions/')).toEqual([]);
    expect(siteHosts(undefined)).toEqual([]);
  });
});

group('rankGuides (GUI-01)', () => {
  it('puts the page’s own site first, then published guides, then the most recently updated', () => {
    const hosts = ['app.example.com', 'www.app.example.com', 'example.com'];
    const ranked = rankGuides([
      guide('a', 'example.com', 'Published', '2026-12-07T09:00:00Z'),
      guide('b', 'app.example.com', 'Draft', '2026-12-07T10:00:00Z'),
      guide('c', 'app.example.com', 'Published', '2026-12-01T10:00:00Z'),
      guide('d', 'app.example.com', 'Published', '2026-12-05T10:00:00Z'),
      guide('e', 'app.example.com', 'InReview', '2026-12-06T10:00:00Z'),
    ], hosts);
    expect(ranked.map((g) => g.id)).toEqual(['d', 'c', 'e', 'b', 'a']);
  });

  it('puts guides with a step on the page first, when the server was asked about it (ADR 0076)', () => {
    const hosts = ['app.example.com', 'example.com'];
    const ranked = rankGuides([
      guide('a', 'app.example.com', 'Published', '2026-12-07T09:00:00Z'),
      { ...guide('b', 'example.com', 'Draft', '2026-12-01T10:00:00Z'), onPage: true },
      { ...guide('c', 'app.example.com', 'Published', '2026-12-01T10:00:00Z'), onPage: false },
    ], hosts);
    expect(ranked.map((g) => g.id)).toEqual(['b', 'a', 'c']);
  });
});

group('pageAddress (GUI-01, ADR 0076)', () => {
  it('is the page’s address without its query and fragment, and nothing for a page that is not on the web', () => {
    expect(pageAddress('https://app.example.com/claims/new?id=7&token=secret#receipt')).toBe('https://app.example.com/claims/new');
    expect(pageAddress('https://app.example.com')).toBe('https://app.example.com/');
    expect(pageAddress('http://192.168.1.10:8080/a%20b')).toBe('http://192.168.1.10:8080/a%20b');
    expect(pageAddress('https://user:secret@app.example.com/claims')).toBeUndefined();
    expect(pageAddress('chrome://extensions/')).toBeUndefined();
    expect(pageAddress(undefined)).toBeUndefined();
  });
});

group('guidesForSite and searchGuides (GUI-01, GUI-02)', () => {
  it('asks the library for each of the site’s hosts and lists each guide once', async () => {
    const asked: unknown[] = [];
    const api: GuideApi = {
      listGuides: async (query) => {
        asked.push(query);
        const items = query.domain === 'app.example.com'
          ? [guide('1', 'app.example.com', 'Draft', '2026-12-07T10:00:00Z')]
          : query.domain === 'example.com' ? [guide('2', 'example.com', 'Published', '2026-12-07T10:00:00Z'), guide('1', 'app.example.com', 'Draft', '2026-12-07T10:00:00Z')] : [];
        return { items, total: items.length };
      },
    };
    const list = await guidesForSite(api, 'https://app.example.com/claims');
    expect(asked).toEqual([
      { domain: 'app.example.com', site: 'app.example.com', pageSize: 20 },
      { domain: 'www.app.example.com', site: 'www.app.example.com', pageSize: 20 },
      { domain: 'example.com', site: 'example.com', pageSize: 20 },
    ]);
    expect(list.site).toBe('app.example.com');
    expect(list.guides.map((g) => g.id)).toEqual(['1', '2']);
    expect(list.guides[0]).toEqual({ id: '1', title: 'Guide 1', status: 'Draft', sourceDomain: 'app.example.com', owner: 'Ada', stepCount: 3, updatedUtc: '2026-12-07T10:00:00Z' });
  });

  it('sends the page’s address only when the person chose it, once, and lists the page’s guides first (ADR 0076)', async () => {
    const asked: unknown[] = [];
    const api: GuideApi = {
      listGuides: async (query) => {
        asked.push(query);
        const items = query.domain !== 'app.example.com'
          ? []
          : [guide('1', 'app.example.com', 'Published', '2026-12-07T10:00:00Z'), { ...guide('2', 'app.example.com', 'Draft', '2026-12-01T10:00:00Z'), onPage: query.site?.startsWith('https://') === true }];
        return { items, total: items.length };
      },
    };
    const url = 'https://app.example.com/claims/new?id=7#receipt';

    const byHost = await guidesForSite(api, url);
    expect(asked.every((query) => !(query as { site: string }).site.includes('/'))).toBe(true);
    expect(byHost.guides.map((g) => [g.id, g.onPage])).toEqual([['1', undefined], ['2', undefined]]);

    asked.length = 0;
    const byPage = await guidesForSite(api, url, 'page');
    expect(asked).toEqual([
      { domain: 'app.example.com', site: 'https://app.example.com/claims/new', pageSize: 20 },
      { domain: 'www.app.example.com', site: 'www.app.example.com', pageSize: 20 },
      { domain: 'example.com', site: 'example.com', pageSize: 20 },
    ]);
    expect(byPage.guides.map((g) => [g.id, g.onPage])).toEqual([['2', true], ['1', undefined]]);
  });

  it('searches the library, and asks nothing for an empty search or a page that is not on the web', async () => {
    const asked: unknown[] = [];
    const api: GuideApi = { listGuides: async (query) => (asked.push(query), { items: [guide('9', 'x.example', 'Published', '2026-12-07T10:00:00Z')], total: 1 }) };
    expect((await searchGuides(api, '  expenses  ')).guides.map((g) => g.id)).toEqual(['9']);
    expect(await searchGuides(api, '   ')).toEqual({ guides: [], total: 0 });
    expect(await guidesForSite(api, 'about:blank')).toEqual({ guides: [], total: 0 });
    expect(asked).toEqual([{ q: 'expenses', pageSize: 20 }]);
  });
});
