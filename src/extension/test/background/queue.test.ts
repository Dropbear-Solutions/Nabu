// @vitest-environment node
import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { ApiError, NotSignedInError } from '../../src/background/api';
import { badgeFor } from '../../src/background/badge';
import { RecordingStore, type LocalRecording } from '../../src/background/db';
import { FIRST_DELAY_MS, MAX_DELAY_MS, UploadQueue, retryDelay } from '../../src/background/queue';
import { FakeServer } from '../fake-server';

const ORIGIN = 'https://nabu.example.com';
const START = Date.parse('2026-12-06T10:00:00Z');

let name = 0;

async function setup() {
  const store = await RecordingStore.open(indexedDB, `queue-${++name}`);
  const server = new FakeServer();
  let now = START;
  let online = true;
  const opened: [string, boolean][] = [];
  const wakes: (number | undefined)[] = [];
  let ids = 0;
  const queue = new UploadQueue(store, server.api(), {
    openTab: async (url, active) => void opened.push([url, active]),
    refreshBadge: async () => undefined,
    scheduleWake: async (at) => void wakes.push(at),
    online: () => online,
  }, { now: () => now, random: () => 0.5, sleep: async () => undefined, pollIntervalMs: 1, newId: () => `id-${++ids}` });

  /** A stopped recording of `steps` clicks, waiting to upload. */
  async function stopped(id: string, steps = 2, at = now): Promise<LocalRecording> {
    const recording: LocalRecording = {
      id, origin: ORIGIN, workspaceId: 'w1', tabIds: [1], phase: 'queued', startedAt: new Date(at).toISOString(), stoppedAt: new Date(at).toISOString(),
      nextSequence: steps + 1, steps, uploaded: 0, attempts: 0, nextAttemptAt: at, title: `Recording ${id}`,
    };
    await store.save(recording);
    for (let sequence = 1; sequence <= steps; sequence++) {
      await store.addEvent({ recordingId: id, sequence, id: `${id}-step-${sequence}`, event: { type: 'click', timestamp: new Date(at).toISOString(), devicePixelRatio: 1, target: { tag: 'button', label: `Step ${sequence}` } }, image: new Blob([new Uint8Array([sequence])], { type: 'image/png' }) });
    }

    return recording;
  }

  return {
    store, server, queue, opened, wakes, stopped,
    advance: (ms: number) => (now += ms),
    setOnline: (yes: boolean) => (online = yes),
    now: () => now,
  };
}

let t: Awaited<ReturnType<typeof setup>>;

beforeEach(async () => {
  t = await setup();
});

afterEach(() => t.store.close());

