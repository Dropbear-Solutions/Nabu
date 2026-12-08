import { describe, expect, it } from 'vitest';
import { cleanSites, isRecordable, normaliseSite, parseSiteList, siteMatches } from '../../src/shared/sites';

/**
 * CAP-16 (ADR 0046): blocked and allowed sites, read as the server reads them (the same cases as
 * tests/Nabu.UnitTests/Privacy/SitePatternsTests.cs), and the one decision every recording step goes through.
 */
describe('normaliseSite (CAP-16)', () => {
  it.each([
    ['bank.example', 'bank.example'],
    ['  Bank.Example  ', 'bank.example'],
    ['*.bank.example', '*.bank.example'],
    ['*.Bank.Example.', '*.bank.example'],
    ['https://bank.example/login?next=1', 'bank.example'],
    ['https://*.bank.example/login', '*.bank.example'],
    ['bank.example:8443', 'bank.example'],
    ['http://192.168.1.10:8080/', '192.168.1.10'],
    ['[::1]', '[::1]'],
    ['localhost', 'localhost'],
    ['bücher.example', 'xn--bcher-kva.example'],
    ['*.bücher.example', '*.xn--bcher-kva.example'],
  ])('keeps %s as %s', (typed, pattern) => {
    expect(normaliseSite(typed)).toBe(pattern);
  });

  it.each(['', '   ', '*', '*.', 'bank.*.example', 'ba nk.example', 'bank_example.com', '-bank.example', '*.192.168.1.10', 'ftp://bank.example', 'user@bank.example'])(
    'refuses %j',
    (typed) => {
      expect(normaliseSite(typed)).toBeUndefined();
    },
  );
});

describe('siteMatches (CAP-16)', () => {
  it.each<[string, string, boolean]>([
    ['*.bank.example', 'bank.example', true],
    ['*.bank.example', 'www.bank.example', true],
    ['*.bank.example', 'a.b.bank.example', true],
    ['*.bank.example', 'notbank.example', false],
    ['*.bank.example', 'bank.example.evil.test', false],
    ['bank.example', 'bank.example', true],
    ['bank.example', 'BANK.EXAMPLE', true],
    ['bank.example', 'www.bank.example', false],
    ['[::1]', '[::1]', true],
  ])('%s against %s is %s', (pattern, host, matches) => {
    expect(siteMatches(pattern, host)).toBe(matches);
  });
});

describe('parseSiteList and cleanSites', () => {
  it('reads one site a line or comma, each once, and lists what is not a site', () => {
    expect(parseSiteList('bank.example\n *.Bank.Example , nope nope\n\nbank.example')).toEqual({ sites: ['bank.example', '*.bank.example'], invalid: ['nope nope'] });
  });

  it('keeps only the sites of a list from elsewhere', () => {
    expect(cleanSites(['*.Bank.Example', 7, '*', 'intranet.example', '*.bank.example'])).toEqual(['*.bank.example', 'intranet.example']);
    expect(cleanSites('bank.example')).toEqual([]);
  });
});

describe('isRecordable (CAP-14, CAP-16)', () => {
  it('records web pages only', () => {
    expect(isRecordable('https://app.example/page')).toBe(true);
    expect(isRecordable('http://localhost:8080/')).toBe(true);
    expect(isRecordable('chrome://extensions/')).toBe(false);
    expect(isRecordable('chrome-extension://abc/options.html')).toBe(false);
    expect(isRecordable('about:blank')).toBe(false);
    expect(isRecordable(undefined)).toBe(false);
  });

  it('never records a blocked site, whatever the allowed lists say', () => {
    const rules = { blocked: ['*.bank.example'], allowed: [['*.bank.example', 'app.example']] };
    expect(isRecordable('https://online.bank.example/accounts', rules)).toBe(false);
    expect(isRecordable('https://bank.example/', rules)).toBe(false);
    expect(isRecordable('https://app.example/', rules)).toBe(true);
  });

  it('records only sites on every list of allowed sites that has any', () => {
    const rules = { blocked: [], allowed: [['*.corp.example'], [], ['payroll.corp.example', 'hr.corp.example']] };
    expect(isRecordable('https://payroll.corp.example/run', rules)).toBe(true);
    expect(isRecordable('https://wiki.corp.example/', rules)).toBe(false);
    expect(isRecordable('https://payroll.example/', rules)).toBe(false);
  });
});
