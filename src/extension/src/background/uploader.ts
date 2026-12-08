import type { RecordedEvent, RecordedEventV2 } from '../shared/protocol';
import { EVENT_VERSION, EVENT_VERSION_2, VERSION_1_TYPES } from '../shared/protocol';
import { ApiError, UploadAborted, type NabuApi } from './api';
import type { LocalRecording, RecordingStore, StoredEvent } from './db';

export interface UploadOptions {
  sleep?: (ms: number) => Promise<void>;
  /** How long to wait for the guide after completing. */
  generationTimeoutMs?: number;
  pollIntervalMs?: number;
  onProgress?: (recording: LocalRecording) => void;
  /** Stops the upload (the recording was discarded); the upload then throws {@link UploadAborted}. */
  signal?: AbortSignal;
  /** NFR-07: screenshots larger than this go up in chunks (recording API v1.1 only). */
  chunkThreshold?: number;
  chunkSize?: number;
  newId?: () => string;
}

/** The server finished: the guide exists (editorUrl) or generation failed for a reason the person should see. */
export type UploadResult = { kind: 'guide'; editorUrl: string } | { kind: 'failed'; reason: string };

/** NFR-07: the brief's threshold. Screenshots of a large or high-density screen are often bigger. */
export const CHUNK_THRESHOLD = 2 * 1024 * 1024;
export const CHUNK_SIZE = 1024 * 1024;

const RETRIES = 3;
const MAX_RETRY_AFTER_MS = 60_000;

/**
 * CAP-08, CAP-09, NFR-06 and NFR-07: uploads a finished recording. Progress is saved after every step (and every chunk
 * of a large screenshot), so an interrupted upload resumes where it stopped; transient failures are retried with
 * back-off; anything the server reports missing on completion is sent again; and a recording the server no longer has
 * (an upload abandoned for a day is deleted there) is started again.
 *
 * The protocol is chosen when the server recording is created, from the server's API version: recording API v1.1
 * (ADR 0045) sends each step under the id it was given when it was captured, in its captured order, with large
 * screenshots in resumable chunks; v0.1 servers get events numbered 1..n, without the kinds of step they do not know
 * (key presses, tab switches and screenshots on request).
 */
export async function uploadRecording(recording: LocalRecording, store: RecordingStore, api: NabuApi, options: UploadOptions = {}): Promise<UploadResult> {
  const signal = options.signal;
  const sleep = options.sleep ?? ((ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)));
  const retry = <T>(action: () => Promise<T>): Promise<T> => withRetries(action, sleep, signal);
  const progress = async (changes: Partial<LocalRecording>): Promise<void> => {
    if (signal?.aborted) {
      throw new UploadAborted();
    }

    Object.assign(recording, changes);
    for (const [key, value] of Object.entries(changes)) {
      if (value === undefined) {
        delete (recording as unknown as Record<string, unknown>)[key];
      }
    }

    await store.save(recording);
    options.onProgress?.(recording);
  };

  await progress({ phase: 'uploading', error: undefined });
  const events = await store.ensureIds(recording.id, options.newId);
  for (let restarted = false; ;) {
    try {
      if (!recording.serverId) {
        // The key is stored before the server is asked, so asking again after a lost answer finds the same recording.
        const info = await retry(() => api.serverInfo(recording.origin, signal));
        const v11 = (info.apiMinorVersion ?? 0) >= 1;
        if (v11 && !recording.startKey) {
          await progress({ startKey: (options.newId ?? (() => crypto.randomUUID()))() });
        }

        const started = await retry(() => api.startRecording(recording.origin, recording.workspaceId, v11 ? { clientId: recording.startKey! } : undefined, signal));
        await progress({ serverId: started.id, api: v11 ? '1.1' : '1.0', uploaded: 0, imageOffset: undefined, imageTotal: undefined });
      }

      if (recording.api === '1.1') {
        await uploadV11(recording, events, api, retry, progress, options);
      } else {
        await uploadV10(recording, events, api, retry, progress, signal);
      }

      break;
    } catch (error) {
      // Gone from the server (deleted after a day without progress): start it again there, once per attempt.
      if (error instanceof ApiError && error.status === 404 && recording.serverId && !restarted) {
        restarted = true;
        await progress({ serverId: undefined, startKey: undefined, api: undefined, uploaded: 0, imageOffset: undefined, imageTotal: undefined });
        continue;
      }

      throw error;
    }
  }

  await progress({ phase: 'generating', imageOffset: undefined, imageTotal: undefined });
  const serverId = recording.serverId!;
  const deadline = Date.now() + (options.generationTimeoutMs ?? 120_000);
  while (Date.now() < deadline) {
    const state = await retry(() => api.getRecording(recording.origin, serverId, signal));
    if (state.status === 'Complete' && state.editorUrl) {
      return { kind: 'guide', editorUrl: state.editorUrl };
    }

    if (state.status === 'Failed') {
      return { kind: 'failed', reason: state.failureReason ?? 'The server could not create the guide.' };
    }

    await sleep(options.pollIntervalMs ?? 1000);
  }

  throw new ApiError(0, 'The server is taking a long time to create the guide. Nabu will check again.');
}

type Retry = <T>(action: () => Promise<T>) => Promise<T>;
type Progress = (changes: Partial<LocalRecording>) => Promise<void>;

