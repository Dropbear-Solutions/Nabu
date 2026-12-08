import type { CssRect, Viewport } from '../shared/protocol';

/**
 * PRV-04 and PRV-05 (ADR 0047): blurs drawn on the person's computer, over the captured image, before it is kept or
 * uploaded, so the pixels under them never leave the device. The same "destroy, don't soften" blur as the server's
 * (ADR 0011): each region is reduced to coarse block averages (12 to 48 pixels a block), quantised and jittered with
 * noise, and only then smoothed, so no pixel of the original survives and nothing stable is left to match text against.
 */

/** A rectangle in image pixels. */
export interface PixelRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

const MIN_BLOCK = 12;
const MAX_BLOCK = 48;
const QUANTUM = 16;
const NOISE = 6;

/** Boxes in CSS pixels of the viewport, in pixels of an image of it, grown to whole pixels and kept inside the image. */
export function toPixels(rects: CssRect[], viewport: Viewport, width: number, height: number): PixelRect[] {
  const scaleX = viewport.width > 0 ? width / viewport.width : 1;
  const scaleY = viewport.height > 0 ? height / viewport.height : scaleX;
  const pixels: PixelRect[] = [];
  for (const rect of rects) {
    const left = Math.max(0, Math.floor(rect.x * scaleX));
    const top = Math.max(0, Math.floor(rect.y * scaleY));
    const right = Math.min(width, Math.ceil((rect.x + rect.width) * scaleX));
    const bottom = Math.min(height, Math.ceil((rect.y + rect.height) * scaleY));
    if (right > left && bottom > top) {
      pixels.push({ x: left, y: top, width: right - left, height: bottom - top });
    }
  }

  return pixels;
}

/** The block size for a region: half its smaller side, from 12 to 48 pixels. */
export function blockSize(region: PixelRect): number {
  return Math.min(MAX_BLOCK, Math.max(MIN_BLOCK, Math.floor(Math.min(region.width, region.height) / 2)));
}

/**
 * The region of an RGBA image (`width` pixels a row) as block averages, quantised and jittered: `columns` × `rows`
 * RGBA pixels, one a block, fully opaque.
 */
export function blockAverages(data: Uint8ClampedArray, width: number, region: PixelRect, random: () => number = Math.random): { columns: number; rows: number; block: number; pixels: Uint8ClampedArray<ArrayBuffer> } {
  const block = blockSize(region);
  const columns = Math.ceil(region.width / block);
  const rows = Math.ceil(region.height / block);
  const pixels = new Uint8ClampedArray(new ArrayBuffer(columns * rows * 4));
  const scramble = (average: number): number => {
    const quantised = Math.floor(average / QUANTUM) * QUANTUM + QUANTUM / 2;
    return quantised + Math.round((random() * 2 - 1) * NOISE);
  };

  for (let row = 0; row < rows; row++) {
    for (let column = 0; column < columns; column++) {
      const top = region.y + row * block;
      const left = region.x + column * block;
      const bottom = Math.min(top + block, region.y + region.height);
      const right = Math.min(left + block, region.x + region.width);
      let r = 0;
      let g = 0;
      let b = 0;
      let count = 0;
      for (let y = top; y < bottom; y++) {
        for (let x = left, offset = (y * width + left) * 4; x < right; x++, offset += 4) {
          r += data[offset]!;
          g += data[offset + 1]!;
          b += data[offset + 2]!;
          count++;
        }
      }

      const index = (row * columns + column) * 4;
      pixels[index] = scramble(r / count);
      pixels[index + 1] = scramble(g / count);
      pixels[index + 2] = scramble(b / count);
      pixels[index + 3] = 255;
    }
  }

  return { columns, rows, block, pixels };
}

/**
 * Draws the blurs over a screenshot (a PNG data URL from captureVisibleTab) with an OffscreenCanvas, and returns the
 * new PNG as a data URL. The screenshot shows the viewport, so its size says how many image pixels make a CSS pixel.
 */
export async function redactScreenshot(dataUrl: string, rects: CssRect[], viewport: Viewport): Promise<string> {
  const bitmap = await createImageBitmap(await (await fetch(dataUrl)).blob());
  try {
    const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
    const context = canvas.getContext('2d');
    if (!context) {
      throw new Error('The screenshot could not be blurred.');
    }

    context.drawImage(bitmap, 0, 0);
    for (const region of toPixels(rects, viewport, bitmap.width, bitmap.height)) {
      const source = context.getImageData(region.x, region.y, region.width, region.height);
      const { columns, rows, block, pixels } = blockAverages(source.data, region.width, { x: 0, y: 0, width: region.width, height: region.height });
      const blocks = new OffscreenCanvas(columns, rows);
      blocks.getContext('2d')!.putImageData(new ImageData(pixels, columns, rows), 0, 0);
      context.save();
      context.beginPath();
      context.rect(region.x, region.y, region.width, region.height);
      context.clip();
      context.imageSmoothingEnabled = true;
      context.imageSmoothingQuality = 'high';
      context.drawImage(blocks, 0, 0, columns, rows, region.x, region.y, columns * block, rows * block);
      context.restore();
    }

    return await blobToDataUrl(await canvas.convertToBlob({ type: 'image/png' }));
  } finally {
    bitmap.close();
  }
}

async function blobToDataUrl(blob: Blob): Promise<string> {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }

  return `data:${blob.type || 'image/png'};base64,${btoa(binary)}`;
}
