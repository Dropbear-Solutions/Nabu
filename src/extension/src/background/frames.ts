import type { CapturedEvent, CssRect, FrameBox, MeasureReply, Viewport } from '../shared/protocol';
import { isRecordable, isWebPage, type SiteRules } from '../shared/sites';

/**
 * CAP-14 (ADR 0046): frames. The recorder runs in every frame of a recorded tab that shows a page Nabu may record, and
 * each frame reports in its own coordinates. Highlights and blurs are drawn on a screenshot of the whole tab, so a
 * frame's boxes are moved into the top page's coordinates through the boxes of the frame elements around it, which the
 * recorder in each parent frame measures.
 */

/** A frame of a tab, as the browser lists it (chrome.webNavigation.getAllFrames). */
export interface FrameInfo {
  frameId: number;
  parentFrameId: number;
  url: string;
}

/** One level of nesting: where the frame element is in its parent's viewport, and how big the parent's viewport is. */
export interface FrameLevel {
  box: CssRect;
  parentViewport: Viewport;
  /** The frame element's selector in its parent, when the parent could give one. */
  selector?: string;
}

/** Joins the selectors of an element in a shadow root or a frame, outermost first (ADR 0046). */
export const SELECTOR_JOIN = ' >>> ';

/**
 * CAP-14: an event from a frame, as if it happened in the top page: its box moved (and scaled, for a frame drawn at
 * another size) through every frame element around it and cut to what of it the frames show, its selector prefixed
 * with the frame elements' selectors, and the top page's address, title and viewport, because a guide is about the
 * page the person sees. `levels` go from the innermost frame outwards.
 */
export function placeEvent(event: CapturedEvent, levels: FrameLevel[], top: { url?: string; title?: string }): CapturedEvent {
  let viewport = event.viewport;
  let box = event.target?.boundingBox;
  for (const level of levels) {
    if (box) {
      box = moveOut(box, level.box, viewport);
    }

    viewport = level.parentViewport;
  }

  const placed: CapturedEvent = { ...event, ...(viewport ? { viewport } : {}) };
  if (top.url !== undefined) {
    placed.url = top.url;
  }

  if (top.title !== undefined) {
    placed.title = top.title;
  }

  if (event.target) {
    const target = { ...event.target };
    if (box) {
      target.boundingBox = box;
    } else {
      delete target.boundingBox;
    }

    const selectors = levels.map((level) => level.selector).reverse();
    if (target.selector && selectors.every((s) => s !== undefined)) {
      const joined = [...selectors, target.selector].join(SELECTOR_JOIN);
      if (joined.length <= 1000) {
        target.selector = joined;
      } else {
        delete target.selector;
      }
    } else {
      delete target.selector;
    }

    placed.target = target;
  }

  return placed;
}

/** A box in a frame's viewport, in its parent's: scaled to the frame element's size, moved to it and cut to it. */
export function moveOut(box: CssRect, frame: CssRect, frameViewport: Viewport | undefined): CssRect | undefined {
  const scaleX = frameViewport && frameViewport.width > 0 ? frame.width / frameViewport.width : 1;
  const scaleY = frameViewport && frameViewport.height > 0 ? frame.height / frameViewport.height : 1;
  const moved = { x: frame.x + box.x * scaleX, y: frame.y + box.y * scaleY, width: box.width * scaleX, height: box.height * scaleY };
  return intersect(moved, frame);
}

export function intersect(a: CssRect, b: CssRect): CssRect | undefined {
  const x = Math.max(a.x, b.x);
  const y = Math.max(a.y, b.y);
  const right = Math.min(a.x + a.width, b.x + b.width);
  const bottom = Math.min(a.y + a.height, b.y + b.height);
  return right > x && bottom > y ? round({ x, y, width: right - x, height: bottom - y }) : undefined;
}

