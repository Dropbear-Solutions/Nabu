import { ApiError, type ChunkProgress, type MissingSteps, type NabuApi, type ServerInfo, type ServerRecording, type UploadedStep } from '../src/background/api';
import type { RecordedEvent, RecordedEventV2 } from '../src/shared/protocol';

interface FakeStep {
  /** v0.1: the event as sent; v1.1: its order and the event. */
  event: RecordedEvent | RecordedEventV2;
  image?: Blob;
  /** v1.1: a screenshot sent in chunks: its size and the bytes so far. */
  imageBytes?: number;
  received?: Uint8Array[];
}

interface FakeRecording {
  workspaceId: string;
  clientId?: string;
  /** v0.1 steps by sequence, v1.1 steps by client id. */
  steps: Map<number | string, FakeStep>;
  status: ServerRecording['status'];
  polls: number;
}

/** The recording API of a Nabu server (v0.1, or v1.1 when apiMinorVersion is 1), in memory. Failures can be scripted per call. */
export class FakeServer {
  readonly recordings = new Map<string, FakeRecording>();
  readonly calls: string[] = [];
  /** Errors to throw, by method name, in order. */
  readonly failures: Record<string, (ApiError | Error)[]> = {};
  /** The server's minor API version: 1 speaks recording API v1.1, 0 is a v0.1 server. */
  apiMinorVersion = 1;
  /** How many polls before the guide is ready. */
  pollsUntilReady = 1;
  generationFailure: string | undefined;
  /** v0.1 sequences, or v1.1 step ids, the server "loses" on the first complete call. */
  drop = new Set<number | string>();
  editorOrigin = 'https://nabu.example.com';
  /** Chunks received, as [step id, start, length]. */
  readonly chunks: [string, number, number][] = [];
  private nextId = 1;

  api(): NabuApi {
    return this as unknown as NabuApi;
  }

  async serverInfo(): Promise<ServerInfo> {
    this.call('serverInfo');
    return { product: 'Nabu', version: '1.0.0', apiVersion: 1, ...(this.apiMinorVersion > 0 ? { apiMinorVersion: this.apiMinorVersion } : {}) };
  }

  async startRecording(origin: string, workspaceId: string, v11?: { clientId: string }): Promise<ServerRecording> {
    this.call('startRecording');
    const existing = [...this.recordings.entries()].find(([, r]) => v11 && r.clientId === v11.clientId);
    if (existing) {
      return { id: existing[0], status: existing[1].status };
    }

    const id = `server-${this.nextId++}`;
    this.recordings.set(id, { workspaceId, ...(v11 ? { clientId: v11.clientId } : {}), steps: new Map(), status: 'Uploading', polls: 0 });
    return { id, status: 'Uploading' };
  }

  async uploadStep(origin: string, recordingId: string, event: RecordedEvent, image: Blob | undefined): Promise<void> {
    this.call('uploadStep');
    const recording = this.get(recordingId);
    recording.steps.set(event.sequence, { event, ...(image ? { image } : {}) });
  }

  async putStep(origin: string, recordingId: string, stepId: string, event: RecordedEventV2, image: Blob | { bytes: number } | undefined): Promise<UploadedStep> {
    this.call('putStep');
    const recording = this.get(recordingId);
    const previous = recording.steps.get(stepId);
    const step: FakeStep = { event };
    if (image instanceof Blob) {
      step.image = image;
    } else if (image) {
      step.imageBytes = image.bytes;
      // The same size keeps what arrived of the screenshot.
      if (previous?.imageBytes === image.bytes) {
        Object.assign(step, previous.image ? { image: previous.image } : {}, previous.received ? { received: previous.received } : {});
      }
    }

    recording.steps.set(stepId, step);
    return { id: stepId, order: event.order, hasImage: step.image !== undefined, imageBytes: step.imageBytes ?? null, receivedBytes: step.imageBytes === undefined ? null : received(step) };
  }

  async putImageChunk(origin: string, recordingId: string, stepId: string, chunk: Blob, start: number, total: number): Promise<ChunkProgress> {
    this.call('putImageChunk');
    const step = this.get(recordingId).steps.get(stepId);
    if (!step || step.imageBytes !== total) {
      throw new ApiError(409, 'Send the step with the size of its screenshot before the screenshot.');
    }

    if (step.image) {
      return { receivedBytes: total, complete: true };
    }

    const have = received(step);
    if (start !== have) {
      return { receivedBytes: have, complete: false };
    }

    this.chunks.push([stepId, start, chunk.size]);
    step.received = [...(step.received ?? []), new Uint8Array(await chunk.arrayBuffer())];
    if (received(step) === total) {
      step.image = new Blob(step.received as BlobPart[], { type: 'image/png' });
      return { receivedBytes: total, complete: true };
    }

    return { receivedBytes: received(step), complete: false };
  }

  async complete(origin: string, recordingId: string, eventCount: number): Promise<number[]> {
    this.call('complete');
    const recording = this.get(recordingId);
    this.lose(recording);
    const missing = Array.from({ length: eventCount }, (_, i) => i + 1).filter((n) => !recording.steps.has(n));
    if (missing.length === 0) {
      recording.status = 'Generating';
    }

    return missing;
  }

  async completeSteps(origin: string, recordingId: string, stepIds: string[]): Promise<MissingSteps | undefined> {
    this.call('completeSteps');
    const recording = this.get(recordingId);
    this.lose(recording);
    const stepIdsMissing = stepIds.filter((id) => !recording.steps.has(id));
    const imageStepIds = stepIds.filter((id) => recording.steps.get(id)?.imageBytes !== undefined && !recording.steps.get(id)!.image);
    if (stepIdsMissing.length + imageStepIds.length > 0) {
      return { stepIds: stepIdsMissing, imageStepIds };
    }

    for (const id of [...recording.steps.keys()].filter((id) => !stepIds.includes(id as string))) {
      recording.steps.delete(id);
    }

    recording.status = 'Generating';
    return undefined;
  }

  async getRecording(origin: string, recordingId: string): Promise<ServerRecording> {
    this.call('getRecording');
    const recording = this.get(recordingId);
    if (recording.status === 'Generating' && ++recording.polls >= this.pollsUntilReady) {
      recording.status = this.generationFailure ? 'Failed' : 'Complete';
    }

    return recording.status === 'Complete'
      ? { id: recordingId, status: 'Complete', guideId: recordingId, editorUrl: `${this.editorOrigin}/guides/${recordingId}/edit` }
      : { id: recordingId, status: recording.status, ...(recording.status === 'Failed' ? { failureReason: this.generationFailure ?? null } : {}) };
  }

  /** The steps of a v1.1 recording in the order the guide will have them. */
  ordered(recordingId: string): FakeStep[] {
    return [...this.get(recordingId).steps.values()].sort((a, b) => order(a) - order(b));
  }

  private lose(recording: FakeRecording): void {
    for (const key of this.drop) {
      recording.steps.delete(key);
    }

    this.drop.clear();
  }

  private call(name: string): void {
    this.calls.push(name);
    const failure = this.failures[name]?.shift();
    if (failure) {
      throw failure;
    }
  }

  private get(id: string): FakeRecording {
    const recording = this.recordings.get(id);
    if (!recording) {
      throw new ApiError(404, 'Not found');
    }

    return recording;
  }
}

function received(step: FakeStep): number {
  return (step.received ?? []).reduce((total, chunk) => total + chunk.length, 0);
}

function order(step: FakeStep): number {
  return 'order' in step.event ? step.event.order : step.event.sequence;
}
