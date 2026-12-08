// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import type { ServerGuide } from '../../src/background/api';
import { guidesForSite, rankGuides, searchGuides, siteHosts, type GuideApi } from '../../src/background/guides';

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
    expect(asked).toEqual([{ domain: 'app.example.com', pageSize: 20 }, { domain: 'www.app.example.com', pageSize: 20 }, { domain: 'example.com', pageSize: 20 }]);
    expect(list.site).toBe('app.example.com');
    expect(list.guides.map((g) => g.id)).toEqual(['1', '2']);
    expect(list.guides[0]).toEqual({ id: '1', title: 'Guide 1', status: 'Draft', sourceDomain: 'app.example.com', owner: 'Ada', stepCount: 3, updatedUtc: '2026-12-07T10:00:00Z' });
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