function round(rect: CssRect): CssRect {
  const r = (value: number): number => Math.round(value * 10) / 10;
  return { x: r(rect.x), y: r(rect.y), width: r(rect.width), height: r(rect.height) };
}

/**
 * CAP-14 and CAP-16: the frames of a tab the recorder may run in: those showing a page Nabu may record, inside frames
 * that all do too (a frame of an allowed site inside a blocked one is not recorded). A frame without an address of its
 * own (about:blank, about:srcdoc) belongs to the page around it.
 */
export function recordableFrames(frames: FrameInfo[], rules: SiteRules): Set<number> {
  const byId = new Map(frames.map((frame) => [frame.frameId, frame]));
  const decided = new Map<number, boolean>();
  const decide = (frame: FrameInfo, depth = 0): boolean => {
    const known = decided.get(frame.frameId);
    if (known !== undefined) {
      return known;
    }

    const parent = frame.parentFrameId >= 0 ? byId.get(frame.parentFrameId) : undefined;
    let allowed: boolean;
    if (depth > 20) {
      allowed = false;
    } else if (/^about:(blank|srcdoc)/i.test(frame.url)) {
      allowed = parent !== undefined && decide(parent, depth + 1);
    } else {
      allowed = isRecordable(frame.url, rules) && (frame.frameId === 0 || (parent !== undefined && decide(parent, depth + 1)));
    }

    decided.set(frame.frameId, allowed);
    return allowed;
  };

  return new Set(frames.filter((frame) => decide(frame)).map((frame) => frame.frameId));
}

/** CAP-14 (ADR 0076): what became of a frame the focus went into. */
export type FrameReach = 'recorded' | 'blocked' | 'unreached';

/**
 * CAP-14 (ADR 0076): the focus went from one frame of a tab (`parentFrameId`) into a frame element there. Which frame
 * it shows is the id the recorder knew for the element (Firefox always knows it; in Chrome, only a frame the recorder
 * runs in says it), else the child frame at the element's address, else the only child frame. A frame of a site the
 * rules do not allow, or inside one, is `'blocked'` (CAP-16); one the rules allow whose recorder answers is
 * `'recorded'`; anything else, `'unreached'`: the recorder could not get into it.
 */
export async function frameReach(
  frames: FrameInfo[],
  parentFrameId: number,
  entered: { frameId?: number; url?: string },
  rules: SiteRules,
  answers: (frameId: number) => Promise<boolean>,
): Promise<FrameReach> {
  const children = frames.filter((frame) => frame.parentFrameId === parentFrameId);
  const frame = children.find((child) => child.frameId === entered.frameId)
    ?? children.find((child) => entered.url !== undefined && sameAddress(child.url, entered.url))
    ?? (children.length === 1 ? children[0] : undefined);
  const url = frame?.url || entered.url;
  if (isWebPage(url) && !isRecordable(url, rules)) {
    return 'blocked';
  }

  const parent = frames.find((f) => f.frameId === parentFrameId);
  if (parent && !recordableFrames(frames, rules).has(parent.frameId)) {
    return 'blocked';
  }

  if (frame && recordableFrames(frames, rules).has(frame.frameId) && (await answers(frame.frameId).catch(() => false))) {
    return 'recorded';
  }

  return 'unreached';
}

function sameAddress(a: string, b: string): boolean {
  try {
    const x = new URL(a);
    const y = new URL(b);
    return x.origin === y.origin && x.pathname === y.pathname && x.search === y.search;
  } catch {
    return a === b;
  }
}

/** What to blur in a screenshot of a whole tab, in the top page's coordinates (PRV-04, PRV-05, CAP-14, CAP-16). */
export interface TabMeasurement {
  rects: CssRect[];
  viewport: Viewport;
}

