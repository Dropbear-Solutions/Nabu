// @vitest-environment node
// The service worker has no DOM: test it with the platform fetch, FormData and Blob.
import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { RecordingStore, type LocalRecording } from '../../src/background/db';

let store: RecordingStore;
let name = 0;

function recording(id: string, startedAt = '2026-12-06T10:00:00.000Z'): LocalRecording {
  return { id, origin: 'https://nabu.example.com', workspaceId: 'w1', tabIds: [1], phase: 'recording', startedAt, nextSequence: 1, steps: 0, uploaded: 0 };
}

beforeEach(async () => {
  store = await RecordingStore.open(indexedDB, `nabu-test-${++name}`);
});

afterEach(() => store.close());

group('RecordingStore', () => {
  it('keeps the recording and its events, screenshots included, in order', async () => {
    await store.save(recording('r1'));
    const image = new Blob([new Uint8Array([137, 80, 78, 71])], { type: 'image/png' });
    for (const sequence of [2, 1, 10]) {
      await store.addEvent({ recordingId: 'r1', sequence, event: { type: 'click', timestamp: '2026-12-06T10:00:00Z', devicePixelRatio: 1 }, ...(sequence === 1 ? { image } : {}) });
    }

    expect((await store.current())?.id).toBe('r1');
    const events = await store.events('r1');
    expect(events.map((e) => e.sequence)).toEqual([1, 2, 10]);
    const stored = events[0]!.image!;
    expect(stored.size).toBe(4);
    expect(new Uint8Array(await stored.arrayBuffer())).toEqual(new Uint8Array([137, 80, 78, 71]));
  });

  it('deletes the last event only', async () => {
    await store.save(recording('r1'));
    await store.addEvent({ recordingId: 'r1', sequence: 1, event: { type: 'click', timestamp: 't', devicePixelRatio: 1 } });
    await store.addEvent({ recordingId: 'r1', sequence: 2, event: { type: 'input', timestamp: 't', devicePixelRatio: 1 } });
    expect((await store.deleteLast('r1'))?.sequence).toBe(2);
    expect((await store.events('r1')).map((e) => e.sequence)).toEqual([1]);
    expect(await store.deleteLast('other')).toBeUndefined();
  });

  it('keeps recordings apart and deletes one with its events', async () => {
    await store.save(recording('r1', '2026-12-06T10:00:00.000Z'));
    await store.save(recording('r2', '2026-12-06T11:00:00.000Z'));
    await store.addEvent({ recordingId: 'r1', sequence: 1, event: { type: 'click', timestamp: 't', devicePixelRatio: 1 } });
    await store.addEvent({ recordingId: 'r2', sequence: 1, event: { type: 'click', timestamp: 't', devicePixelRatio: 1 } });
    expect((await store.current())?.id).toBe('r1');
    await store.delete('r1');
    expect((await store.current())?.id).toBe('r2');
    expect(await store.events('r1')).toEqual([]);
    expect(await store.events('r2')).toHaveLength(1);
  });

  it('keeps several recordings: the one being made apart from those waiting to upload (CAP-09)', async () => {
    await store.save({ ...recording('r1', '2026-12-06T10:00:00.000Z'), phase: 'failed' });
    await store.save({ ...recording('r2', '2026-12-06T11:00:00.000Z'), phase: 'queued' });
    await store.save({ ...recording('r3', '2026-12-06T12:00:00.000Z'), phase: 'paused' });

    expect((await store.active())?.id).toBe('r3');
    expect((await store.waiting()).map((r) => r.id)).toEqual(['r1', 'r2']);
    expect((await store.get('r2'))?.phase).toBe('queued');
    expect(await store.get('nope')).toBeUndefined();
  });

  it('keeps the id each event got when it was captured, and gives one to events from before (ADR 0045)', async () => {
    await store.save(recording('r1'));
    await store.addEvent({ recordingId: 'r1', sequence: 1, id: 'captured-1', event: { type: 'click', timestamp: 't', devicePixelRatio: 1 } });
    await store.addEvent({ recordingId: 'r1', sequence: 2, event: { type: 'click', timestamp: 't', devicePixelRatio: 1 }, image: new Blob([new Uint8Array([7])], { type: 'image/png' }) });

    let n = 0;
    const events = await store.ensureIds('r1', () => `new-${++n}`);
    expect(events.map((e) => e.id)).toEqual(['captured-1', 'new-1']);

    // Stored: asking again gives the same ids, and the screenshot is still there.
    const again = await store.ensureIds('r1', () => 'never');
    expect(again.map((e) => e.id)).toEqual(['captured-1', 'new-1']);
    expect(new Uint8Array(await again[1]!.image!.arrayBuffer())).toEqual(new Uint8Array([7]));
  });

  it('survives reopening (a service worker restart)', async () => {
    await store.save({ ...recording('r1'), phase: 'uploading', uploaded: 3, serverId: 's1' });
    store.close();
    store = await RecordingStore.open(indexedDB, `nabu-test-${name}`);
    expect(await store.current()).toMatchObject({ id: 'r1', phase: 'uploading', uploaded: 3, serverId: 's1' });
  });
});
