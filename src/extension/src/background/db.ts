import type { Wording } from '../shared/i18n';
import type { CapturedEvent, RecordingPhase } from '../shared/protocol';
import type { RecordingRules } from './policy';

/**
 * A recording kept on this computer until the server confirms its guide (CAP-09, NFR-06): while it is being made, and
 * then while it waits to upload, however long that takes and however often the browser restarts.
 */
export interface LocalRecording {
  id: string;
  /** The server it goes to, and the workspace in it. */
  origin: string;
  workspaceId: string;
  /** Tabs being recorded: the starting tab, tabs it opened (CAP-06) and tabs the person moved to (CAP-11). */
  tabIds: number[];
  /** CAP-11: the tab the person is working in; screenshots are only ever of it. */
  activeTabId?: number;
  /** CAP-11: tabs a recorded tab opened, and when, so that the browser showing one as it opens is not a switch. */
  openedTabs?: Record<number, number>;
  /** Only tabs of the same kind (normal or private) as the first one are followed. */
  incognito?: boolean;
  phase: RecordingPhase;
  startedAt: string;
  /** When the person stopped recording. */
  stoppedAt?: string;
  nextSequence: number;
  steps: number;
  /** What the newest step did, for the popup (a string in recordings kept before L10N-01). */
  lastAction?: Wording;
  /** The newest event's type and time, to skip screenshots of navigations a click caused. */
  lastType?: string;
  lastAt?: number;
  /** The first page's title, to tell waiting recordings apart. */
  title?: string;
  /**
   * ADR 0047: the rules this recording follows (site lists, strict mode, selector rules), put together when it started
   * and kept with it, so a service worker that restarts goes on with the same ones.
   */
  rules?: RecordingRules;
  /**
   * CAP-16 (ADR 0076): the recording paused itself because the person is on a site Nabu never records, in this tab. It
   * resumes by itself when they leave the site; a pause the person chose has none.
   */
  pausedOnSite?: { tabId: number };
  /** The server's id once uploading started. */
  serverId?: string;
  /** The id this computer gave the recording on the server (recording API v1.1), so that starting it again is safe. */
  startKey?: string;
  /** Which recording API the server spoke when the upload started: 1.0 (v0.1 servers) or 1.1 (ADR 0045). */
  api?: '1.0' | '1.1';
  /** How many events (in order) the server has acknowledged. */
  uploaded: number;
  /** NFR-07: how much of the screenshot being sent in chunks the server has, of how much. */
  imageOffset?: number;
  imageTotal?: number;
  /** CAP-09: failed attempts in a row, and when the next automatic one is (milliseconds since 1970). */
  attempts?: number;
  nextAttemptAt?: number;
  /** The upload is waiting for the person to sign in to the server again; it continues by itself afterwards. */
  needsSignIn?: boolean;
  /** Why the last attempt failed (a string when the server said why, or in recordings kept before L10N-01). */
  error?: Wording;
}

export interface StoredEvent {
  recordingId: string;
  sequence: number;
  /** The id this computer gave the step when it captured it (recording API v1.1); older recordings have none yet. */
  id?: string;
  event: CapturedEvent;
  /** The PNG screenshot, if the event has one. */
  image?: Blob;
}

/** How an event is kept: screenshots as bytes, which every IndexedDB implementation stores reliably. */
interface EventRow {
  recordingId: string;
  sequence: number;
  id?: string;
  event: CapturedEvent;
  image?: { bytes: ArrayBuffer; type: string };
}

const DATABASE = 'nabu';
const RECORDINGS = 'recordings';
const EVENTS = 'events';

/** The phases of the recording being made; at most one recording is in one of them. */
const MAKING: ReadonlySet<RecordingPhase> = new Set(['countdown', 'recording', 'paused']);

/** IndexedDB storage for recordings: metadata and screenshots, never only in memory. */
export class RecordingStore {
  private constructor(private readonly db: IDBDatabase) {}

  static open(factory: IDBFactory = indexedDB, name = DATABASE): Promise<RecordingStore> {
    return new Promise((resolve, reject) => {
      const request = factory.open(name, 1);
      request.onupgradeneeded = () => {
        const db = request.result;
        db.createObjectStore(RECORDINGS, { keyPath: 'id' });
        db.createObjectStore(EVENTS, { keyPath: ['recordingId', 'sequence'] });
      };
      request.onsuccess = () => resolve(new RecordingStore(request.result));
      request.onerror = () => reject(request.error ?? new Error('IndexedDB could not be opened.'));
    });
  }

