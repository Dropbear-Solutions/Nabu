/**
 * CAP-16 (ADR 0046): blocked and allowed sites. A pattern is a host (`intranet.example`, that host only) or a host with
 * every host under it (`*.bank.example`, which also matches `bank.example` itself, as the browser's own match patterns
 * do). Hosts are compared in lower case and in their ASCII form (`xn--…` for international names); ports, schemes and
 * paths play no part. The server keeps workspace rules in the same form (`Nabu.Core.Privacy.SitePatterns`), and the
 * tests of both use the same cases.
 */

/** Where recording is allowed: sites never recorded, and lists of sites of which a page must match each (CAP-16). */
export interface SiteRules {
  /** Every blocked site, from every source: one match is enough to block a page. */
  blocked: string[];
  /** Each non-empty list of allowed sites (the organisation's, the workspace's, the person's): a page must match all of them. */
  allowed: string[][];
}

export const NO_SITE_RULES: SiteRules = { blocked: [], allowed: [] };

/** A host label: letters, digits and hyphens, not starting or ending with a hyphen. */
const LABEL = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/;
const IPV4 = /^\d{1,3}(?:\.\d{1,3}){3}$/;

/**
 * The pattern as it is kept and matched, from what a person typed: a host, `*.` and a host, or a web address (whose host
 * is used). Undefined for anything else, such as a lone `*`, a wildcard in the middle, a wildcard before an IP address,
 * or a name that is not a host.
 */
export function normaliseSite(value: string | undefined | null): string | undefined {
  const text = (value ?? '').trim();
  if (text.length === 0 || text.length > 2048) {
    return undefined;
  }

  // A scheme may come first (https://*.bank.example/login); the wildcard is the start of the host.
  const schemeEnd = text.indexOf('://');
  const scheme = schemeEnd >= 0 ? text.slice(0, schemeEnd + 3) : 'https://';
  let rest = schemeEnd >= 0 ? text.slice(schemeEnd + 3) : text;
  const wildcard = rest.startsWith('*.');
  if (wildcard) {
    rest = rest.slice(2);
  }

  let url: URL;
  try {
    url = new URL(scheme + rest);
  } catch {
    return undefined;
  }

  if ((url.protocol !== 'https:' && url.protocol !== 'http:') || url.username || url.password) {
    return undefined;
  }

  const host = url.hostname.replace(/\.$/, '').toLowerCase();
  if (host.startsWith('[')) {
    // IPv6: an address has nothing under it, and keeps its brackets, as the browser writes the host.
    return wildcard ? undefined : host;
  }

  if (IPV4.test(host)) {
    return wildcard ? undefined : host;
  }

  const labels = host.split('.');
  if (host.length === 0 || host.length > 253 || !labels.every((label) => LABEL.test(label))) {
    return undefined;
  }

  return wildcard ? `*.${host}` : host;
}

/** Whether a host (as the browser gives it: lower case, ASCII) is matched by a normalised pattern. */
export function siteMatches(pattern: string, host: string): boolean {
  const name = host.replace(/\.$/, '').toLowerCase();
  if (pattern.startsWith('*.')) {
    const root = pattern.slice(2);
    return name === root || name.endsWith(`.${root}`);
  }

  return name === pattern;
}

/** Each line or comma-separated entry of what a person typed, normalised; with the entries that are not sites. */
export function parseSiteList(text: string): { sites: string[]; invalid: string[] } {
  const sites: string[] = [];
  const invalid: string[] = [];
  for (const entry of text.split(/[\n,]/).map((line) => line.trim()).filter((line) => line.length > 0)) {
    const site = normaliseSite(entry);
    if (site === undefined) {
      invalid.push(entry);
    } else if (!sites.includes(site)) {
      sites.push(site);
    }
  }

  return { sites, invalid };
}

/** The patterns among `values` that are sites, normalised, each once (what an organisation's policy or a server sent). */
export function cleanSites(values: unknown): string[] {
  if (!Array.isArray(values)) {
    return [];
  }

  const sites: string[] = [];
  for (const value of values) {
    const site = typeof value === 'string' ? normaliseSite(value) : undefined;
    if (site !== undefined && !sites.includes(site)) {
      sites.push(site);
    }
  }

  return sites;
}

/**
 * Which pages Nabu may record, follow and take screenshots of: the single seam every such decision goes through. The
 * recorder is injected into a tab or a frame (CAP-14), a tab is followed (CAP-06, CAP-11) and a screenshot is taken
 * (CAP-02) only when it says yes. A web page (http or https), never the browser's own pages, the extension's pages or
 * other extensions'; never a blocked site (CAP-16: blocked wins over everything); and, for each list of allowed sites
 * that is not empty, only a site on it.
 */
export function isRecordable(url: string | undefined, rules: SiteRules = NO_SITE_RULES): boolean {
  if (!isWebPage(url)) {
    return false;
  }

  let host: string;
  try {
    host = new URL(url!).hostname;
  } catch {
    return false;
  }

  if (rules.blocked.some((pattern) => siteMatches(pattern, host))) {
    return false;
  }

  return rules.allowed.every((list) => list.length === 0 || list.some((pattern) => siteMatches(pattern, host)));
}

export function isWebPage(url: string | undefined): boolean {
  return url !== undefined && /^https?:\/\//i.test(url);
}
