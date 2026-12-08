import { afterEach, beforeEach, describe as group, expect, it, vi } from 'vitest';
import { MAX_TEXT, PADDING, measure } from '../../src/content/measure';
import { DEFAULT_DETECTION } from '../../src/shared/detectors';
import type { CssRect, MeasureMessage } from '../../src/shared/protocol';

/**
 * PRV-04, PRV-05 and CAP-14 (ADR 0047): what a frame says must be blurred before a screenshot, and where its frames
 * are. happy-dom lays nothing out, so each element's box comes from its data-rect attribute ("x,y,width,height"), and a
 * piece of text is drawn 10 pixels a character from the left of its element's box.
 */
const CHAR = 10;

function rectOf(element: Element | null): DOMRect {
  const [x, y, width, height] = (element?.getAttribute('data-rect') ?? '0,0,0,0').split(',').map(Number) as [number, number, number, number];
  return new DOMRect(x, y, width, height);
}

beforeEach(() => {
  document.body.innerHTML = '';
  vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
    return rectOf(this);
  });
  vi.spyOn(Range.prototype, 'getClientRects').mockImplementation(function (this: Range) {
    // The text from the start to the end of the range, drawn from the left of the start's element.
    const box = rectOf(this.startContainer.parentElement?.closest('[data-rect]') ?? null);
    const before = textBefore(this.startContainer, this.startOffset);
    const length = this.toString().length;
    const rects = [new DOMRect(box.x + before * CHAR, box.y, length * CHAR, box.height)];
    return Object.assign(rects, { item: (i: number) => rects[i] ?? null }) as unknown as DOMRectList;
  });
});

afterEach(() => vi.restoreAllMocks());

/** Characters of text in the element with data-rect before this point. */
function textBefore(node: Node, offset: number): number {
  const box = node.parentElement?.closest('[data-rect]');
  if (!box) {
    return offset;
  }

  const walker = document.createTreeWalker(box, 4);
  let count = 0;
  for (let text = walker.nextNode(); text; text = walker.nextNode()) {
    if (text === node) {
      return count + offset;
    }

    count += text.nodeValue?.length ?? 0;
  }

  return count;
}

const frameIds = new Map<Element, number>();
const options = { frameIdOf: (element: Element) => frameIds.get(element) };

function request(extra: Partial<MeasureMessage> = {}): MeasureMessage {
  return { kind: 'nabu/measure', selectors: [], ...extra };
}

function padded(x: number, y: number, width: number, height: number): CssRect {
  return { x: x - PADDING, y: y - PADDING, width: width + 2 * PADDING, height: height + 2 * PADDING };
}

group('selector rules (PRV-05)', () => {
  it('blurs every element a rule names, in the page and in open shadow roots, always', () => {
    document.body.innerHTML = '<p id="account" data-rect="10,20,200,30">NL91 ABNA 0417 1643 00</p><p data-rect="10,60,200,30">Fine</p><div id="host"></div>';
    const root = document.getElementById('host')!.attachShadow({ mode: 'open' });
    root.innerHTML = '<span class="account" data-rect="10,100,120,20">secret</span>';
    const reply = measure(window, request({ selectors: ['#account', '.account'] }), options);
    expect(reply.rects).toEqual([padded(10, 20, 200, 30), padded(10, 100, 120, 20)]);
    expect(reply.complete).toBe(true);
  });

  it('leaves out what is not on screen, and a selector the browser does not understand', () => {
    document.body.innerHTML = '<p class="x" data-rect="10,5000,200,30">far below</p><p class="x" data-rect="0,0,0,0">hidden</p>';
    expect(measure(window, request({ selectors: ['.x', '::nope('] }), options).rects).toEqual([]);
  });
});

