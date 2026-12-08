/**
 * PRV-04 (ADR 0047): the server's detectors of sensitive text (`Nabu.Core.Privacy.SensitiveText`, ADR 0042), ported to
 * TypeScript so strict mode can find the same things on the person's computer, before anything is uploaded: email
 * addresses, phone numbers, card numbers (Luhn check), IBANs (mod-97 check), national ID numbers (each format's own
 * check), API keys and tokens, and a workspace's own patterns. The tests use the same cases as the server's. Matches
 * never overlap: where two detectors find the same text, the more specific one wins.
 *
 * The server's regular expressions are .NET's; these are the same expressions in JavaScript's syntax. .NET's `\w` is
 * Unicode-aware, so lookarounds use the Unicode classes it stands for.
 */

export type DetectedKind = 'email' | 'phone' | 'cardNumber' | 'iban' | 'nationalId' | 'apiKey' | 'custom';

/** A piece of text a detector found: where it is, what it is, and for national IDs and custom rules, which one. */
export interface TextMatch {
  start: number;
  length: number;
  kind: DetectedKind;
  detail?: string;
}

/** A workspace's own pattern (PRV-05): a .NET regular expression, matched without regard to case. */
export interface CustomPattern {
  id: string;
  pattern: string;
}

/** Which detectors run (the workspace's choices, from its recording policy). */
export interface DetectionOptions {
  emails: boolean;
  phones: boolean;
  cardNumbers: boolean;
  ibans: boolean;
  apiKeys: boolean;
  nationalIdFormats: string[];
  patterns: CustomPattern[];
}

/** What masked text reads as, as on the server (PRV-06). */
export const MASK = '••••••';

/** .NET's `\w`: letters, combining marks, decimal digits and connector punctuation. */
const W = String.raw`[\p{L}\p{Mn}\p{Nd}\p{Pc}]`;

const EMAIL = String.raw`[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)*\.[A-Za-z]{2,24}`;
const PHONE = String.raw`(?<!(?:${W}|\+))(?:\+|00)?\(?\d[\d\s().\-]{6,20}\d(?!${W})`;
const DATE = /^(?:\d{4}[./-]\d{1,2}[./-]\d{1,2}|\d{1,2}[./-]\d{1,2}[./-]\d{2,4})(?:\s+\d{1,2})?$/u;
const IP_ADDRESS = /^\d{1,3}(?:\.\d{1,3}){3}$/u;
const CARD = String.raw`(?<!${W})\d(?:[ \-]?\d){12,18}(?!${W})`;
const IBAN = String.raw`(?<!${W})[A-Z]{2}\d{2}(?:[ ]?[A-Z0-9]){11,30}(?!${W})`;
// AWS, GitHub, GitLab, Slack, Stripe, OpenAI, Anthropic, Google, Nabu's own tokens, JSON Web Tokens and PEM keys.
const KNOWN_KEY = [
  String.raw`(?:A(?:KIA|SIA)[0-9A-Z]{16})`,
  String.raw`(?:gh[pousr]_[A-Za-z0-9]{30,255})|(?:github_pat_[A-Za-z0-9_]{40,255})|(?:glpat-[A-Za-z0-9_\-]{20,})`,
  String.raw`(?:xox[abposr]-[A-Za-z0-9\-]{10,})`,
  String.raw`(?:(?:sk|rk|pk)_(?:live|test)_[A-Za-z0-9]{16,})`,
  String.raw`(?:sk-(?:ant-|proj-)?[A-Za-z0-9_\-]{20,})`,
  String.raw`(?:AIza[0-9A-Za-z_\-]{35})`,
  String.raw`(?:nabu_(?:pat|key)_[A-Za-z0-9_\-]{43})`,
  String.raw`(?:eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})`,
  String.raw`(?:-----BEGIN [A-Z ]*PRIVATE KEY-----)`,
].join('|');
const TOKEN_CANDIDATE = String.raw`(?<![A-Za-z0-9+/_\-])[A-Za-z0-9+/_\-]{24,200}={0,2}(?![A-Za-z0-9+/_\-])`;
const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/u;

/** A national ID number format: how it looks, and the check that confirms it. */
interface NationalIdFormat {
  name: string;
  pattern: string;
  isValid: (value: string) => boolean;
  onByDefault: boolean;
}

