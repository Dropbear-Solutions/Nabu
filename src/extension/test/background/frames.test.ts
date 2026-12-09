// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import { composeMeasurements, frameReach, moveOut, placeEvent, recordableFrames, type FrameInfo } from '../../src/background/frames';
import type { CapturedEvent, MeasureReply } from '../../src/shared/protocol';

/**
 * CAP-14 (ADR 0046): events and blurs from frames, placed in the top page so highlights and blurs land where the frame
 * is drawn in a screenshot of the whole tab. CAP-16: frames Nabu may not record are blurred whole.
 */
const top = { width: 1280, height: 800 };

function click(box = { x: 10, y: 20, width: 80, height: 30 }): CapturedEvent {
  return {
    type: 'click',
    timestamp: '2026-12-07T10:00:00.000Z',
    url: 'https://pay.example/form',
    title: 'Payment form',
    viewport: { width: 400, height: 300 },
    devicePixelRatio: 2,
    target: { tag: 'button', label: 'Pay', selector: '#pay', boundingBox: box },
  };
}

group('placeEvent (CAP-14)', () => {
  it('moves the box, joins the selectors and takes the top page, through nested frames', () => {
    const levels = [
      // The inner frame is drawn at 200 × 150 inside a frame whose viewport is 600 × 500 …
      { box: { x: 50, y: 40, width: 200, height: 150 }, parentViewport: { width: 600, height: 500 }, selector: '#inner' },
      // … which is drawn at 600 × 500 at (100, 200) of the page.
      { box: { x: 100, y: 200, width: 600, height: 500 }, parentViewport: top, selector: 'iframe[name="checkout"]' },
    ];
    const placed = placeEvent(click(), levels, { url: 'https://shop.example/checkout', title: 'Checkout' });
    expect(placed.target!.boundingBox).toEqual({ x: 155, y: 250, width: 40, height: 15 });
    expect(placed.target!.selector).toBe('iframe[name="checkout"] >>> #inner >>> #pay');
    expect(placed).toMatchObject({ url: 'https://shop.example/checkout', title: 'Checkout', viewport: top, devicePixelRatio: 2 });
    expect(placed.target!.label).toBe('Pay');
  });

  it('cuts the box to what the frame shows, and drops it when the frame shows none of it', () => {
    const level = { box: { x: 0, y: 0, width: 400, height: 300 }, parentViewport: top };
    expect(placeEvent(click({ x: 380, y: 280, width: 50, height: 50 }), [level], {}).target!.boundingBox).toEqual({ x: 380, y: 280, width: 20, height: 20 });
    expect(placeEvent(click({ x: 500, y: 20, width: 50, height: 50 }), [level], {}).target).not.toHaveProperty('boundingBox');
  });

  it('drops a selector when a frame element around it has none', () => {
    const placed = placeEvent(click(), [{ box: { x: 0, y: 0, width: 400, height: 300 }, parentViewport: top }], {});
    expect(placed.target).not.toHaveProperty('selector');
  });

  it('scales a box from a frame drawn smaller than its own viewport', () => {
    expect(moveOut({ x: 100, y: 100, width: 40, height: 20 }, { x: 10, y: 10, width: 200, height: 150 }, { width: 400, height: 300 }))
      .toEqual({ x: 60, y: 60, width: 20, height: 10 });
  });
});

group('recordableFrames (CAP-14, CAP-16)', () => {
  const frames: FrameInfo[] = [
    { frameId: 0, parentFrameId: -1, url: 'https://shop.example/checkout' },
    { frameId: 1, parentFrameId: 0, url: 'https://pay.example/form' },
    { frameId: 2, parentFrameId: 0, url: 'https://online.bank.example/confirm' },
    { frameId: 3, parentFrameId: 2, url: 'https://pay.example/inside-the-bank' },
    { frameId: 4, parentFrameId: 1, url: 'about:blank' },
    { frameId: 5, parentFrameId: 2, url: 'about:srcdoc' },
    { frameId: 6, parentFrameId: 0, url: 'chrome-extension://abcdef/menu.html' },
  ];

  it('records frames of allowed sites inside allowed frames; a blank frame goes with the page around it', () => {
    expect([...recordableFrames(frames, { blocked: ['*.bank.example'], allowed: [] })].sort()).toEqual([0, 1, 4]);
  });

  it('records nothing when the page itself may not be recorded', () => {
    expect(recordableFrames(frames, { blocked: ['shop.example'], allowed: [] }).size).toBe(0);
  });
});

