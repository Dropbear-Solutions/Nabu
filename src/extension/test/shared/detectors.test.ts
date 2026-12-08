import { describe, expect, it } from 'vitest';
import { DEFAULT_DETECTION, DEFAULT_NATIONAL_ID_FORMATS, compileCustomPattern, findSensitive, isIban, isSafePattern, luhn, maskSensitive, type DetectionOptions, type DetectedKind } from '../../src/shared/detectors';

/**
 * PRV-04 (ADR 0047): the detectors strict mode runs on the person's computer find what the server's find, with the same
 * cases as the server's tests (tests/Nabu.UnitTests/Privacy/SensitiveTextTests.cs).
 */
describe('findSensitive (PRV-03, PRV-04)', () => {
  it.each<[string, string, DetectedKind]>([
    ['Write to anna.smith+nabu@example.co.uk today', 'anna.smith+nabu@example.co.uk', 'email'],
    ['Call +1 (555) 123-4567 now', '+1 (555) 123-4567', 'phone'],
    ['Tel: +44 20 7946 0958', '+44 20 7946 0958', 'phone'],
    ['Bureau 01.23.45.67.89', '01.23.45.67.89', 'phone'],
    ['Card 4111 1111 1111 1111 exp 12/29', '4111 1111 1111 1111', 'cardNumber'],
    ['IBAN GB82 WEST 1234 5698 7654 32.', 'GB82 WEST 1234 5698 7654 32', 'iban'],
    ['SSN 123-45-6789', '123-45-6789', 'nationalId'],
    ['NI number AB 12 34 56 C', 'AB 12 34 56 C', 'nationalId'],
    ['DNI 12345678Z', '12345678Z', 'nationalId'],
    ['key AKIAIOSFODNN7EXAMPLE', 'AKIAIOSFODNN7EXAMPLE', 'apiKey'],
    ['token ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5', 'ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5', 'apiKey'],
    [
      'Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U',
      'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U',
      'apiKey',
    ],
    ['secret: Zq3XvB9kLm2Rt7Yw4Pn8Hs6Jd1Gf5Ka0', 'Zq3XvB9kLm2Rt7Yw4Pn8Hs6Jd1Gf5Ka0', 'apiKey'],
  ])('finds %s', (text, expected, kind) => {
    const found = findSensitive(text);
    expect(found).toHaveLength(1);
    expect(text.substring(found[0]!.start, found[0]!.start + found[0]!.length)).toBe(expected);
    expect(found[0]!.kind).toBe(kind);
  });

  it.each([
    'Updated 2026-12-07 10:00 by Kim',
    'Server 192.168.100.200 is up',
    'Windows 10.0.19045.3803',
    'Order 12345 shipped, total 1,234,567',
    'Card 4111 1111 1111 1112',
    'DNI 12345678A, BSN 111222334',
    'Id 0f8fad5b-d9cb-469f-a165-70867728950e, VeryLongIdentifierWithoutAnyDigitsInIt',
    'Customer reference 111222333',
  ])('leaves ordinary text alone: %s', (text) => {
    expect(findSensitive(text)).toEqual([]);
  });

  it('does not take an ID number with a wrong check for an ID', () => {
    expect(findSensitive('SSN 000-12-3456').some((m) => m.kind === 'nationalId')).toBe(false);
    expect(findSensitive('IBAN GB82 WEST 1234 5698 7654 33').some((m) => m.kind === 'iban')).toBe(false);
  });

  it('finds nine-digit national IDs only when the workspace asks', () => {
    const bsn = findSensitive('BSN 111222333', { ...DEFAULT_DETECTION, nationalIdFormats: ['nl-bsn'] });
    expect(bsn).toHaveLength(1);
    expect(bsn[0]!.detail).toBe('nl-bsn');
    expect(findSensitive('SIN 046 454 286', { ...DEFAULT_DETECTION, nationalIdFormats: ['ca-sin'] })).toHaveLength(1);
    expect(DEFAULT_NATIONAL_ID_FORMATS).toEqual(['us-ssn', 'uk-nino', 'es-dni']);
  });

  it('finds custom patterns, without regard to case, and skips one that could freeze the page', () => {
    const rule = '0b4f7f5e-1111-4c1d-9e7a-5d3c2b1a0f9e';
    const options: DetectionOptions = { ...DEFAULT_DETECTION, patterns: [{ id: rule, pattern: String.raw`EMP-\d{5}` }] };
    expect(findSensitive('Badge emp-12345 issued', options)).toEqual([{ start: 6, length: 9, kind: 'custom', detail: rule }]);

    expect(compileCustomPattern('([unclosed')).toBeUndefined();
    const slow: DetectionOptions = { ...DEFAULT_DETECTION, emails: false, phones: false, apiKeys: false, patterns: [{ id: rule, pattern: '(a+)+$' }] };
    const started = performance.now();
    expect(findSensitive(`${'a'.repeat(40)}!`, slow)).toEqual([]);
    expect(performance.now() - started).toBeLessThan(2000);
  });

  it('runs a .NET pattern that JavaScript reads only without Unicode mode', () => {
    expect(compileCustomPattern(String.raw`ORD\-\d{6}`)?.test('order ORD-123456')).toBe(true);
  });

  it('masks matches where they were found', () => {
    const text = 'Mail anna@example.com or bob@example.com today';
    expect(maskSensitive(text)).toBe('Mail •••••• or •••••• today');
    expect(maskSensitive('Nothing to hide')).toBe('Nothing to hide');
  });

  it('lets a specific detector win over a general one', () => {
    expect(findSensitive('SSN 123-45-6789').map((m) => m.kind)).toEqual(['nationalId']);
    expect(maskSensitive('Email anna@example.com, call +1 555 123 4567.')).toBe('Email ••••••, call ••••••.');
    expect(findSensitive('anna@example.com', { ...DEFAULT_DETECTION, emails: false })).toEqual([]);
  });
});

describe('isSafePattern (PRV-05)', () => {
  it.each([String.raw`EMP-\d{5}`, String.raw`(?<![\w-])ORD-[0-9]{6}(?![\w-])`, '(ab){1,5}', '[(a+)]+', String.raw`\(a+\)+`, 'a+b*c?', '(?:x|y)*'])('lets %s run', (pattern) => {
    expect(isSafePattern(pattern)).toBe(true);
  });

  it.each(['(a+)+$', String.raw`(\d*)*`, String.raw`(\w+\s?)*`, '(a{2,})+', '((ab)+c)*', '(x+){2,20}'])('leaves %s to the server', (pattern) => {
    expect(isSafePattern(pattern)).toBe(false);
  });
});

describe('checksums (PRV-03)', () => {
  it('checks card numbers with Luhn', () => {
    expect(luhn('4111111111111111')).toBe(true);
    expect(luhn('4111111111111112')).toBe(false);
    expect(luhn('0000000000000000')).toBe(false);
  });

  it('checks IBANs with mod 97', () => {
    expect(isIban('GB82 WEST 1234 5698 7654 32')).toBe(true);
    expect(isIban('DE89370400440532013000')).toBe(true);
    expect(isIban('GB82 WEST 1234 5698 7654 33')).toBe(false);
  });
});