const NINE_DIGITS = String.raw`(?<!(?:${W}|-))\d{3}[ \-]?\d{3}[ \-]?\d{3}(?!(?:${W}|-))`;

/** PRV-03: the formats Nabu knows, in the server's order (`NationalIds.Formats`). */
export const NATIONAL_ID_FORMATS: readonly NationalIdFormat[] = [
  { name: 'us-ssn', pattern: String.raw`(?<!(?:${W}|-))(?!000|666|9\d\d)\d{3}-(?!00)\d{2}-(?!0000)\d{4}(?!(?:${W}|-))`, isValid: () => true, onByDefault: true },
  { name: 'uk-nino', pattern: String.raw`(?<!${W})(?!BG|GB|NK|KN|TN|NT|ZZ)[A-CEGHJ-PR-TW-Z][A-CEGHJ-NPR-TW-Z] ?\d{2} ?\d{2} ?\d{2} ?[A-D](?!${W})`, isValid: () => true, onByDefault: true },
  { name: 'es-dni', pattern: String.raw`(?<!${W})[XYZ0-9]\d{7}[ \-]?[A-Za-z](?!${W})`, isValid: isSpanishDni, onByDefault: true },
  { name: 'nl-bsn', pattern: NINE_DIGITS, isValid: (v) => weightedSum(digits(v), [9, 8, 7, 6, 5, 4, 3, 2, -1], 11), onByDefault: false },
  { name: 'ca-sin', pattern: NINE_DIGITS, isValid: (v) => luhn(digits(v)), onByDefault: false },
  { name: 'au-tfn', pattern: NINE_DIGITS, isValid: (v) => weightedSum(digits(v), [1, 4, 3, 7, 5, 8, 6, 9, 10], 11), onByDefault: false },
];

export const DEFAULT_NATIONAL_ID_FORMATS: readonly string[] = NATIONAL_ID_FORMATS.filter((f) => f.onByDefault).map((f) => f.name);

/** The server's defaults: every detector, the national ID formats on by default, no patterns of the workspace's own. */
export const DEFAULT_DETECTION: DetectionOptions = {
  emails: true,
  phones: true,
  cardNumbers: true,
  ibans: true,
  apiKeys: true,
  nationalIdFormats: [...DEFAULT_NATIONAL_ID_FORMATS],
  patterns: [],
};

const compiled = new Map<string, RegExp>();

function regex(source: string, flags = 'gu'): RegExp {
  const key = `${flags}/${source}`;
  let found = compiled.get(key);
  if (!found) {
    found = new RegExp(source, flags);
    compiled.set(key, found);
  }

  found.lastIndex = 0;
  return found;
}

/** Every match of `expression` in `text`, as .NET's Regex.Matches gives them: left to right, never overlapping. */
function matches(expression: RegExp, text: string): RegExpExecArray[] {
  const found: RegExpExecArray[] = [];
  expression.lastIndex = 0;
  for (let match = expression.exec(text); match !== null; match = expression.exec(text)) {
    found.push(match);
    if (match[0].length === 0) {
      expression.lastIndex += 1;
    }
  }

  return found;
}

/**
 * PRV-03, PRV-04 and PRV-05: finds sensitive text, most specific detector first. A workspace's pattern that could take
 * too long (see {@link isSafePattern}) or is not a JavaScript regular expression is skipped here; the server still
 * applies it to screenshots and step text.
 */
