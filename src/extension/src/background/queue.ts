import { LocalisedError, msg, type Wording } from '../shared/i18n';
import type { UploadStatus } from '../shared/protocol';
import { ApiError, NotSignedInError, UploadAborted, type NabuApi } from './api';
import type { LocalRecording, RecordingStore } from './db';
import { uploadRecording, type UploadOptions } from './uploader';

/** What the queue needs from the browser; the service worker passes the real chrome APIs. */
export interface QueuePort {
  openTab(url: string, active: boolean): Promise<void>;
  /** Shows the state of the recordings on the toolbar button. */
  refreshBadge(): Promise<void>;
  /** Wakes the service worker at this time (chrome.alarms survives restarts), or never when undefined. */
  scheduleWake(at: number | undefined): Promise<void>;
  /** Whether the browser thinks it is online; when it does not, nothing is attempted until it says it is. */
  online(): boolean;
}

/** CAP-09: the first automatic retry after this, then twice as long each time, up to {@link MAX_DELAY_MS}. */
export const FIRST_DELAY_MS = 30_000;
export const MAX_DELAY_MS = 60 * 60_000;

/** A guide finished this soon after the person stopped recording opens in front; a later one opens in the background. */
const OPEN_IN_FRONT_MS = 5 * 60_000;

/**
 * CAP-09 and NFR-06: recordings wait in IndexedDB until the server confirms their guide, however many there are and
 * however long it takes. They upload one at a time, oldest first. An attempt that fails because the network or the
 * server is down is retried by itself with back-off (30 s, 1 min, 2 min… up to an hour, with jitter), also after the
 * browser restarts: an alarm wakes the service worker, and going back online retries at once. An attempt the server
 * refused (or that needs the person to sign in again) waits for them: Retry now, Discard, or signing in. Nothing is
 * deleted on this computer until the server reports the guide, or the person discards the recording.
 */
export class UploadQueue {
  private running: Promise<void> | undefined;
  private again = false;
  private current: { id: string; controller: AbortController; done: Promise<void> } | undefined;

  constructor(
    private readonly store: RecordingStore,
    private readonly api: NabuApi,
    private readonly port: QueuePort,
    private readonly options: UploadOptions & { now?: () => number; random?: () => number } = {},
  ) {}

  private get now(): number {
    return (this.options.now ?? Date.now)();
  }

  /** Uploads every recording that is due, one at a time; returns when none is left. Safe to call at any time. */
  kick(): Promise<void> {
    this.again = true;
    this.running ??= this.loop().finally(() => {
      this.running = undefined;
    });
    return this.running;
  }

  /** The recording whose upload is running, if one is. */
  get uploadingId(): string | undefined {
    return this.current?.id;
  }

  /** Retry now (from the popup): the recording goes to the front of the line, whatever happened to it before. */
  async retry(id: string): Promise<void> {
    const recording = await this.store.get(id);
    if (!recording || recording.phase === 'countdown' || recording.phase === 'recording' || recording.phase === 'paused') {
      throw new LocalisedError(msg('errorNoUploadToRetry'));
    }

    if (this.current?.id !== id) {
      await this.update(id, (r) => {
        r.phase = 'queued';
        r.attempts = 0;
        r.nextAttemptAt = this.now;
        delete r.needsSignIn;
      });
    }

    void this.kick();
  }

  /** Discard (from the popup, after asking): stops its upload if it is running and deletes the recording here. */
  async discard(id: string): Promise<void> {
    const current = this.current;
    if (current?.id === id) {
      current.controller.abort();
      await current.done;
    }

    await this.store.delete(id);
    await this.port.refreshBadge();
    await this.schedule();
  }

  /** The browser is online again: every recording waiting for the network tries now. */
  async online(): Promise<void> {
    for (const recording of await this.store.waiting()) {
      if (recording.phase === 'queued') {
        await this.update(recording.id, (r) => {
          r.nextAttemptAt = this.now;
        });
      }
    }

    void this.kick();
  }

  /** The person signed in to a server again: uploads that waited for it continue. */
  async signedIn(origin: string): Promise<void> {
    for (const recording of await this.store.waiting()) {
      if (recording.needsSignIn && recording.origin === origin) {
        await this.update(recording.id, (r) => {
          r.phase = 'queued';
          r.nextAttemptAt = this.now;
          delete r.needsSignIn;
        });
      }
    }

    void this.kick();
  }

  /** CAP-09: the "Pending uploads" list. */
  async statuses(): Promise<UploadStatus[]> {
    return (await this.store.waiting()).map((r) => {
      const status: UploadStatus = {
        id: r.id,
        phase: r.phase === 'uploading' || r.phase === 'generating' || r.phase === 'failed' ? r.phase : 'queued',
        startedAt: r.startedAt,
        server: host(r.origin),
        steps: r.steps,
        uploaded: Math.min(r.uploaded, r.steps),
      };
      // Waiting with an upload in progress here means the service worker stopped in the middle: it resumes when due.
      if (r.phase === 'uploading' && this.current?.id !== r.id) {
        status.phase = 'queued';
      }

      if (r.imageOffset !== undefined && r.imageTotal) {
        status.imageProgress = r.imageOffset / r.imageTotal;
      }

      if (r.error) {
        status.error = r.error;
      }

      if (status.phase === 'queued' && r.nextAttemptAt !== undefined && r.nextAttemptAt > this.now) {
        status.nextAttemptAt = r.nextAttemptAt;
      }

      if (r.title) {
        status.title = r.title;
      }

      return status;
    });
  }

