import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { parseAst } from 'vite';
import { describe as group, expect, it } from 'vitest';

/**
 * L10N-01 (ADR 0049), as the server's ScriptTextTests does for its scripts: the extension writes no English of its own
 * where a person sees it. Its text is in public/_locales/en/messages.json, through t('key') (words now) or msg('key')
 * (words in the page that shows them). A string literal, or a template with words in it, is a finding where it would
 * be shown:
 *
 * - the text of the overlay's element() and button() helpers (and the popup's button());
 * - textContent, innerText, title, placeholder, alt, label and the ARIA properties that are text, when assigned;
 * - setAttribute() of title, placeholder, alt and aria-label (and of any other aria-* attribute, unless it is a token
 *   such as "assertive");
 * - confirm(), alert(), prompt() and the pages' showError() and message();
 * - the message of an error: new Error(), new RecorderError() and every other error class, and super() in one (a
 *   lower-case token such as CaptureSkipped's reason is not text).
 *
 * The pages' HTML names its text with data-i18n attributes (see localise).
 */

const root = join(__dirname, '..', '..');

/** Errors that never reach a person: a step kept without a screenshot, an upload the person stopped, a page's own mistake. */
const DEVELOPER_ONLY = new Set([
  'The page did not answer.',
  'The page did not hide the recording indicator.',
  'The screenshot could not be blurred.',
  'The upload was stopped.',
  'IndexedDB could not be opened.',
  'IndexedDB transaction failed.',
  'IndexedDB transaction was aborted.',
  'Missing element #${…}',
]);

/** Properties whose value a person reads. */
const TEXT_PROPERTIES = new Set(['textContent', 'innerText', 'title', 'placeholder', 'alt', 'label', 'ariaLabel', 'ariaDescription', 'ariaRoleDescription', 'ariaValueText', 'ariaPlaceholder']);

/** Attributes whose value a person reads; other aria-* attributes take tokens. */
const TEXT_ATTRIBUTES = new Set(['title', 'placeholder', 'alt', 'aria-label', 'aria-description', 'aria-roledescription', 'aria-valuetext', 'aria-placeholder']);

/** Functions whose first argument a person reads. */
const SHOWN = new Set(['confirm', 'alert', 'prompt', 'showError', 'message']);

interface Node {
  type: string;
  start: number;
  end: number;
  [key: string]: unknown;
}

function isNode(value: unknown): value is Node {
  return typeof value === 'object' && value !== null && typeof (value as Node).type === 'string';
}

function children(node: Node): Node[] {
  return Object.values(node).flatMap((value) => (Array.isArray(value) ? value.filter(isNode) : isNode(value) ? [value] : []));
}

function walk(node: Node, visit: (node: Node, ancestors: Node[]) => void, ancestors: Node[] = []): void {
  visit(node, ancestors);
  for (const child of children(node)) {
    walk(child, visit, [...ancestors, node]);
  }
}

/** The name a call or `new` is made with: `element` for both `element(…)` and `this.element(…)`. */
function calleeName(callee: unknown): string | undefined {
  if (!isNode(callee)) {
    return undefined;
  }

  if (callee.type === 'Identifier') {
    return callee['name'] as string;
  }

  if (callee.type === 'MemberExpression' && !callee['computed']) {
    return calleeName(callee['property']);
  }

  return ['TSNonNullExpression', 'ParenthesizedExpression'].includes(callee.type) ? calleeName(callee['expression']) : undefined;
}

/**
 * The texts an expression shows as it is written: its string literals and templates (with `${…}` for what is filled
 * in), through conditions, `??`, `||` and `+`. Not what a call returns, such as t('key').
 */
function texts(node: unknown): string[] {
  if (!isNode(node)) {
    return [];
  }

  switch (node.type) {
    case 'Literal':
      return typeof node['value'] === 'string' ? [node['value']] : [];
    case 'TemplateLiteral':
      return [(node['quasis'] as { value: { cooked: string | null; raw: string } }[]).map((q) => q.value.cooked ?? q.value.raw).join('${…}')];
    case 'ConditionalExpression':
      return [...texts(node['consequent']), ...texts(node['alternate'])];
    case 'LogicalExpression':
    case 'BinaryExpression':
      return [...texts(node['left']), ...texts(node['right'])];
    case 'ParenthesizedExpression':
    case 'TSAsExpression':
    case 'TSSatisfiesExpression':
    case 'TSNonNullExpression':
      return texts(node['expression']);
    default:
      return [];
  }
}

