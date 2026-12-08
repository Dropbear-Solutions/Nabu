import { findSensitive, type DetectionOptions } from '../shared/detectors';
import type { CssRect, FrameBox, MeasureMessage, MeasureReply } from '../shared/protocol';
import { cssSelector, isSensitiveField } from './target';

/** Room left around what is blurred, in CSS pixels, so no edge of a letter stays readable. */
export const PADDING = 3;

/**
 * How much text strict mode reads in one frame before giving up; a frame it could not read all through is blurred
 * whole (see composeMeasurements in the service worker).
 */
export const MAX_TEXT = 4_000_000;

/** Text that is never drawn as text on the page. */
const NOT_SHOWN = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'TEXTAREA', 'OPTION', 'TITLE', 'HEAD']);

/** Elements whose text flows on with their neighbours' (a value split into spans still reads as one). */
const INLINE = new Set([
  'A', 'ABBR', 'B', 'BDI', 'BDO', 'CITE', 'CODE', 'DATA', 'DFN', 'EM', 'FONT', 'I', 'INS', 'DEL', 'KBD', 'LABEL', 'MARK',
  'Q', 'S', 'SAMP', 'SMALL', 'SPAN', 'STRONG', 'SUB', 'SUP', 'TIME', 'TT', 'U', 'VAR',
]);

/** Fields whose value is drawn as text. */
const TEXT_INPUTS = new Set(['', 'text', 'email', 'search', 'tel', 'url', 'number', 'date', 'datetime-local', 'month', 'time', 'week', 'button', 'submit', 'reset']);

export interface MeasureOptions {
  /** The frame id of a frame element (runtime.getFrameId, or the id its frame announced), or undefined when not known yet. */
  frameIdOf: (element: Element) => number | undefined;
  /** PRV-01: fields that hold a secret, as the recorder knows them (a "show password" field among them). */
  isSecret?: (element: Element) => boolean;
}

/**
 * PRV-04, PRV-05 and CAP-14 (ADR 0047): what of this frame must be blurred in a screenshot, in its viewport's
 * coordinates, and where the frames it embeds are. Everything a workspace's selector rule names is blurred, always; in
 * strict mode also every piece of text the detectors find sensitive (in text, in the values and placeholders of
 * fields, and in the chosen option of a list), and every field that holds a secret, whole and unread. Open shadow
 * roots are looked into (CAP-15).
 */
export function measure(window: Window, request: MeasureMessage, options: MeasureOptions): MeasureReply {
  const viewport = { width: window.innerWidth, height: window.innerHeight };
  const roots = [...openRoots(window.document)];
  const frames = frameBoxes(roots, options.frameIdOf);
  if (request.framesOnly) {
    return { rects: [], frames, viewport, complete: true };
  }

  const rects: CssRect[] = [];
  const add = (rect: DOMRect | CssRect): void => {
    const padded = { x: (rect as CssRect).x - PADDING, y: (rect as CssRect).y - PADDING, width: rect.width + 2 * PADDING, height: rect.height + 2 * PADDING };
    if (rect.width > 0 && rect.height > 0 && padded.x < viewport.width && padded.y < viewport.height && padded.x + padded.width > 0 && padded.y + padded.height > 0) {
      rects.push(round(padded));
    }
  };

  for (const root of roots) {
    for (const selector of request.selectors) {
      let matched: Element[] = [];
      try {
        matched = Array.from(root.querySelectorAll(selector));
      } catch {
        // A selector this browser does not understand names nothing.
      }

      for (const element of matched) {
        add(element.getBoundingClientRect());
      }
    }
  }

  let complete = true;
  if (request.strict) {
    const detection = request.strict;
    let budget = MAX_TEXT;
    for (const root of roots) {
      budget = sensitiveText(root, detection, add, budget);
      if (budget < 0) {
        complete = false;
        break;
      }

      sensitiveFields(root, detection, add, options.isSecret ?? ((element) => isSensitiveField(element)));
    }
  }

  return { rects, frames, viewport, complete };
}

/** The document and every open shadow root in it, however deep (CAP-15). Nabu's own overlay is in a closed one. */
export function* openRoots(root: Document | ShadowRoot): Generator<Document | ShadowRoot> {
  yield root;
  for (const element of Array.from(root.querySelectorAll('*'))) {
    if (element.shadowRoot) {
      yield* openRoots(element.shadowRoot);
    }
  }
}

/**
 * CAP-14: each frame element's frame id and content box (inside its border and padding), and its selector. A frame
 * element whose frame is not known yet (it has not said who it is) has the id -1: strict mode blurs it whole.
 */