group('the upload queue (CAP-09, NFR-06)', () => {
  it('uploads every waiting recording, oldest first, and deletes each only when the server has its guide', async () => {
    await t.stopped('a', 2, START - 2000);
    await t.stopped('b', 1, START - 1000);
    await t.queue.kick();

    expect(await t.store.all()).toEqual([]);
    expect(t.opened).toEqual([[`${ORIGIN}/guides/server-1/edit`, true], [`${ORIGIN}/guides/server-2/edit`, true]]);
    expect(t.server.recordings.get('server-1')!.steps.size).toBe(2);
    expect(t.wakes.at(-1)).toBeUndefined();
  });

  it('opens a guide that finished long after the recording was stopped behind the current tab', async () => {
    await t.stopped('a', 1, START - 60 * 60_000);
    await t.queue.kick();
    expect(t.opened).toEqual([[`${ORIGIN}/guides/server-1/edit`, false]]);
  });

  it('does not open an editor address on another site', async () => {
    t.server.editorOrigin = 'https://evil.example';
    await t.stopped('a');
    await t.queue.kick();
    expect(t.opened).toEqual([]);
    expect(await t.store.all()).toEqual([]);
  });

  it('keeps a recording the network failed for, and retries it by itself with back-off', async () => {
    await t.stopped('a');
    t.server.failures['serverInfo'] = [new ApiError(0, 'offline'), new ApiError(0, 'offline'), new ApiError(0, 'offline')];
    await t.queue.kick();

    const waiting = (await t.store.get('a'))!;
    expect(waiting).toMatchObject({ phase: 'queued', attempts: 1, nextAttemptAt: START + FIRST_DELAY_MS, error: 'offline' });
    expect(t.wakes.at(-1)).toBe(START + FIRST_DELAY_MS);
    expect(await t.queue.statuses()).toEqual([expect.objectContaining({ id: 'a', phase: 'queued', nextAttemptAt: START + FIRST_DELAY_MS, error: 'offline', steps: 2, server: 'nabu.example.com', title: 'Recording a' })]);

    // Not due yet: the alarm fires early, nothing is attempted.
    t.advance(1000);
    await t.queue.kick();
    expect(t.server.calls.filter((c) => c === 'serverInfo')).toHaveLength(3);

    // Due: the alarm fires, and the upload goes through.
    t.advance(FIRST_DELAY_MS);
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
    expect(t.opened).toHaveLength(1);
  });

  it('waits longer after each failure, up to an hour', () => {
    expect([1, 2, 3, 4].map((n) => retryDelay(n, () => 0.5))).toEqual([30_000, 60_000, 120_000, 240_000]);
    expect(retryDelay(20, () => 0.5)).toBe(MAX_DELAY_MS);
    expect(retryDelay(1, () => 0)).toBe(24_000);
    expect(retryDelay(1, () => 1)).toBe(36_000);
  });

  it('waits at least as long as a busy server asks', async () => {
    await t.stopped('a');
    t.server.failures['putStep'] = [0, 1, 2].map(() => new ApiError(429, 'Too many requests', {}, 120_000));
    await t.queue.kick();
    expect((await t.store.get('a'))!.nextAttemptAt).toBe(START + 120_000);
  });

  it('does not try while the browser is offline, and tries at once when it is back', async () => {
    t.setOnline(false);
    await t.stopped('a');
    await t.queue.kick();
    expect(t.server.calls).toEqual([]);
    expect((await t.queue.statuses())[0]).toMatchObject({ phase: 'queued' });

    t.setOnline(true);
    await t.queue.online();
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
  });

  it('retries a recording at once when the network comes back, before its time', async () => {
    await t.stopped('a');
    t.server.failures['serverInfo'] = [0, 1, 2].map(() => new ApiError(503, 'down'));
    await t.queue.kick();
    expect((await t.store.get('a'))!.phase).toBe('queued');

    await t.queue.online();
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
  });

  it('continues an upload the service worker was stopped in the middle of', async () => {
    await t.stopped('a', 3);
    t.server.failures['putStep'] = [new ApiError(400, 'refused once')];
    await t.queue.kick();
    // A worker that stopped mid-upload leaves it "uploading"; the next one picks it up whatever its time.
    const left = (await t.store.get('a'))!;
    await t.store.save({ ...left, phase: 'uploading', nextAttemptAt: START + 999_999 });

    const restarted = new UploadQueue(t.store, t.server.api(), { openTab: async () => undefined, refreshBadge: async () => undefined, scheduleWake: async () => undefined, online: () => true }, { now: t.now, sleep: async () => undefined, pollIntervalMs: 1 });
    await restarted.kick();
    expect(await t.store.all()).toEqual([]);
  });

  it('leaves a refused recording for the person, who can retry it or discard it', async () => {
    await t.stopped('a');
    await t.stopped('b');
    t.server.failures['startRecording'] = [new ApiError(403, 'Viewers cannot record.')];
    await t.queue.kick();

    // The second recording did not wait for the first.
    expect((await t.store.all()).map((r) => [r.id, r.phase, r.error])).toEqual([['a', 'failed', 'Viewers cannot record.']]);
    expect(badgeFor(await t.store.all())).toEqual(['!', '#fd7e14']);

    await t.queue.retry('a');
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
  });

  it('starts again on the server a recording it refused to make a guide of', async () => {
    t.server.generationFailure = 'No steps were recorded.';
    await t.stopped('a');
    await t.queue.kick();
    expect(await t.store.get('a')).toMatchObject({ phase: 'failed', error: 'No steps were recorded.', uploaded: 0 });
    expect((await t.store.get('a'))!.serverId).toBeUndefined();

    t.server.generationFailure = undefined;
    await t.queue.retry('a');
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
    expect(t.server.recordings.size).toBe(2);
  });

  it('continues by itself once the person signs in to the server again', async () => {
    await t.stopped('a');
    t.server.failures['serverInfo'] = [new NotSignedInError()];
    await t.queue.kick();
    expect(await t.store.get('a')).toMatchObject({ phase: 'failed', needsSignIn: true });
    // L10N-01: kept as the message, which the popup puts into words in the browser's language when it shows it.
    expect(await t.queue.statuses()).toEqual([expect.objectContaining({ id: 'a', phase: 'failed', error: { key: 'errorSignInToUpload' } })]);

    await t.queue.signedIn('https://other.example.com');
    expect((await t.store.get('a'))!.phase).toBe('failed');
    await t.queue.signedIn(ORIGIN);
    await t.queue.kick();
    expect(await t.store.all()).toEqual([]);
  });

  it('discards a recording while it uploads: the upload stops and nothing is left', async () => {
    await t.stopped('a', 3);
    const original = t.server.putStep.bind(t.server);
    let discarding: Promise<void> | undefined;
    t.server.putStep = async (...args) => {
      discarding ??= t.queue.discard('a');
      return original(...args);
    };

    await t.queue.kick();
    await discarding;
    expect(await t.store.all()).toEqual([]);
    expect(t.server.calls.filter((c) => c === 'putStep')).toHaveLength(1);
    expect(t.opened).toEqual([]);
  });

  it('shows the progress of the upload that runs', async () => {
    await t.stopped('a', 3);
    let seen: Awaited<ReturnType<UploadQueue['statuses']>> = [];
    const original = t.server.putStep.bind(t.server);
    t.server.putStep = async (...args) => {
      if (args[2] === 'a-step-2') {
        seen = await t.queue.statuses();
      }

      return original(...args);
    };
    await t.queue.kick();
    expect(seen).toEqual([expect.objectContaining({ id: 'a', phase: 'uploading', uploaded: 1, steps: 3 })]);
  });
});

group('the toolbar badge', () => {
  const recording = (phase: LocalRecording['phase'], id: string = phase): LocalRecording =>
    ({ id, origin: ORIGIN, workspaceId: 'w1', tabIds: [], phase, startedAt: '', nextSequence: 1, steps: 1, uploaded: 0 });

  it('shows the recording being made first, then a running upload, then what needs the person, then how many wait', () => {
    expect(badgeFor([recording('queued'), recording('recording')])).toEqual(['REC', '#dc3545']);
    expect(badgeFor([recording('paused')])[0]).toBe('II');
    expect(badgeFor([recording('countdown')])[0]).toBe('…');
    expect(badgeFor([recording('uploading'), recording('failed')], 'uploading')[0]).toBe('UP');
    expect(badgeFor([recording('generating')], 'generating')[0]).toBe('…');
    expect(badgeFor([recording('queued'), recording('failed')])[0]).toBe('!');
    expect(badgeFor([recording('queued', 'a'), recording('queued', 'b')])).toEqual(['2', '#6c757d']);
    expect(badgeFor([])[0]).toBe('');
  });
});