/** Words of any kind: in a place a person reads, every one of them is text. */
const anyWords = (text: string): boolean => /\p{L}/u.test(text.replaceAll('${…}', ' '));

/** Reads as text rather than a token: a capitalised word, or two words or more ("not-showing" and "assertive" are tokens). */
const readsAsText = (text: string): boolean => {
  const filled = text.replaceAll('${…}', '0');
  return /^\s*\p{Lu}\p{Ll}/u.test(filled) || /[\p{L}\p{N}]\S*\s+\S*\p{L}{2}/u.test(filled);
};

/** The names of the error classes in these sources, and of those they extend. */
function errorClasses(programs: Node[]): Set<string> {
  const parents = new Map<string, string>();
  for (const program of programs) {
    walk(program, (node) => {
      if ((node.type === 'ClassDeclaration' || node.type === 'ClassExpression') && isNode(node['id'])) {
        const parent = calleeName(node['superClass']);
        if (parent) {
          parents.set(node['id']['name'] as string, parent);
        }
      }
    });
  }

  const isError = (name: string, seen = new Set<string>()): boolean =>
    /Error$/.test(name) || (!seen.has(name) && parents.has(name) && isError(parents.get(name)!, seen.add(name)));
  return new Set([...parents.keys(), 'Error'].filter((name) => isError(name)));
}

/** Text a person would see in this source, with its line. */
function untranslatedText(source: string, file = 'source.ts', errors?: Set<string>): { line: number; text: string }[] {
  const program = parseAst(source, { lang: 'ts' }, file) as unknown as Node;
  const errorNames = errors ?? errorClasses([program]);
  const findings: { line: number; text: string }[] = [];
  const check = (node: unknown, isText: (text: string) => boolean): void => {
    for (const text of texts(node)) {
      if (isText(text) && !DEVELOPER_ONLY.has(text)) {
        findings.push({ line: source.slice(0, (node as Node).start).split('\n').length, text });
      }
    }
  };
  const argument = (node: Node, index: number): unknown => (node['arguments'] as unknown[])[index];

  walk(program, (node, ancestors) => {
    if (node.type === 'AssignmentExpression' && isNode(node['left']) && node['left'].type === 'MemberExpression' && !node['left']['computed']) {
      // A <style> element's text is its style sheet, which nobody reads (the overlay's and the banner's are named style).
      const isStyleSheet = calleeName(node['left']['object']) === 'style';
      if (TEXT_PROPERTIES.has(calleeName(node['left']) ?? '') && !isStyleSheet) {
        check(node['right'], anyWords);
      }
    }

    if (node.type === 'CallExpression') {
      const name = calleeName(node['callee']);
      if (name === 'element') {
        check(argument(node, 2), anyWords);
      } else if (name === 'button') {
        check(argument(node, 0), anyWords);
      } else if (name !== undefined && SHOWN.has(name)) {
        check(argument(node, 0), anyWords);
      } else if (name === 'setAttribute') {
        const attribute = texts(argument(node, 0))[0] ?? '';
        if (TEXT_ATTRIBUTES.has(attribute)) {
          check(argument(node, 1), anyWords);
        } else if (attribute.startsWith('aria-')) {
          check(argument(node, 1), readsAsText);
        }
      } else if (isNode(node['callee']) && node['callee'].type === 'Super') {
        const owner = ancestors.findLast((a) => a.type === 'ClassDeclaration' || a.type === 'ClassExpression');
        if (owner && isNode(owner['id']) && errorNames.has(owner['id']['name'] as string)) {
          for (const value of node['arguments'] as unknown[]) {
            check(value, readsAsText);
          }
        }
      }
    }

    if (node.type === 'NewExpression' && errorNames.has(calleeName(node['callee']) ?? '')) {
      for (const value of node['arguments'] as unknown[]) {
        check(value, readsAsText);
      }
    }
  });
  return findings;
}

