// @vitest-environment node
import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { ApiError, UploadAborted } from '../../src/background/api';
import { RecordingStore, type LocalRecording } from '../../src/background/db';
import { uploadRecording, type UploadOptions } from '../../src/background/uploader';
import type { CapturedEvent, RecordedEvent, RecordedEventV2 } from '../../src/shared/protocol';
import { FakeServer } from '../fake-server';

let store: RecordingStore;
let server: FakeServer;
let sleeps: number[];
let name = 0;
let ids = 0;

const options = (extra: Partial<UploadOptions> = {}): UploadOptions => ({
  sleep: async (ms: number) => void sleeps.push(ms),
  pollIntervalMs: 10,
  generationTimeoutMs: 60_000,
  newId: () => `id-${++ids}`,
  ...extra,
});

function event(type: CapturedEvent['type'], label: string): CapturedEvent {
  return { type, timestamp: '2026-12-06T10:00:00Z', devicePixelRatio: 1, url: 'https://app.example.com/', target: { tag: 'button', label } };
}

/** A recording with an event per sequence; sequences missing from the list were deleted while recording (CAP-17). */
async function recorded(sequences: number[], extra: { types?: Record<number, CapturedEvent['type']>; images?: Record<number, Blob>; withoutIds?: boolean } = {}): Promise<LocalRecording> {
  const recording: LocalRecording = { id: 'local-1', origin: 'https://nabu.example.com', workspaceId: 'w1', tabIds: [1], phase: 'queued', startedAt: '2026-12-06T10:00:00Z', nextSequence: Math.max(...sequences) + 1, steps: sequences.length, uploaded: 0 };
  await store.save(recording);
  for (const sequence of sequences) {
    await store.addEvent({
      recordingId: recording.id,
      sequence,
      ...(extra.withoutIds ? {} : { id: `step-${sequence}` }),
      event: event(extra.types?.[sequence] ?? 'click', `Button ${sequence}`),
      image: extra.images?.[sequence] ?? new Blob([new Uint8Array([sequence])], { type: 'image/png' }),
    });
  }

  return recording;
}

function bytes(count: number): Blob {
  return new Blob([Uint8Array.from({ length: count }, (_, i) => i % 251)], { type: 'image/png' });
}

beforeEach(async () => {
  store = await RecordingStore.open(indexedDB, `uploader-${++name}`);
  server = new FakeServer();
  sleeps = [];
  ids = 0;
});

afterEach(() => store.close());