function frameBoxes(roots: (Document | ShadowRoot)[], frameIdOf: (element: Element) => number | undefined): FrameBox[] {
  const boxes: FrameBox[] = [];
  for (const root of roots) {
    for (const element of Array.from(root.querySelectorAll('iframe, frame'))) {
      const known = frameIdOf(element);
      const frameId = known === undefined || known < 0 ? -1 : known;

      const rect = element.getBoundingClientRect();
      const html = element as HTMLElement;
      const style = element.ownerDocument.defaultView?.getComputedStyle(element);
      const px = (value: string | undefined): number => Number.parseFloat(value ?? '') || 0;
      // A frame element drawn at another size (a CSS transform) scales its content too.
      const scale = html.offsetWidth > 0 ? rect.width / html.offsetWidth : 1;
      const left = (html.clientLeft + px(style?.paddingLeft)) * scale;
      const top = (html.clientTop + px(style?.paddingTop)) * scale;
      const width = (html.clientWidth - px(style?.paddingLeft) - px(style?.paddingRight)) * scale;
      const height = (html.clientHeight - px(style?.paddingTop) - px(style?.paddingBottom)) * scale;
      const box = round({ x: rect.left + left, y: rect.top + top, width: width > 0 ? width : rect.width, height: height > 0 ? height : rect.height });
      const selector = cssSelector(element);
      boxes.push({ frameId, box, ...(selector ? { selector } : {}) });
    }
  }

  return boxes;
}

/**
 * PRV-04: the boxes of sensitive text in a document or shadow root. Text is read in blocks (the text of an element and
 * the inline elements in it), so a value split over several spans is still found; each match becomes the boxes of
 * the lines it is drawn on. Returns what is left of the budget of characters, below 0 when it ran out.
 */
function sensitiveText(root: Document | ShadowRoot, detection: DetectionOptions, add: (rect: DOMRect) => void, budget: number): number {
  const document = root instanceof ShadowRoot ? root.ownerDocument : root;
  const walker = document.createTreeWalker(root, 4 /* NodeFilter.SHOW_TEXT */, {
    // Spaces between elements are kept: they separate words, as on screen.
    acceptNode: (node) => (node.parentElement && !NOT_SHOWN.has(node.parentElement.tagName) && node.nodeValue ? 1 /* FILTER_ACCEPT */ : 3 /* FILTER_SKIP */),
  });

  let block: Element | null | undefined;
  let nodes: Text[] = [];
  const flush = (): void => {
    if (nodes.length > 0) {
      sensitiveIn(nodes, detection, add);
    }

    nodes = [];
  };

  for (let node = walker.nextNode() as Text | null; node; node = walker.nextNode() as Text | null) {
    budget -= node.data.length;
    if (budget < 0) {
      return budget;
    }

    const container = blockOf(node);
    if (container !== block) {
      flush();
      block = container;
    }

    nodes.push(node);
  }

  flush();
  return budget;
}

/** The element whose text a text node's flows on with: the nearest ancestor that is not inline. */
function blockOf(node: Text): Element | null {
  let element = node.parentElement;
  while (element && INLINE.has(element.tagName)) {
    element = element.parentElement;
  }

  return element;
}

/** The boxes of what the detectors find in a run of text nodes, read as one text. */
function sensitiveIn(nodes: Text[], detection: DetectionOptions, add: (rect: DOMRect) => void): void {
  const starts: number[] = [];
  let text = '';
  for (const node of nodes) {
    starts.push(text.length);
    text += node.data;
  }

  const found = findSensitive(text, detection);
  if (found.length === 0) {
    return;
  }

  const document = nodes[0]!.ownerDocument;
  const at = (offset: number, end: boolean): [Text, number] => {
    // The node the offset is in (the end of a match belongs to the node it ends in).
    let index = starts.length - 1;
    while (index > 0 && (end ? starts[index]! >= offset : starts[index]! > offset)) {
      index -= 1;
    }

    return [nodes[index]!, Math.min(offset - starts[index]!, nodes[index]!.data.length)];
  };

  for (const match of found) {
    const range = document.createRange();
    const [startNode, startOffset] = at(match.start, false);
    const [endNode, endOffset] = at(match.start + match.length, true);
    try {
      range.setStart(startNode, startOffset);
      range.setEnd(endNode, endOffset);
    } catch {
      continue;
    }

    for (const rect of Array.from(range.getClientRects())) {
      add(rect);
    }
  }
}

/**
 * PRV-04: fields drawn with sensitive text in them: a value, a placeholder, or a list's chosen option. A field that holds
 * a secret is blurred whole and never read (PRV-01).
 */
function sensitiveFields(root: Document | ShadowRoot, detection: DetectionOptions, add: (rect: DOMRect) => void, isSecret: (element: Element) => boolean): void {
  for (const field of Array.from(root.querySelectorAll('input, textarea, select'))) {
    if (isSecret(field)) {
      add(field.getBoundingClientRect());
      continue;
    }

    const shown: string[] = [];
    if (field instanceof HTMLInputElement) {
      if (!TEXT_INPUTS.has((field.getAttribute('type') ?? '').toLowerCase())) {
        continue;
      }

      shown.push(field.value || field.placeholder);
    } else if (field instanceof HTMLTextAreaElement) {
      shown.push(field.value || field.placeholder);
    } else if (field instanceof HTMLSelectElement) {
      const option = field.selectedOptions[0];
      shown.push(option ? option.label || option.textContent || '' : '');
    }

    if (shown.some((text) => findSensitive(text, detection).length > 0)) {
      add(field.getBoundingClientRect());
    }
  }
}

function round(rect: CssRect): CssRect {
  const r = (value: number): number => Math.round(value * 10) / 10;
  return { x: r(rect.x), y: r(rect.y), width: r(rect.width), height: r(rect.height) };
}