/** Recording API v1.1: each step under its own id, in its captured order; large screenshots in chunks. */
async function uploadV11(recording: LocalRecording, events: StoredEvent[], api: NabuApi, retry: Retry, progress: Progress, options: UploadOptions): Promise<void> {
  const serverId = recording.serverId!;
  const threshold = options.chunkThreshold ?? CHUNK_THRESHOLD;
  const chunkSize = options.chunkSize ?? CHUNK_SIZE;
  const signal = options.signal;

  const send = async (stored: StoredEvent): Promise<void> => {
    const image = stored.image;
    const chunked = image !== undefined && image.size > threshold;
    const put = (): Promise<{ hasImage: boolean; receivedBytes?: number | null }> =>
      retry(() => api.putStep(recording.origin, serverId, stored.id!, toUploadV2(stored), chunked ? { bytes: image.size } : image, signal));
    let step = await put();
    if (!chunked || step.hasImage) {
      return;
    }

    // The server says how much of the screenshot it has (from an earlier attempt, perhaps): continue from there.
    let received = step.receivedBytes ?? 0;
    let announcedAgain = false;
    const most = 3 * Math.ceil(image.size / chunkSize) + 3;
    for (let sent = 0; received < image.size; sent++) {
      if (sent > most) {
        throw new ApiError(0, 'A screenshot could not be uploaded. Nabu will try again.');
      }

      await progress({ imageOffset: received, imageTotal: image.size });
      const end = Math.min(received + chunkSize, image.size);
      try {
        const answer = await retry(() => api.putImageChunk(recording.origin, serverId, stored.id!, image.slice(received, end), received, image.size, signal));
        if (answer.complete) {
          break;
        }

        received = answer.receivedBytes;
      } catch (error) {
        // The server lost the step's announcement (it was sent again with another size, or is gone): announce it once more.
        if (!(error instanceof ApiError) || error.status !== 409 || announcedAgain) {
          throw error;
        }

        announcedAgain = true;
        step = await put();
        received = step.receivedBytes ?? 0;
      }
    }
  };

  for (let index = recording.uploaded; index < events.length; index++) {
    await send(events[index]!);
    await progress({ uploaded: index + 1, imageOffset: undefined, imageTotal: undefined });
  }

  const ids = events.map((e) => e.id!);
  for (let round = 0; ; round++) {
    const missing = await retry(() => api.completeSteps(recording.origin, serverId, ids, signal));
    if (!missing) {
      return;
    }

    if (round >= 2) {
      throw new ApiError(409, 'Some steps could not be uploaded. Try again.');
    }

    const again = new Set([...missing.stepIds, ...missing.imageStepIds]);
    for (const stored of events.filter((e) => again.has(e.id!))) {
      await send(stored);
    }
  }
}

/** v0.1 servers: events numbered 1..n in order, without the kinds of step they do not know. */
async function uploadV10(recording: LocalRecording, all: StoredEvent[], api: NabuApi, retry: Retry, progress: Progress, signal: AbortSignal | undefined): Promise<void> {
  const serverId = recording.serverId!;
  const events = all.filter((e) => VERSION_1_TYPES.has(e.event.type));
  if (events.length === 0) {
    throw new ApiError(400, 'This server is too old for this recording: it only has key presses, tab switches or screenshots. Ask your administrator to upgrade Nabu.');
  }

  const send = (index: number): Promise<void> => retry(() => api.uploadStep(recording.origin, serverId, toUpload(events[index]!, index + 1), events[index]!.image, signal));
  for (let index = recording.uploaded; index < events.length; index++) {
    await send(index);
    await progress({ uploaded: index + 1 });
  }

  for (let round = 0; ; round++) {
    const missing = await retry(() => api.complete(recording.origin, serverId, events.length, signal));
    if (missing.length === 0) {
      return;
    }

    if (round >= 2) {
      throw new ApiError(409, 'Some steps could not be uploaded. Try again.');
    }

    for (const sequence of missing) {
      if (sequence >= 1 && sequence <= events.length) {
        await send(sequence - 1);
      }
    }
  }
}

/** The event as a v0.1 server expects it: numbered in upload order. */
export function toUpload(stored: StoredEvent, sequence: number): RecordedEvent {
  return { ...stored.event, version: EVENT_VERSION, sequence };
}

/** The event as recording API v1.1 expects it: in the order it was captured (gaps from deleted steps are fine). */
export function toUploadV2(stored: StoredEvent): RecordedEventV2 {
  return { ...stored.event, version: EVENT_VERSION_2, order: stored.sequence };
}

async function withRetries<T>(action: () => Promise<T>, sleep: (ms: number) => Promise<void>, signal: AbortSignal | undefined): Promise<T> {
  for (let attempt = 1; ; attempt++) {
    if (signal?.aborted) {
      throw new UploadAborted();
    }

    try {
      return await action();
    } catch (error) {
      if (!(error instanceof ApiError) || !error.transient || attempt >= RETRIES || signal?.aborted) {
        throw error;
      }

      await sleep(Math.min(Math.max(1000 * 2 ** (attempt - 1), error.retryAfterMs ?? 0), MAX_RETRY_AFTER_MS));
    }
  }
}
