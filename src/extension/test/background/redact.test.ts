// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import { blockAverages, blockSize, toPixels } from '../../src/background/redact';

/**
 * PRV-04 and PRV-05 (ADR 0047): the blur drawn on the person's computer is the server's "destroy, don't soften" blur:
 * coarse block averages, quantised and jittered, so no original pixel survives.
 */
group('toPixels', () => {
  it('turns CSS boxes into whole image pixels on a screen of twice the density, inside the image', () => {
    expect(toPixels([{ x: 10.2, y: 20.6, width: 50, height: 10 }, { x: -5, y: 790, width: 20, height: 40 }, { x: 2000, y: 0, width: 10, height: 10 }], { width: 1280, height: 800 }, 2560, 1600))
      .toEqual([{ x: 20, y: 41, width: 101, height: 21 }, { x: 0, y: 1580, width: 30, height: 20 }]);
  });
});

group('blockAverages', () => {
  it('uses blocks of half the smaller side, from 12 to 48 pixels', () => {
    expect(blockSize({ x: 0, y: 0, width: 400, height: 10 })).toBe(12);
    expect(blockSize({ x: 0, y: 0, width: 400, height: 60 })).toBe(30);
    expect(blockSize({ x: 0, y: 0, width: 400, height: 400 })).toBe(48);
  });

  it('keeps no pixel of the original: each block is its quantised average with noise', () => {
    // Black text on white: a 24 × 24 region with a stripe of black in its first column of blocks.
    const width = 24;
    const data = new Uint8ClampedArray(width * 24 * 4).fill(255);
    for (let y = 0; y < 24; y++) {
      for (let x = 0; x < 6; x++) {
        data.set([0, 0, 0, 255], (y * width + x) * 4);
      }
    }

    const { columns, rows, block, pixels } = blockAverages(data, width, { x: 0, y: 0, width: 24, height: 24 }, () => 0.5);
    expect([columns, rows, block]).toEqual([2, 2, 12]);
    // The left blocks average half black and half white (127.5), quantised to 112 + 8; white is quantised to 240 + 8.
    expect(Array.from(pixels.slice(0, 4))).toEqual([120, 120, 120, 255]);
    expect(Array.from(pixels.slice(4, 8))).toEqual([248, 248, 248, 255]);
    expect(Array.from(pixels).filter((_, i) => i % 4 !== 3).some((value) => value === 0 || value === 255)).toBe(false);
  });

  it('jitters the averages, so the same region does not blur the same way twice', () => {
    const data = new Uint8ClampedArray(48 * 48 * 4).fill(100);
    const low = blockAverages(data, 48, { x: 0, y: 0, width: 48, height: 48 }, () => 0).pixels[0];
    const high = blockAverages(data, 48, { x: 0, y: 0, width: 48, height: 48 }, () => 0.999).pixels[0];
    expect(low).not.toBe(high);
  });
});