function files(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    return statSync(path).isDirectory() ? files(path) : [path];
  }).sort();
}

group('text a person sees (L10N-01)', () => {
  it('is never English written into the extension’s code', () => {
    const sources = files(join(root, 'src')).filter((path) => path.endsWith('.ts') && !path.endsWith('.d.ts'));
    const programs = sources.map((path) => parseAst(readFileSync(path, 'utf8'), { lang: 'ts' }, path) as unknown as Node);
    const errors = errorClasses(programs);
    const findings = sources.flatMap((path) =>
      untranslatedText(readFileSync(path, 'utf8'), path, errors).map((f) => `${relative(root, path)}:${f.line}: ${f.text}`));
    expect(findings, 'text a person sees goes through t(\'key\') or msg(\'key\') and messages.json (ADR 0049)').toEqual([]);
  });

  it('is found in every place the code shows it', () => {
    const source = `
      class SomeError extends Error {}
      class WorseError extends SomeError { constructor() { super('It broke.'); } }
      class Skipped extends Error { constructor(readonly reason: string) { super(reason); } }
      box.append(this.element('span', 'hint', 'Press Esc to cancel.'), this.element('span', 'steps', \`\${n} steps\`));
      const toggle = this.button(paused ? 'Resume' : t('pause'), 'resume', 'toggle');
      stop.title = 'Stop and upload';
      label.textContent = count === 1 ? '1 step' : t('manySteps', count);
      indicator.setAttribute('aria-label', 'Nabu is recording');
      indicator.setAttribute('aria-live', 'assertive');
      indicator.setAttribute('aria-roledescription', 'pill');
      if (!confirm('Discard it?')) { showError(message ?? 'Something went wrong.'); }
      throw new SomeError(msg('errorNotRecording'));
      throw new WorseError();
      throw new Skipped('not-showing');
      reject(new Error(\`The server answered HTTP \${status}.\`));
      // element.textContent = 'Not code';
      element('message').textContent = t('copied');
      style.textContent = \`:host { font-family: "Segoe UI", sans-serif; }\`;
      item.className = 'list-group-item px-2 py-2';
      throw new Error('The upload was stopped.');
    `;
    expect(untranslatedText(source).map((f) => f.text)).toEqual([
      'It broke.',
      'Press Esc to cancel.',
      '${…} steps',
      'Resume',
      'Stop and upload',
      '1 step',
      'Nabu is recording',
      'pill',
      'Discard it?',
      'Something went wrong.',
      'The server answered HTTP ${…}.',
    ]);
  });
});

group('the pages’ HTML (L10N-01)', () => {
  const pages = files(join(root, 'src')).filter((path) => path.endsWith('.html'));

  it.each(pages.map((path) => [relative(root, path), path]))('%s names its text with data-i18n', (_name, path) => {
    // Without its style sheets and scripts, which the test's DOM would try to load.
    const html = readFileSync(path, 'utf8').replace(/<link\b[^>]*>|<script\b[^>]*><\/script>/g, '');
    const document = new DOMParser().parseFromString(html, 'text/html');
    const findings: string[] = [];
    const walker = document.createTreeWalker(document.documentElement, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const text = node.textContent!.trim();
      const parent = node.parentElement!;
      // The product's name, and an example address, are the same in every language.
      if (/\p{L}/u.test(text) && !parent.hasAttribute('data-i18n') && text !== 'Nabu' && !/^https:\/\/\S+$/.test(text)) {
        findings.push(`<${parent.localName}>${text}`);
      }
    }

    for (const element of Array.from(document.querySelectorAll('[title], [placeholder], [alt], [aria-label]'))) {
      for (const attribute of ['title', 'placeholder', 'alt', 'aria-label']) {
        const value = element.getAttribute(attribute) ?? '';
        if (/\p{L}/u.test(value) && !element.hasAttribute(`data-i18n-${attribute}`) && !/^https:\/\/\S+$/.test(value)) {
          findings.push(`${attribute}="${value}"`);
        }
      }
    }

    expect(findings).toEqual([]);
  });
});