group('strict mode (PRV-04)', () => {
  const strict = request({ strict: DEFAULT_DETECTION });

  it('blurs only the sensitive part of a piece of text', () => {
    document.body.innerHTML = '<p data-rect="0,0,600,20">Mail anna@example.com today</p>';
    const reply = measure(window, strict, options);
    expect(reply.rects).toEqual([padded(5 * CHAR, 0, 16 * CHAR, 20)]);
  });

  it('finds a value split over several spans, as it reads on screen', () => {
    document.body.innerHTML = '<p data-rect="0,40,600,20">Card <span>4111</span> <span>1111</span> <b>1111 1111</b></p>';
    const reply = measure(window, strict, options);
    expect(reply.rects).toEqual([padded(5 * CHAR, 40, 19 * CHAR, 20)]);
  });

  it('looks into open shadow roots and blurs every kind the detectors find', () => {
    document.body.innerHTML = '<div id="host"></div><p data-rect="0,0,800,20">IBAN GB82 WEST 1234 5698 7654 32, call +44 20 7946 0958</p>';
    const root = document.getElementById('host')!.attachShadow({ mode: 'open' });
    root.innerHTML = '<p data-rect="0,100,400,20">key AKIAIOSFODNN7EXAMPLE</p>';
    const reply = measure(window, strict, options);
    expect(reply.rects).toHaveLength(3);
    expect(reply.rects).toContainEqual(padded(4 * CHAR, 100, 20 * CHAR, 20));
  });

  it('blurs fields that show sensitive text, and every field that holds a secret, without reading it', () => {
    document.body.innerHTML = `
      <input id="email" data-rect="0,0,200,30" value="anna@example.com">
      <input id="name" data-rect="0,40,200,30" value="Anna">
      <input id="hint" data-rect="0,80,200,30" placeholder="4111 1111 1111 1111">
      <textarea id="notes" data-rect="0,120,200,60">Call +1 (555) 123-4567</textarea>
      <select id="card" data-rect="0,200,200,30"><option>None</option><option selected>4111 1111 1111 1111</option></select>
      <input id="password" type="password" data-rect="0,240,200,30">`;
    const password = document.getElementById('password') as HTMLInputElement;
    let reads = 0;
    Object.defineProperty(password, 'value', { get: () => (reads += 1, 'secret'), configurable: true });
    const reply = measure(window, strict, options);
    expect(reply.rects).toEqual([0, 80, 120, 200, 240].map((y) => padded(0, y, 200, y === 120 ? 60 : 30)));
    expect(reads).toBe(0);
  });

  it('says a frame with more text than it reads was not checked all through', () => {
    document.body.innerHTML = `<p data-rect="0,0,100,20">${'a'.repeat(MAX_TEXT + 1)}</p>`;
    expect(measure(window, strict, options).complete).toBe(false);
  });

  it('measures nothing of the text outside strict mode', () => {
    document.body.innerHTML = '<p data-rect="0,0,600,20">Mail anna@example.com today</p>';
    expect(measure(window, request(), options).rects).toEqual([]);
  });
});

group('frames (CAP-14)', () => {
  it('says where each frame is, inside its border and padding, with its selector', () => {
    document.body.innerHTML = '<iframe srcdoc="<p></p>" id="pay" data-rect="100,200,320,240" style="border: 10px solid; padding: 5px"></iframe><iframe srcdoc="<p></p>" id="ad" data-rect="0,0,10,10"></iframe><div id="host"></div>';
    const root = document.getElementById('host')!.attachShadow({ mode: 'open' });
    root.innerHTML = '<iframe srcdoc="<p></p>" id="inner" data-rect="0,500,100,100"></iframe>';
    const pay = document.getElementById('pay')!;
    Object.defineProperties(pay, {
      offsetWidth: { value: 320 },
      clientLeft: { value: 10 },
      clientTop: { value: 10 },
      clientWidth: { value: 310 },
      clientHeight: { value: 230 },
    });
    frameIds.set(pay, 7);
    frameIds.set(root.querySelector('#inner')!, 9);

    const reply = measure(window, request({ framesOnly: true }), options);
    expect(reply.rects).toEqual([]);
    expect(reply.viewport).toEqual({ width: window.innerWidth, height: window.innerHeight });
    expect(reply.frames).toEqual([
      { frameId: 7, box: { x: 115, y: 215, width: 300, height: 220 }, selector: '#pay' },
      // A frame that has not said who it is yet.
      { frameId: -1, box: { x: 0, y: 0, width: 10, height: 10 }, selector: '#ad' },
      { frameId: 9, box: { x: 0, y: 500, width: 100, height: 100 }, selector: '#host >>> #inner' },
    ]);
  });
});