group('recording API v1.1 (ADR 0045, NFR-07)', () => {
  it('sends each step under the id it got when captured, in the order captured, and completes with those ids', async () => {
    // Step 2 was deleted while recording: the order keeps its gap.
    const recording = await recorded([1, 3, 4]);
    const result = await uploadRecording(recording, store, server.api(), options());

    expect(result).toEqual({ kind: 'guide', editorUrl: 'https://nabu.example.com/guides/server-1/edit' });
    const steps = server.ordered('server-1');
    expect(steps.map((s) => (s.event as RecordedEventV2).order)).toEqual([1, 3, 4]);
    expect(steps[1]!.event).toMatchObject({ version: 2, order: 3, target: { label: 'Button 3' } });
    expect('sequence' in steps[1]!.event).toBe(false);
    expect([...server.recordings.get('server-1')!.steps.keys()]).toEqual(['step-1', 'step-3', 'step-4']);
    expect(server.recordings.get('server-1')).toMatchObject({ workspaceId: 'w1', clientId: 'id-1' });
    expect(server.calls).toContain('completeSteps');
    expect(await store.current()).toMatchObject({ phase: 'generating', uploaded: 3, serverId: 'server-1', api: '1.1' });
  });

  it('gives steps of an older recording their ids before sending anything, so a retry sends the same ones', async () => {
    const recording = await recorded([1, 2], { withoutIds: true });
    server.failures['putStep'] = [new ApiError(400, 'refused')];
    await expect(uploadRecording(recording, store, server.api(), options())).rejects.toThrow('refused');
    const stored = (await store.events('local-1')).map((e) => e.id);
    expect(stored).toEqual(['id-1', 'id-2']);

    await uploadRecording((await store.current())!, store, server.api(), options());
    expect([...server.recordings.get('server-1')!.steps.keys()]).toEqual(stored);
  });

  it('sends large screenshots in chunks and small ones whole', async () => {
    const recording = await recorded([1, 2], { images: { 1: bytes(2500), 2: bytes(400) } });
    await uploadRecording(recording, store, server.api(), options({ chunkThreshold: 1000, chunkSize: 1000 }));

    expect(server.chunks).toEqual([['step-1', 0, 1000], ['step-1', 1000, 1000], ['step-1', 2000, 500]]);
    const [first, second] = server.ordered('server-1');
    expect(new Uint8Array(await first!.image!.arrayBuffer())).toEqual(new Uint8Array(await bytes(2500).arrayBuffer()));
    expect(second!.image!.size).toBe(400);
    expect(first!.imageBytes).toBe(2500);
  });

  it('resumes a screenshot from where the server says it got to', async () => {
    const recording = await recorded([1], { images: { 1: bytes(3000) } });
    // The second chunk reached the server, but its answer was lost three times: the attempt fails.
    const original = server.putImageChunk.bind(server);
    let calls = 0;
    server.putImageChunk = async (...args) => {
      const answer = await original(...args);
      if (++calls >= 2 && calls <= 4) {
        throw new ApiError(0, 'offline');
      }

      return answer;
    };
    await expect(uploadRecording(recording, store, server.api(), options({ chunkThreshold: 1000, chunkSize: 1000 }))).rejects.toMatchObject({ status: 0 });
    expect(await store.current()).toMatchObject({ uploaded: 0, imageOffset: 1000, imageTotal: 3000 });

    // The next attempt sends the step again with the same size; the server says it has 2000 bytes, so only the last
    // chunk goes up.
    server.putImageChunk = original;
    const result = await uploadRecording((await store.current())!, store, server.api(), options({ chunkThreshold: 1000, chunkSize: 1000 }));
    expect(result.kind).toBe('guide');
    expect(server.chunks).toEqual([['step-1', 0, 1000], ['step-1', 1000, 1000], ['step-1', 2000, 1000]]);
    expect(server.ordered('server-1')[0]!.image!.size).toBe(3000);
  });

  it('sends again the steps and screenshots the server says are missing', async () => {
    const recording = await recorded([1, 2, 3]);
    server.drop = new Set(['step-2']);
    const result = await uploadRecording(recording, store, server.api(), options());
    expect(result.kind).toBe('guide');
    expect(server.calls.filter((c) => c === 'completeSteps')).toHaveLength(2);
    expect(server.calls.filter((c) => c === 'putStep')).toHaveLength(4);
  });

  it('starts the recording again when the server no longer has it', async () => {
    const recording = await recorded([1, 2]);
    await uploadRecording(recording, store, server.api(), options());
    const local = (await store.current())!;
    // A day later, the server has deleted the upload it never saw completed; the local copy is still uploading.
    server.recordings.clear();
    await store.save({ ...local, phase: 'uploading', uploaded: 1 });

    const result = await uploadRecording((await store.current())!, store, server.api(), options());
    expect(result).toEqual({ kind: 'guide', editorUrl: 'https://nabu.example.com/guides/server-2/edit' });
    expect([...server.recordings.get('server-2')!.steps.keys()]).toEqual(['step-1', 'step-2']);
  });

  it('asks again with the same key when the answer to starting was lost', async () => {
    const recording = await recorded([1]);
    const original = server.startRecording.bind(server);
    let first = true;
    server.startRecording = async (...args) => {
      const answer = await original(...args);
      if (first) {
        first = false;
        throw new ApiError(0, 'offline');
      }

      return answer;
    };
    await uploadRecording(recording, store, server.api(), options());
    expect(server.recordings.size).toBe(1);
  });

  it('carries key presses, tab switches and screenshots taken on request', async () => {
    const recording = await recorded([1, 2, 3, 4], { types: { 2: 'keyPress', 3: 'switchTab', 4: 'screenshot' } });
    await uploadRecording(recording, store, server.api(), options());
    expect(server.ordered('server-1').map((s) => s.event.type)).toEqual(['click', 'keyPress', 'switchTab', 'screenshot']);
  });
});