/**
 * PRV-04, PRV-05, CAP-14 and CAP-16: puts together what every frame of a tab measured, in the top page's
 * coordinates: each recorded frame's own boxes to blur, moved out through the frame elements around it; every frame
 * Nabu may not record (a blocked site, another extension, a browser page) blurred whole; and in strict mode a recorded
 * frame that could not be checked (its recorder did not answer, or did not finish) blurred whole too. Undefined when
 * the top page did not answer, so nothing can be said about what the screenshot would show.
 */
export function composeMeasurements(frames: FrameInfo[], recorded: Set<number>, replies: Map<number, MeasureReply>, strict: boolean): TabMeasurement | undefined {
  const top = replies.get(0);
  if (!top) {
    return undefined;
  }

  const byId = new Map(frames.map((frame) => [frame.frameId, frame]));
  /** Each frame's place in the top page: the frame elements around it, innermost first. Null when it cannot be placed. */
  const levelsOf = (frameId: number): FrameLevel[] | null => {
    const levels: FrameLevel[] = [];
    let current = byId.get(frameId);
    for (let depth = 0; current && current.frameId !== 0; depth++) {
      const parent = replies.get(current.parentFrameId);
      const element = parent?.frames.find((f: FrameBox) => f.frameId === current!.frameId);
      if (!parent || !element || depth > 20) {
        return null;
      }

      levels.push({ box: element.box, parentViewport: parent.viewport });
      current = byId.get(current.parentFrameId);
    }

    return current ? levels : null;
  };
  /** A box in a frame's viewport, in the top page's; undefined when it is not on screen or the frame cannot be placed. */
  const toTop = (frameId: number, box: CssRect, viewport: Viewport): CssRect | undefined => {
    const levels = levelsOf(frameId);
    if (levels === null) {
      return undefined;
    }

    let moved: CssRect | undefined = box;
    let inner = viewport;
    for (const level of levels) {
      moved = moved ? moveOut(moved, level.box, inner) : undefined;
      inner = level.parentViewport;
    }

    return moved;
  };
  /** A whole frame's box in the top page, from its parent's measurement. */
  const wholeFrame = (frame: FrameInfo): CssRect | undefined => {
    const parent = replies.get(frame.parentFrameId);
    const element = parent?.frames.find((f) => f.frameId === frame.frameId);
    return parent && element ? toTop(frame.parentFrameId, element.box, parent.viewport) : undefined;
  };

  const rects: CssRect[] = [];
  const add = (rect: CssRect | undefined): void => {
    const visible = rect && intersect(rect, { x: 0, y: 0, width: top.viewport.width, height: top.viewport.height });
    if (visible) {
      rects.push(visible);
    }
  };

  // Something had to be blurred in a frame that could not be placed: the frame elements whose frame is not known are.
  let unplaced = false;
  for (const frame of frames) {
    if (frame.frameId === 0) {
      continue;
    }

    const reply = replies.get(frame.frameId);
    const unchecked = recorded.has(frame.frameId) && (!reply || !reply.complete);
    if (!recorded.has(frame.frameId) || (strict && unchecked)) {
      // A frame Nabu may not record is never in a screenshot; in strict mode, neither is one it could not check.
      const whole = wholeFrame(frame);
      unplaced ||= whole === undefined;
      add(whole);
    } else if (reply) {
      for (const rect of reply.rects) {
        const moved = toTop(frame.frameId, rect, reply.viewport);
        unplaced ||= moved === undefined && levelsOf(frame.frameId) === null;
        add(moved);
      }
    }
  }

  // A frame element whose frame did not say who it is: in strict mode its content is not known to be safe.
  if (strict || unplaced) {
    for (const [frameId, reply] of replies) {
      for (const element of reply.frames.filter((f) => f.frameId < 0)) {
        add(toTop(frameId, element.box, reply.viewport));
      }
    }
  }

  if (strict && !top.complete) {
    add({ x: 0, y: 0, width: top.viewport.width, height: top.viewport.height });
  }

  for (const rect of top.rects) {
    add(rect);
  }

  return { rects, viewport: top.viewport };
}
