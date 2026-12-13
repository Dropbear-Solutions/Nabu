import { t } from '../shared/i18n';
import type { GuideList, GuideSummary } from '../shared/protocol';

/**
 * GUI-01 and GUI-02 (ADR 0049): how the side panel shows a list of guides. Each guide is a link to it on the server,
 * which opens in a new tab: reachable with Tab, opened with Enter, named "Open … in a new tab" and described by its
 * status, size, owner and date, which screen readers read after the name.
 */

const STATUS: Record<string, () => string> = {
  Published: () => t('statusPublished'),
  InReview: () => t('statusInReview'),
  Draft: () => t('statusDraft'),
  Archived: () => t('statusArchived'),
};

const BADGE: Record<string, string> = {
  Published: 'text-bg-success',
  InReview: 'text-bg-warning',
  Draft: 'text-bg-secondary',
  Archived: 'text-bg-light border',
};

/**
 * The list items of a list of guides, each linking to the guide on `origin`. `list` names the list, so the ids of the
 * descriptions stay unique when a guide is in both lists.
 */
export function guideItems(document: Document, guides: GuideSummary[], origin: string, list = 'guides'): HTMLLIElement[] {
  return guides.map((guide, index) => {
    const item = document.createElement('li');
    item.className = 'list-group-item px-2 py-2';
    item.dataset['guideId'] = guide.id;

    const link = document.createElement('a');
    link.className = 'guide-link d-block text-body';
    link.href = `${origin}/guides/${encodeURIComponent(guide.id)}`;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    link.setAttribute('aria-label', t('openGuide', guide.title));

    const heading = document.createElement('div');
    heading.className = 'd-flex justify-content-between align-items-start gap-2';
    const title = document.createElement('span');
    title.className = 'guide-title fw-semibold small';
    title.textContent = guide.title;
    const status = document.createElement('span');
    status.className = `badge ${BADGE[guide.status] ?? 'text-bg-secondary'}`;
    status.textContent = STATUS[guide.status]?.() ?? guide.status;
    const badges = document.createElement('span');
    badges.className = 'd-flex gap-1 flex-shrink-0';
    // GUI-01 (ADR 0076): a guide with a step on the page in front says so, before its status.
    const page = guide.onPage ? document.createElement('span') : undefined;
    if (page) {
      page.className = 'badge text-bg-info';
      page.textContent = t('onThisPage');
      page.id = `${list}-${index}-page`;
      badges.append(page);
    }

    badges.append(status);
    heading.append(title, badges);

    const meta = document.createElement('div');
    meta.className = 'small text-body-secondary';
    const updated = formatDate(guide.updatedUtc);
    meta.textContent = guide.stepCount === 1 ? t('guideMetaOne', guide.owner, updated) : t('guideMeta', guide.stepCount, guide.owner, updated);

    status.id = `${list}-${index}-status`;
    meta.id = `${list}-${index}-details`;
    link.setAttribute('aria-describedby', [page?.id, status.id, meta.id].filter(Boolean).join(' '));
    link.append(heading, meta);
    item.append(link);
    return item;
  });
}

/** What a list says above its guides: how many there are, or why there are none. */
export function listStatus(list: GuideList, kind: 'site' | 'search'): string {
  if (list.guides.length === 0) {
    return kind === 'search' ? t('noSearchResults') : list.site ? t('noGuidesForSite') : t('noPage');
  }

  return list.total === 1 ? t('guideCountOne') : t('guideCountMany', Math.max(list.total, list.guides.length));
}

function formatDate(iso: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? '' : date.toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' });
}