group('composeMeasurements (PRV-04, PRV-05, CAP-14, CAP-16)', () => {
  const frames: FrameInfo[] = [
    { frameId: 0, parentFrameId: -1, url: 'https://shop.example/' },
    { frameId: 1, parentFrameId: 0, url: 'https://pay.example/' },
    { frameId: 2, parentFrameId: 0, url: 'https://online.bank.example/' },
  ];
  const recorded = new Set([0, 1]);
  const reply = (rects: MeasureReply['rects'], extra: Partial<MeasureReply> = {}): MeasureReply => ({ rects, frames: [], viewport: top, complete: true, ...extra });

  it('puts every frame’s blurs in the top page, and blurs a frame Nabu may not record whole', () => {
    const replies = new Map<number, MeasureReply>([
      [0, reply([{ x: 5, y: 5, width: 50, height: 10 }], { frames: [{ frameId: 1, box: { x: 100, y: 100, width: 400, height: 300 } }, { frameId: 2, box: { x: 600, y: 100, width: 300, height: 200 } }] })],
      [1, reply([{ x: 10, y: 10, width: 100, height: 20 }], { viewport: { width: 400, height: 300 } })],
    ]);
    const measured = composeMeasurements(frames, recorded, replies, false)!;
    expect(measured.viewport).toEqual(top);
    expect(measured.rects).toEqual([
      { x: 110, y: 110, width: 100, height: 20 },
      { x: 600, y: 100, width: 300, height: 200 },
      { x: 5, y: 5, width: 50, height: 10 },
    ]);
  });

  it('in strict mode blurs whole a frame that could not be checked, or the page when it could not be read all through', () => {
    const replies = new Map<number, MeasureReply>([
      [0, reply([], { frames: [{ frameId: 1, box: { x: 100, y: 100, width: 400, height: 300 } }, { frameId: 2, box: { x: 600, y: 100, width: 300, height: 200 } }] })],
    ]);
    expect(composeMeasurements(frames, recorded, replies, true)!.rects).toContainEqual({ x: 100, y: 100, width: 400, height: 300 });
    expect(composeMeasurements(frames, recorded, replies, false)!.rects).not.toContainEqual({ x: 100, y: 100, width: 400, height: 300 });

    replies.set(0, reply([], { complete: false }));
    expect(composeMeasurements(frames, recorded, replies, true)!.rects).toContainEqual({ x: 0, y: 0, width: 1280, height: 800 });
  });

  it('blurs a frame element whose frame is not known in strict mode, or when something to blur could not be placed', () => {
    const unknown = { frameId: -1, box: { x: 700, y: 400, width: 200, height: 100 } };
    const replies = new Map<number, MeasureReply>([
      [0, reply([], { frames: [{ frameId: 1, box: { x: 100, y: 100, width: 400, height: 300 } }, unknown] })],
      [1, reply([], { viewport: { width: 400, height: 300 } })],
    ]);
    const onlyRecorded = frames.slice(0, 2);
    expect(composeMeasurements(onlyRecorded, recorded, replies, true)!.rects).toContainEqual(unknown.box);
    expect(composeMeasurements(onlyRecorded, recorded, replies, false)!.rects).toEqual([]);

    // The blocked frame is not one the page could name: the unknown frame element is blurred in its place.
    expect(composeMeasurements(frames, recorded, replies, false)!.rects).toEqual([unknown.box]);
  });

  it('says nothing can be known when the page itself did not answer', () => {
    expect(composeMeasurements(frames, recorded, new Map(), true)).toBeUndefined();
  });
});

group('frameReach (CAP-14, CAP-16, ADR 0076)', () => {
  const frames: FrameInfo[] = [
    { frameId: 0, parentFrameId: -1, url: 'https://app.example.com/checkout' },
    { frameId: 3, parentFrameId: 0, url: 'https://pay.example/form?step=1' },
    { frameId: 4, parentFrameId: 0, url: 'https://ads.bank.example/' },
    { frameId: 5, parentFrameId: 0, url: 'chrome-extension://abc/page.html' },
  ];
  const rules = { blocked: ['*.bank.example'], allowed: [] };
  const answering = (ids: number[]) => async (frameId: number) => ids.includes(frameId);

  it('finds a recorded frame by its id or its address, and one whose recorder does not answer is not reached', async () => {
    expect(await frameReach(frames, 0, { frameId: 3 }, rules, answering([3]))).toBe('recorded');
    expect(await frameReach(frames, 0, { url: 'https://pay.example/form?step=1' }, rules, answering([3]))).toBe('recorded');
    expect(await frameReach(frames, 0, { frameId: 3 }, rules, answering([]))).toBe('unreached');
  });

  it('leaves out a frame of a site never recorded, and calls a browser or extension page not reached', async () => {
    expect(await frameReach(frames, 0, { frameId: 4 }, rules, answering([4]))).toBe('blocked');
    expect(await frameReach(frames, 0, { url: 'https://ads.bank.example/' }, rules, answering([]))).toBe('blocked');
    expect(await frameReach(frames, 0, { frameId: 5 }, rules, answering([5]))).toBe('unreached');
    expect(await frameReach(frames, 0, { url: 'https://elsewhere.example/' }, rules, answering([3]))).toBe('unreached');
  });
});