  private async loop(): Promise<void> {
    while (this.again) {
      this.again = false;
      for (let next = await this.due(); next; next = await this.due()) {
        await this.attempt(next);
      }
    }

    await this.schedule();
  }

  /** The oldest recording whose turn it is: queued and due, or interrupted while uploading (the worker stopped). */
  private async due(): Promise<LocalRecording | undefined> {
    if (!this.port.online()) {
      return undefined;
    }

    return (await this.store.waiting()).find((r) =>
      r.phase === 'uploading' || r.phase === 'generating' || (r.phase === 'queued' && (r.nextAttemptAt ?? 0) <= this.now));
  }

  private async attempt(next: LocalRecording): Promise<void> {
    const controller = new AbortController();
    let finished!: () => void;
    const done = new Promise<void>((resolve) => {
      finished = resolve;
    });
    this.current = { id: next.id, controller, done };
    // Read again now that a discard would wait for this attempt: one may have deleted it a moment ago.
    const recording = await this.store.get(next.id).catch(() => undefined);
    if (!recording) {
      this.current = undefined;
      finished();
      return;
    }

    try {
      await this.port.refreshBadge();
      const result = await uploadRecording(recording, this.store, this.api, {
        ...this.options,
        signal: controller.signal,
        onProgress: () => void this.port.refreshBadge(),
      });
      if (result.kind === 'guide') {
        await this.store.delete(recording.id);
        if (sameOrigin(result.editorUrl, recording.origin)) {
          const stopped = recording.stoppedAt ? Date.parse(recording.stoppedAt) : 0;
          await this.port.openTab(result.editorUrl, this.now - stopped <= OPEN_IN_FRONT_MS).catch(() => undefined);
        }

        return;
      }

      // The server refused to make a guide of it: a retry starts a new recording on the server.
      await this.fail(recording, result.reason, { restart: true });
    } catch (error) {
      if (controller.signal.aborted || error instanceof UploadAborted) {
        return;
      }

      if (error instanceof NotSignedInError) {
        await this.fail(recording, msg('errorSignInToUpload'), { needsSignIn: true });
      } else if (error instanceof ApiError && !error.transient) {
        await this.fail(recording, error.wording, { restart: error.status === 409 });
      } else {
        await this.wait(recording, error instanceof ApiError ? error.wording : msg('errorUploadWillRetry'), error instanceof ApiError ? error.retryAfterMs : undefined);
      }
    } finally {
      this.current = undefined;
      finished();
      await this.port.refreshBadge();
    }
  }

  /** A transient failure: try again by itself later, a little later each time. */
  private async wait(recording: LocalRecording, message: Wording, retryAfterMs: number | undefined): Promise<void> {
    const attempts = (recording.attempts ?? 0) + 1;
    recording.phase = 'queued';
    recording.attempts = attempts;
    recording.nextAttemptAt = this.now + Math.max(retryDelay(attempts, this.options.random), retryAfterMs ?? 0);
    recording.error = message;
    await this.store.save(recording);
  }

  /** The person has to act: Retry now or Discard (or sign in again, after which it continues by itself). */
  private async fail(recording: LocalRecording, message: Wording, how: { restart?: boolean; needsSignIn?: boolean }): Promise<void> {
    recording.phase = 'failed';
    recording.error = message;
    delete recording.nextAttemptAt;
    if (how.needsSignIn) {
      recording.needsSignIn = true;
    }

    if (how.restart) {
      delete recording.serverId;
      delete recording.startKey;
      delete recording.api;
      recording.uploaded = 0;
    }

    await this.store.save(recording);
  }

  /** Wakes the service worker when the next waiting recording is due. */
  private async schedule(): Promise<void> {
    const times = (await this.store.waiting()).filter((r) => r.phase === 'queued' && r.nextAttemptAt !== undefined).map((r) => r.nextAttemptAt!);
    await this.port.scheduleWake(times.length > 0 ? Math.max(Math.min(...times), this.now) : undefined);
  }

  private async update(id: string, change: (recording: LocalRecording) => void): Promise<void> {
    const recording = await this.store.get(id);
    if (recording) {
      change(recording);
      await this.store.save(recording);
    }
  }
}

/** CAP-09: how long to wait after the given number of failed attempts in a row: 30 s doubling to an hour, ±20 %. */
export function retryDelay(attempts: number, random: () => number = Math.random): number {
  const base = Math.min(FIRST_DELAY_MS * 2 ** Math.max(0, attempts - 1), MAX_DELAY_MS);
  return Math.round(base * (0.8 + 0.4 * random()));
}

function host(origin: string): string {
  try {
    return new URL(origin).host;
  } catch {
    return origin;
  }
}

function sameOrigin(url: string, origin: string): boolean {
  try {
    return new URL(url).origin === new URL(origin).origin;
  } catch {
    return false;
  }
}