export function findSensitive(text: string | undefined | null, options: DetectionOptions = DEFAULT_DETECTION): TextMatch[] {
  if (!text) {
    return [];
  }

  const found: TextMatch[] = [];
  const add = (candidates: Iterable<TextMatch>): void => {
    for (const candidate of candidates) {
      const end = candidate.start + candidate.length;
      if (!found.some((f) => f.start < end && candidate.start < f.start + f.length)) {
        found.push(candidate);
      }
    }
  };
  const of = (expression: RegExp, kind: DetectedKind, keep: (value: string) => boolean = () => true, detail?: string): TextMatch[] =>
    matches(expression, text)
      .filter((m) => m[0].length > 0 && keep(m[0]))
      .map((m) => ({ start: m.index, length: m[0].length, kind, ...(detail === undefined ? {} : { detail }) }));

  if (options.apiKeys) {
    add(of(regex(KNOWN_KEY), 'apiKey'));
    add(of(regex(TOKEN_CANDIDATE), 'apiKey', looksRandom));
  }

  if (options.emails) {
    add(of(regex(EMAIL), 'email'));
  }

  if (options.ibans) {
    add(of(regex(IBAN), 'iban', isIban));
  }

  if (options.cardNumbers) {
    add(of(regex(CARD), 'cardNumber', (value) => luhn(digits(value))));
  }

  const formats = new Set(options.nationalIdFormats.map((name) => name.toLowerCase()));
  for (const format of NATIONAL_ID_FORMATS.filter((f) => formats.has(f.name))) {
    add(of(regex(format.pattern), 'nationalId', format.isValid, format.name));
  }

  for (const custom of options.patterns) {
    const expression = compileCustomPattern(custom.pattern);
    if (expression) {
      add(of(expression, 'custom', () => true, custom.id));
    }
  }

  if (options.phones) {
    add(of(regex(PHONE), 'phone', isPhone));
  }

  return found.sort((a, b) => a.start - b.start);
}

/** PRV-06: the text with every match replaced by {@link MASK}. */
export function maskSensitive(text: string, options: DetectionOptions = DEFAULT_DETECTION): string {
  const found = findSensitive(text, options);
  if (found.length === 0) {
    return text;
  }

  let masked = '';
  let position = 0;
  for (const match of found) {
    masked += text.slice(position, match.start) + MASK;
    position = match.start + match.length;
  }

  return masked + text.slice(position);
}

/**
 * PRV-05: a workspace's pattern as a JavaScript regular expression, matched without regard to case as on the server;
 * undefined when it is not one JavaScript knows, or could take too long ({@link isSafePattern}).
 */
export function compileCustomPattern(pattern: string): RegExp | undefined {
  if (!pattern.trim() || pattern.length > 500 || !isSafePattern(pattern)) {
    return undefined;
  }

  for (const flags of ['giu', 'gi']) {
    try {
      return regex(pattern, flags);
    } catch {
      // .NET allows escapes that Unicode mode does not; try again without it.
    }
  }

  return undefined;
}

/**
 * Whether a pattern is safe to run in a web page, which a regular expression that never finishes would freeze: no
 * repeat of something that itself repeats, such as `(a+)+` or `(\d*)*`. The server runs every pattern with a time
 * limit; JavaScript has none, so patterns like these are left to the server.
 */
export function isSafePattern(pattern: string): boolean {
  // For each group still open: whether something inside it repeats. `inner` is the group being read.
  const open: boolean[] = [];
  let inner = false;
  // Whether the atom just read (a group) has a repeat inside it, so repeating it again could take exponential time.
  let atomRepeats = false;
  for (let i = 0; i < pattern.length; i++) {
    const c = pattern[i]!;
    if (c === '\\') {
      i += 1;
      atomRepeats = false;
    } else if (c === '[') {
      // A character class: skip to its end.
      for (i += 1; i < pattern.length && pattern[i] !== ']'; i++) {
        if (pattern[i] === '\\') {
          i += 1;
        }
      }

      atomRepeats = false;
    } else if (c === '(') {
      open.push(inner);
      inner = false;
      atomRepeats = false;
    } else if (c === ')') {
      atomRepeats = inner;
      inner = (open.pop() ?? false) || inner;
    } else if (c === '*' || c === '+' || (c === '{' && repeatsMany(pattern, i))) {
      if (atomRepeats) {
        return false;
      }

      inner = true;
      atomRepeats = false;
      if (c === '{') {
        i = pattern.indexOf('}', i);
      }
    } else if (c === '{' && /^\{\d+(,\d*)?\}/.test(pattern.slice(i))) {
      // A small, fixed number of repeats: the atom before it is what any later repeat applies to.
      i = pattern.indexOf('}', i);
    } else {
      atomRepeats = false;
    }
  }

  return true;
}

/** `{n,}` and `{n,m}` with m of 10 or more repeat many times; `{n}` and smaller ranges a few times. */
function repeatsMany(pattern: string, at: number): boolean {
  const match = /^\{(\d+),(\d*)\}/.exec(pattern.slice(at));
  return match !== null && (match[2] === '' || Number(match[2]) >= 10);
}

