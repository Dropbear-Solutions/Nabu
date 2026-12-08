import type { GuideList, GuideSummary } from '../shared/protocol';
import { isWebPage } from '../shared/sites';
import type { GuidePage, ServerGuide } from './api';

/**
 * GUI-01 and GUI-02 (ADR 0049): the guides the side panel shows. For the site in the tab in front: the library API's
 * `domain` filter (the host a guide was recorded on) for the tab's host, then for the same site without or with
 * `www.` and for the domain one level up (`app.example.com` also shows guides recorded on `example.com`), most
 * relevant first. A search goes to the library's search (LIB-02), in the library's order.
 */

/** What the side panel needs from the server. */
export interface GuideApi {
  listGuides(query: { domain?: string; q?: string; pageSize?: number }): Promise<GuidePage>;
}

/** The most guides the side panel lists at once. */
export const PAGE_SIZE = 20;

/** The order of statuses, most useful to a reader first; archived guides are left out by the library. */
const STATUS_ORDER = ['Published', 'InReview', 'Draft'];

/**
 * The hosts to look for guides of, most relevant first: the tab's own host, the same host without (or with) `www.`,
 * and the domain one level up when there is one with a dot in it. Nothing for a page that is not on the web.
 */
export function siteHosts(url: string | undefined): string[] {
  if (!isWebPage(url)) {
    return [];
  }

  let host: string;
  try {
    host = new URL(url!).hostname.toLowerCase();
  } catch {
    return [];
  }

  if (/^\[|^\d{1,3}(\.\d{1,3}){3}$/.test(host)) {
    return [host];
  }

  const hosts = [host, host.startsWith('www.') ? host.slice(4) : `www.${host}`];
  const labels = host.replace(/^www\./, '').split('.');
  if (labels.length > 2) {
    hosts.push(labels.slice(1).join('.'));
  }

  return [...new Set(hosts)];
}

/**
 * GUI-01: guides first by how closely their site matches the page (its own host first), then published before in
 * review before drafts, then the most recently updated first.
 */
export function rankGuides(guides: ServerGuide[], hosts: string[]): ServerGuide[] {
  const closeness = (guide: ServerGuide): number => {
    const index = hosts.indexOf((guide.sourceDomain ?? '').toLowerCase());
    return index < 0 ? hosts.length : index;
  };
  const status = (guide: ServerGuide): number => {
    const index = STATUS_ORDER.indexOf(guide.status);
    return index < 0 ? STATUS_ORDER.length : index;
  };
  return [...guides].sort((a, b) => closeness(a) - closeness(b) || status(a) - status(b) || b.updatedUtc.localeCompare(a.updatedUtc));
}

/** GUI-01: the guides for the site of a page, most relevant first. */
export async function guidesForSite(api: GuideApi, url: string): Promise<GuideList> {
  const hosts = siteHosts(url);
  if (hosts.length === 0) {
    return { guides: [], total: 0 };
  }

  const pages = await Promise.all(hosts.map((domain) => api.listGuides({ domain, pageSize: PAGE_SIZE })));
  const seen = new Set<string>();
  const all = pages.flatMap((page) => page.items).filter((guide) => !seen.has(guide.id) && seen.add(guide.id));
  const ranked = rankGuides(all, hosts).slice(0, PAGE_SIZE);
  return { guides: ranked.map(summary), total: pages.reduce((sum, page) => sum + page.total, 0), site: hosts[0]! };
}

/** GUI-02: the library's search, in its own order. */
export async function searchGuides(api: GuideApi, query: string): Promise<GuideList> {
  const text = query.trim();
  if (!text) {
    return { guides: [], total: 0 };
  }

  const page = await api.listGuides({ q: text.slice(0, 200), pageSize: PAGE_SIZE });
  return { guides: page.items.map(summary), total: page.total };
}

function summary(guide: ServerGuide): GuideSummary {
  return {
    id: guide.id,
    title: guide.title,
    status: guide.status,
    ...(guide.sourceDomain ? { sourceDomain: guide.sourceDomain } : {}),
    owner: guide.owner?.displayName ?? '',
    stepCount: guide.stepCount,
    updatedUtc: guide.updatedUtc,
  };
}