  /** Every recording on this computer, oldest first. */
  async all(): Promise<LocalRecording[]> {
    const all = await this.run<LocalRecording[]>(RECORDINGS, 'readonly', (stores) => stores[0]!.getAll());
    return all.sort((a, b) => a.startedAt.localeCompare(b.startedAt));
  }

  /** The oldest recording on this computer. */
  async current(): Promise<LocalRecording | undefined> {
    return (await this.all())[0];
  }

  /** The recording being made (counting down, recording or paused), if any. */
  async active(): Promise<LocalRecording | undefined> {
    return (await this.all()).filter((r) => MAKING.has(r.phase)).at(-1);
  }

  /** CAP-09: recordings that were stopped and wait for the server to confirm their guide, oldest first. */
  async waiting(): Promise<LocalRecording[]> {
    return (await this.all()).filter((r) => !MAKING.has(r.phase));
  }

  get(id: string): Promise<LocalRecording | undefined> {
    return this.run<LocalRecording | undefined>(RECORDINGS, 'readonly', (stores) => stores[0]!.get(id));
  }

  save(recording: LocalRecording): Promise<unknown> {
    return this.run(RECORDINGS, 'readwrite', (stores) => stores[0]!.put(recording));
  }

  async addEvent(event: StoredEvent): Promise<void> {
    // Read the bytes before the transaction opens: a transaction closes when its task waits on anything else.
    const row: EventRow = { recordingId: event.recordingId, sequence: event.sequence, event: event.event };
    if (event.id) {
      row.id = event.id;
    }

    if (event.image) {
      row.image = { bytes: await event.image.arrayBuffer(), type: event.image.type || 'image/png' };
    }

    await this.run(EVENTS, 'readwrite', (stores) => stores[0]!.put(row));
  }

  /**
   * Gives every event of a recording a client id, for recordings captured before the extension gave them one (an
   * update while a recording waited). The ids are stored before anything is sent, so a retry sends the same ones.
   */
  async ensureIds(recordingId: string, newId: () => string = () => crypto.randomUUID()): Promise<StoredEvent[]> {
    const events = await this.events(recordingId);
    for (const event of events.filter((e) => !e.id)) {
      event.id = newId();
      await this.addEvent(event);
    }

    return events;
  }

  /** The events of a recording in the order they happened. */
  async events(recordingId: string): Promise<StoredEvent[]> {
    const range = IDBKeyRange.bound([recordingId, 0], [recordingId, Number.MAX_SAFE_INTEGER]);
    const rows = await this.run<EventRow[]>(EVENTS, 'readonly', (stores) => stores[0]!.getAll(range));
    return rows.map(({ image, ...rest }) => (image ? { ...rest, image: new Blob([image.bytes], { type: image.type }) } : rest));
  }

  /** CAP-17: removes the newest event and returns it. */
  async deleteLast(recordingId: string): Promise<StoredEvent | undefined> {
    const events = await this.events(recordingId);
    const last = events.at(-1);
    if (last) {
      await this.run(EVENTS, 'readwrite', (stores) => stores[0]!.delete([recordingId, last.sequence]));
    }

    return last;
  }

  /** Deletes a recording and everything captured for it. */
  async delete(recordingId: string): Promise<void> {
    const range = IDBKeyRange.bound([recordingId, 0], [recordingId, Number.MAX_SAFE_INTEGER]);
    await this.run([RECORDINGS, EVENTS], 'readwrite', (stores) => {
      stores[1]!.delete(range);
      return stores[0]!.delete(recordingId);
    });
  }

  close(): void {
    this.db.close();
  }

  private run<T>(names: string | string[], mode: IDBTransactionMode, action: (stores: IDBObjectStore[]) => IDBRequest): Promise<T> {
    return new Promise((resolve, reject) => {
      const list = Array.isArray(names) ? names : [names];
      const transaction = this.db.transaction(list, mode);
      const request = action(list.map((name) => transaction.objectStore(name)));
      transaction.oncomplete = () => resolve(request.result as T);
      transaction.onerror = () => reject(transaction.error ?? new Error('IndexedDB transaction failed.'));
      transaction.onabort = () => reject(transaction.error ?? new Error('IndexedDB transaction was aborted.'));
    });
  }
}