/** Eight to fifteen digits, grouped as phone numbers are, and not a date, an IP address or a version number. */
function isPhone(value: string): boolean {
  const trimmed = value.trim();
  const international = trimmed.startsWith('+') || trimmed.startsWith('00');
  const formatted = /[ \-.()]/.test(trimmed);
  const all = digits(value);
  if (!(international || formatted) || all.length < 8 || all.length > (international ? 15 : 12) || new Set(all).size <= 2
    || DATE.test(trimmed) || IP_ADDRESS.test(trimmed)) {
    return false;
  }

  // Dots separate phone numbers only in groups of two to four digits (01.23.45.67.89, 555.123.4567).
  const dotted = trimmed.split('.');
  return dotted.length === 1 || dotted.every((group) => {
    const length = digits(group).length;
    return (length >= 2 && length <= 4) || (group.trim().startsWith('+') && length <= 4);
  });
}

/**
 * A long run of letters and digits, mixed, with high entropy (over 3.5 bits a character), that is not a GUID or a plain
 * word: how secrets without a known prefix look on a screen.
 */
export function looksRandom(value: string): boolean {
  if (value.length < 24 || GUID.test(value) || !/[0-9]/.test(value) || !/[A-Za-z]/.test(value)) {
    return false;
  }

  if (!/[A-Z]/.test(value) && !/[+/_-]/.test(value) && value.length < 32) {
    // Lower case and digits only is a hex hash or an ID at most once it is long; still a secret when long enough.
    return false;
  }

  const counts = new Map<string, number>();
  for (const c of value) {
    counts.set(c, (counts.get(c) ?? 0) + 1);
  }

  let entropy = 0;
  for (const count of counts.values()) {
    const p = count / value.length;
    entropy -= p * Math.log2(p);
  }

  return entropy >= 3.5;
}

/** The Luhn check of card numbers (and Canadian SINs). */
export function luhn(value: string): boolean {
  if (!/^\d+$/.test(value) || new Set(value).size === 1) {
    return false;
  }

  let sum = 0;
  for (let i = 0; i < value.length; i++) {
    let digit = value.charCodeAt(value.length - 1 - i) - 48;
    if (i % 2 === 1) {
      digit *= 2;
      if (digit > 9) {
        digit -= 9;
      }
    }

    sum += digit;
  }

  return sum % 10 === 0;
}

/** ISO 13616: 15 to 34 letters and digits, the country's letters first, and mod 97 equal to 1. */
export function isIban(value: string): boolean {
  const iban = value.replace(/ /g, '').toUpperCase();
  if (iban.length < 15 || iban.length > 34 || !/^[A-Z]{2}\d{2}/.test(iban)) {
    return false;
  }

  const rearranged = iban.slice(4) + iban.slice(0, 4);
  let remainder = 0;
  for (const c of rearranged) {
    let numeric: string;
    if (c >= '0' && c <= '9') {
      numeric = c;
    } else if (c >= 'A' && c <= 'Z') {
      numeric = String(c.charCodeAt(0) - 55);
    } else {
      return false;
    }

    for (const digit of numeric) {
      remainder = (remainder * 10 + (digit.charCodeAt(0) - 48)) % 97;
    }
  }

  return remainder === 1;
}

/** Weighted digit sum modulo `modulus` equal to `remainder`. */
function weightedSum(value: string, weights: number[], modulus: number, remainder = 0): boolean {
  if (value.length !== weights.length || !/^\d+$/.test(value)) {
    return false;
  }

  let sum = 0;
  for (let i = 0; i < value.length; i++) {
    sum += (value.charCodeAt(i) - 48) * weights[i]!;
  }

  return ((sum % modulus) + modulus) % modulus === remainder;
}

function isSpanishDni(value: string): boolean {
  const text = value.replace(/[ -]/g, '').toUpperCase();
  let number = text.slice(0, -1);
  if (number.length === 8 && 'XYZ'.includes(number[0]!)) {
    number = String(number.charCodeAt(0) - 88) + number.slice(1);
  }

  return number.length === 8 && /^\d{8}$/.test(number) && 'TRWAGMYFPDXBNJZSQVHLCKE'[Number(number) % 23] === text.at(-1);
}

function digits(value: string): string {
  return value.replace(/[^0-9]/g, '');
}
