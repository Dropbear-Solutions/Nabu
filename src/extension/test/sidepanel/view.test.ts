import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { useMessages } from '../../src/shared/i18n';
import { themeFor, applyColourMode } from '../../src/shared/theme';
import { guideItems, listStatus } from '../../src/sidepanel/view';
import { getMessage } from '../helpers';

/**
 * GUI-01 and GUI-02 (ADR 0049): the side panel lists guides as links that open them on the server in a new tab, says how
 * many there are or why there are none, and is light or dark like the web app.
 */
beforeEach(() => useMessages(getMessage));
afterEach(() => useMessages(undefined));

const guide = { id: '0b4f7f5e-1111-4c1d-9e7a-5d3c2b1a0f9e', title: 'Submit an expense claim', status: 'Published', sourceDomain: 'expenses.example', owner: 'Ada Lovelace', stepCount: 7, updatedUtc: '2026-12-05T10:00:00Z' };

group('guideItems (GUI-01, GUI-02)', () => {
  it('links each guide to the server, in a new tab, with its status, size, owner and date', () => {
    const [item] = guideItems(document, [guide], 'https://nabu.example.com');
    const link = item!.querySelector('a')!;
    expect(link.getAttribute('href')).toBe(`https://nabu.example.com/guides/${guide.id}`);
    expect(link.target).toBe('_blank');
    expect(link.rel).toBe('noopener noreferrer');
    expect(link.getAttribute('aria-label')).toBe('Open Submit an expense claim in a new tab');
    // Screen readers read the status and the details after the link's name.
    const described = link.getAttribute('aria-describedby')!.split(' ').map((id) => item!.querySelector(`#${id}`)!.textContent);
    expect(described[0]).toBe('Published');
    expect(described[1]).toContain('7 steps · Ada Lovelace · updated');
    expect(item!.querySelector('.guide-title')!.textContent).toBe('Submit an expense claim');
    expect(item!.querySelector('.badge')!.textContent).toBe('Published');
    expect(item!.textContent).toContain('7 steps · Ada Lovelace · updated');
  });

  it('says when a guide has a step on the page in front, before its status (GUI-01, ADR 0076)', () => {
    const [item] = guideItems(document, [{ ...guide, onPage: true }], 'https://nabu.example.com');
    const link = item!.querySelector('a')!;
    const described = link.getAttribute('aria-describedby')!.split(' ').map((id) => item!.querySelector(`#${id}`)!.textContent);
    expect(described.slice(0, 2)).toEqual(['On this page', 'Published']);
    expect([...item!.querySelectorAll('.badge')].map((badge) => badge.textContent)).toEqual(['On this page', 'Published']);
    const [other] = guideItems(document, [guide], 'https://nabu.example.com');
    expect(other!.textContent).not.toContain('On this page');
  });

  it('gives each list its own ids, so a guide can be in both', () => {
    const [site] = guideItems(document, [guide], 'https://nabu.example.com', 'site');
    const [result] = guideItems(document, [guide], 'https://nabu.example.com', 'results');
    expect(site!.querySelector('a')!.getAttribute('aria-describedby')).not.toBe(result!.querySelector('a')!.getAttribute('aria-describedby'));
  });

  it('never puts a title into the page as markup', () => {
    const [item] = guideItems(document, [{ ...guide, title: '<img src=x onerror=alert(1)>', stepCount: 1, status: 'InReview' }], 'https://nabu.example.com');
    expect(item!.querySelector('img')).toBeNull();
    expect(item!.querySelector('.guide-title')!.textContent).toBe('<img src=x onerror=alert(1)>');
    expect(item!.querySelector('.badge')!.textContent).toBe('In review');
    expect(item!.textContent).toContain('1 step · Ada Lovelace');
  });
});

group('listStatus', () => {
  it('says how many guides there are, or why there are none', () => {
    expect(listStatus({ guides: [guide], total: 1, site: 'expenses.example' }, 'site')).toBe('1 guide');
    expect(listStatus({ guides: [guide, guide], total: 12, site: 'expenses.example' }, 'site')).toBe('12 guides');
    expect(listStatus({ guides: [], total: 0, site: 'expenses.example' }, 'site')).toBe('No guides were recorded on this site yet.');
    expect(listStatus({ guides: [], total: 0 }, 'site')).toBe('Open a web page to see the guides for its site.');
    expect(listStatus({ guides: [], total: 0 }, 'search')).toBe('No guides match your search.');
  });
});

group('colour modes (BRD-06)', () => {
  it('follows the person’s choice in the web app, and the device when they chose that', () => {
    expect(themeFor('Dark', false)).toBe('dark');
    expect(themeFor('Light', true)).toBe('light');
    expect(themeFor('System', true)).toBe('dark');
    expect(themeFor(undefined, false)).toBe('light');
  });

  it('applies it to the page and keeps it for the next page', () => {
    const root = document.createElement('html');
    applyColourMode('Dark', root, () => ({ matches: false }));
    expect(root.dataset['bsTheme']).toBe('dark');
    const next = document.createElement('html');
    applyColourMode(undefined, next, () => ({ matches: false }));
    expect(next.dataset['bsTheme']).toBe('dark');
  });
});