group('v0.1 servers (CAP-08)', () => {
  beforeEach(() => {
    server.apiMinorVersion = 0;
  });

  it('uploads the steps numbered 1..n in order, without the kinds of step the server does not know', async () => {
    const recording = await recorded([1, 3, 4, 5], { types: { 4: 'keyPress', 5: 'switchTab' } });
    const result = await uploadRecording(recording, store, server.api(), options({ chunkThreshold: 0 }));

    expect(result).toEqual({ kind: 'guide', editorUrl: 'https://nabu.example.com/guides/server-1/edit' });
    const steps = server.recordings.get('server-1')!.steps;
    expect([...steps.keys()]).toEqual([1, 2]);
    expect(steps.get(2)!.event).toMatchObject({ version: 1, sequence: 2, target: { label: 'Button 3' } });
    expect(new Uint8Array(await steps.get(2)!.image!.arrayBuffer())).toEqual(new Uint8Array([3]));
    expect(server.chunks).toEqual([]);
    expect(server.recordings.get('server-1')!.clientId).toBeUndefined();
    expect(await store.current()).toMatchObject({ phase: 'generating', api: '1.0' });
  });

  it('refuses a recording of only steps the server does not know', async () => {
    const recording = await recorded([1], { types: { 1: 'screenshot' } });
    await expect(uploadRecording(recording, store, server.api(), options())).rejects.toMatchObject({ status: 400 });
  });

  it('resumes where an interrupted upload stopped', async () => {
    const recording = await recorded([1, 2, 3]);
    let count = 0;
    const original = server.uploadStep.bind(server);
    server.uploadStep = async (...args) => {
      if (++count === 2) {
        throw new ApiError(400, 'refused');
      }

      return original(...args);
    };
    await expect(uploadRecording(recording, store, server.api(), options())).rejects.toThrow('refused');
    expect(await store.current()).toMatchObject({ uploaded: 1, serverId: 'server-1' });

    server.uploadStep = original;
    const result = await uploadRecording((await store.current())!, store, server.api(), options());
    expect(result.kind).toBe('guide');
    expect(server.calls.filter((c) => c === 'startRecording')).toHaveLength(1);
    expect(server.calls.filter((c) => c === 'uploadStep')).toHaveLength(3);
    expect([...server.recordings.get('server-1')!.steps.keys()]).toEqual([1, 2, 3]);
  });

  it('sends again the steps the server says are missing', async () => {
    const recording = await recorded([1, 2, 3]);
    server.drop = new Set([2]);
    const result = await uploadRecording(recording, store, server.api(), options());
    expect(result.kind).toBe('guide');
    expect(server.calls.filter((c) => c === 'complete')).toHaveLength(2);
    expect(([...server.recordings.get('server-1')!.steps.values()].map((s) => (s.event as RecordedEvent).sequence)).sort()).toEqual([1, 2, 3]);
  });

  it('keeps uploading the old way a recording an earlier version started', async () => {
    // Uploaded in part by the previous version of the extension, which did not know about API versions.
    const recording = await recorded([1, 2]);
    await server.startRecording('https://nabu.example.com', 'w1');
    await server.uploadStep('https://nabu.example.com', 'server-1', { ...event('click', 'Button 1'), version: 1, sequence: 1 }, undefined);
    await store.save({ ...recording, phase: 'uploading', serverId: 'server-1', uploaded: 1 });
    server.apiMinorVersion = 1;

    await uploadRecording((await store.current())!, store, server.api(), options());
    expect([...server.recordings.get('server-1')!.steps.keys()]).toEqual([1, 2]);
    expect(server.calls.filter((c) => c === 'uploadStep')).toHaveLength(2);
    expect(server.calls).toContain('complete');
    expect(server.calls).not.toContain('putStep');
  });
});

group('failures (CAP-09, NFR-06)', () => {
  it('retries transient failures with back-off, as long as the server asks when it says so', async () => {
    const recording = await recorded([1]);
    server.failures['putStep'] = [new ApiError(503, 'busy'), new ApiError(429, 'slow down', {}, 7000)];
    const result = await uploadRecording(recording, store, server.api(), options());
    expect(result.kind).toBe('guide');
    expect(sleeps.slice(0, 2)).toEqual([1000, 7000]);
  });

  it('gives up after three attempts', async () => {
    const recording = await recorded([1]);
    server.failures['startRecording'] = [new ApiError(503, 'a'), new ApiError(503, 'b'), new ApiError(503, 'c')];
    await expect(uploadRecording(recording, store, server.api(), options())).rejects.toMatchObject({ status: 503 });
  });

  it('stops when the recording is discarded, and saves nothing more', async () => {
    const recording = await recorded([1, 2, 3]);
    const controller = new AbortController();
    const original = server.putStep.bind(server);
    server.putStep = async (...args) => {
      const answer = await original(...args);
      controller.abort();
      return answer;
    };

    await expect(uploadRecording(recording, store, server.api(), options({ signal: controller.signal }))).rejects.toBeInstanceOf(UploadAborted);
    expect(server.calls.filter((c) => c === 'putStep')).toHaveLength(1);
    expect((await store.current())!.uploaded).toBe(0);
  });

  it('reports why the server could not make a guide', async () => {
    const recording = await recorded([1]);
    server.generationFailure = 'No steps were recorded.';
    expect(await uploadRecording(recording, store, server.api(), options())).toEqual({ kind: 'failed', reason: 'No steps were recorded.' });
  });

  it('polls until the guide is ready', async () => {
    const recording = await recorded([1]);
    server.pollsUntilReady = 3;
    const result = await uploadRecording(recording, store, server.api(), options());
    expect(result.kind).toBe('guide');
    expect(server.calls.filter((c) => c === 'getRecording')).toHaveLength(3);
  });
});
