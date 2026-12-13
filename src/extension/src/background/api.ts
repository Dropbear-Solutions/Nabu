import { LocalisedError, msg, type Wording } from '../shared/i18n';
import type { RecordedEvent, RecordedEventV2, WorkspaceInfo } from '../shared/protocol';
import type { Auth } from './auth';

export interface Me {
  id: string;
  displayName: string;
  email: string;
  workspaces: WorkspaceInfo[];
  /** BRD-06: System, Light or Dark, as chosen in the web app (apiMinorVersion 2; older servers do not send it). */
  colourMode?: string;
}

export interface ServerInfo {
  product: string;
  version: string;
  apiVersion: number;
  /** What was added to API v1 since v0.1: 1 is recording API v1.1 (ADR 0045). v0.1 servers do not send it. */
  apiMinorVersion?: number;
}

/** A guide in a page of the library API (GET /api/v1/guides), with the fields the side panel uses. */
export interface ServerGuide {
  id: string;
  title: string;
  status: string;
  sourceDomain?: string | null;
  owner?: { displayName?: string } | null;
  stepCount: number;
  updatedUtc: string;
  /** GUI-01 (ADR 0076): asked with a page's address (`site`), the guide has a step on that page. */
  onPage?: boolean;
}

export interface GuidePage {
  items: ServerGuide[];
  total: number;
}

export type ServerRecordingStatus = 'Uploading' | 'Generating' | 'Complete' | 'Failed';

export interface ServerRecording {
  id: string;
  status: ServerRecordingStatus;
  guideId?: string | null;
  editorUrl?: string | null;
  failureReason?: string | null;
}

/** Recording API v1.1: a step as the server holds it after an upload. */
export interface UploadedStep {
  id: string;
  order: number;
  hasImage: boolean;
  /** The size of the screenshot the step announced, when it is sent in chunks, and how much of it has arrived. */
  imageBytes?: number | null;
  receivedBytes?: number | null;
}

/** NFR-07: how much of a screenshot sent in chunks the server has. */
export interface ChunkProgress {
  receivedBytes: number;
  complete: boolean;
}

/** Recording API v1.1: what the server is missing when the upload is completed. */
export interface MissingSteps {
  stepIds: string[];
  imageStepIds: string[];
}

/**
 * An HTTP error from the server, with the Problem Details it returned. Its wording is what the server said, as it said
 * it, or one of the extension's messages when it said nothing or could not be reached (L10N-01).
 */
export class ApiError extends LocalisedError {
  constructor(
    readonly status: number,
    wording: Wording,
    readonly problem: Record<string, unknown> = {},
    /** 429: how long the server asked to wait. */
    readonly retryAfterMs?: number,
  ) {
    super(wording);
  }

  /** Worth retrying: the server or the network had a moment, not a refusal. */
  get transient(): boolean {
    return this.status === 0 || this.status === 408 || this.status === 429 || this.status >= 500;
  }
}

export class NotSignedInError extends ApiError {
  constructor() {
    super(401, msg('errorSignInAgain'));
  }
}

/** The upload was stopped on purpose (the recording was discarded while it uploaded). Never shown to a person. */
export class UploadAborted extends Error {
  constructor() {
    super('The upload was stopped.');
  }
}

/** The Nabu API (ADR 0012, ADR 0045) with bearer tokens; a 401 refreshes the token once and retries. */
export class NabuApi {
  constructor(
    private readonly auth: Auth,
    private readonly fetcher: typeof fetch = (...args) => fetch(...args),
  ) {}

  async serverInfo(origin: string, signal?: AbortSignal): Promise<ServerInfo> {
    const response = await this.raw(new URL('/api/v1/server-info', origin), { headers: { Accept: 'application/json' }, ...(signal ? { signal } : {}) });
    if (!response.ok) {
      throw new ApiError(response.status, msg('errorNotNabuServerHttp', response.status));
    }

    return response.json();
  }

  me(origin: string): Promise<Me> {
    return this.json<Me>(origin, '/api/v1/me', { method: 'GET' });
  }

  /** PRV-04, PRV-05, CAP-16 (ADR 0047): what the workspace asks of recorders (apiMinorVersion 2). */
  recordingPolicy(origin: string, workspaceId: string): Promise<unknown> {
    return this.json<unknown>(origin, '/api/v1/recordings/policy', { method: 'GET', workspaceId });
  }

  /**
   * GUI-01 and GUI-02 (ADR 0049): the workspace's guides the person can see, from the library API: by site (`domain`,
   * the host a guide was recorded on) or by a search of titles, descriptions and step text (`q`, LIB-02).
   */
  listGuides(origin: string, workspaceId: string, query: { domain?: string; site?: string; q?: string; pageSize?: number }): Promise<GuidePage> {
    const parameters = new URLSearchParams();
    if (query.domain) {
      parameters.set('domain', query.domain);
    }

    if (query.site) {
      parameters.set('site', query.site);
    }

    if (query.q) {
      parameters.set('q', query.q);
    }

    parameters.set('pageSize', String(query.pageSize ?? 20));
    return this.json<GuidePage>(origin, `/api/v1/guides?${parameters.toString()}`, { method: 'GET', workspaceId });
  }

  /**
   * Starts a recording on the server. Recording API v1.1 sends what is recording and this computer's id for the
   * recording: starting again with it (the answer was lost) returns the same recording.
   */
  startRecording(origin: string, workspaceId: string, v11?: { clientId: string }, signal?: AbortSignal): Promise<ServerRecording> {
    return this.json<ServerRecording>(origin, '/api/v1/recordings', {
      method: 'POST',
      workspaceId,
      ...(v11 ? { json: { source: 'browser', clientId: v11.clientId } } : {}),
      ...(signal ? { signal } : {}),
    });
  }

  /** v0.1 servers: uploads one event, numbered by its sequence, with its screenshot. */
  async uploadStep(origin: string, recordingId: string, event: RecordedEvent, image: Blob | undefined, signal?: AbortSignal): Promise<void> {
    await this.json(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}/steps`, {
      method: 'POST',
      body: () => {
        // A fresh form per attempt: a body stream can only be sent once.
        const form = new FormData();
        form.append('event', JSON.stringify(event));
        if (image) {
          form.append('image', image, `step-${event.sequence}.png`);
        }

        return form;
      },
      expectBody: false,
      ...(signal ? { signal } : {}),
    });
  }

  /**
   * Recording API v1.1: uploads the step with this id, with its screenshot or with the size of one that follows in
   * chunks. Idempotent: sending it again replaces it, and the same size keeps what arrived of the screenshot.
   */
  putStep(origin: string, recordingId: string, stepId: string, event: RecordedEventV2, image: Blob | { bytes: number } | undefined, signal?: AbortSignal): Promise<UploadedStep> {
    return this.json<UploadedStep>(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}/steps/${encodeURIComponent(stepId)}`, {
      method: 'PUT',
      body: () => {
        const form = new FormData();
        form.append('event', JSON.stringify(event));
        if (image instanceof Blob) {
          form.append('image', image, `step-${event.order}.png`);
        } else if (image) {
          form.append('imageBytes', String(image.bytes));
        }

        return form;
      },
      ...(signal ? { signal } : {}),
    });
  }

  /**
   * NFR-07: sends bytes start to start + chunk.size of a step's screenshot of total bytes. Answers how much has
   * arrived, also when the server expected another part (409): the upload continues from there.
   */
  async putImageChunk(origin: string, recordingId: string, stepId: string, chunk: Blob, start: number, total: number, signal?: AbortSignal): Promise<ChunkProgress> {
    try {
      return await this.json<ChunkProgress>(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}/steps/${encodeURIComponent(stepId)}/image`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/octet-stream', 'Content-Range': `bytes ${start}-${start + chunk.size - 1}/${total}` },
        body: () => chunk,
        ...(signal ? { signal } : {}),
      });
    } catch (error) {
      const received = error instanceof ApiError && error.status === 409 ? error.problem['receivedBytes'] : undefined;
      if (typeof received === 'number') {
        return { receivedBytes: received, complete: false };
      }

      throw error;
    }
  }

  /** v0.1 servers: completes the upload; returns the sequence numbers the server is missing, if any. */
  async complete(origin: string, recordingId: string, eventCount: number, signal?: AbortSignal): Promise<number[]> {
    try {
      await this.json(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}/complete`, {
        method: 'POST',
        json: { eventCount },
        expectBody: false,
        ...(signal ? { signal } : {}),
      });
      return [];
    } catch (error) {
      const missing = error instanceof ApiError && error.status === 409 ? error.problem['missingSequences'] : undefined;
      if (Array.isArray(missing) && missing.length > 0) {
        return missing.filter((n): n is number => typeof n === 'number');
      }

      throw error;
    }
  }

  /** Recording API v1.1: completes the upload with exactly these steps; returns what the server is missing, if anything. */
  async completeSteps(origin: string, recordingId: string, stepIds: string[], signal?: AbortSignal): Promise<MissingSteps | undefined> {
    try {
      await this.json(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}/complete`, {
        method: 'POST',
        json: { stepIds },
        expectBody: false,
        ...(signal ? { signal } : {}),
      });
      return undefined;
    } catch (error) {
      if (error instanceof ApiError && error.status === 409) {
        const ids = (name: string): string[] => {
          const value = error.problem[name];
          return Array.isArray(value) ? value.filter((id): id is string => typeof id === 'string') : [];
        };
        const missing = { stepIds: ids('missingStepIds'), imageStepIds: ids('missingImageStepIds') };
        if (missing.stepIds.length + missing.imageStepIds.length > 0) {
          return missing;
        }
      }

      throw error;
    }
  }

  getRecording(origin: string, recordingId: string, signal?: AbortSignal): Promise<ServerRecording> {
    return this.json<ServerRecording>(origin, `/api/v1/recordings/${encodeURIComponent(recordingId)}`, { method: 'GET', ...(signal ? { signal } : {}) });
  }

  private async json<T>(
    origin: string,
    path: string,
    options: {
      method: string;
      workspaceId?: string;
      json?: unknown;
      body?: () => BodyInit;
      headers?: Record<string, string>;
      expectBody?: boolean;
      signal?: AbortSignal;
    },
  ): Promise<T> {
    for (let attempt = 0; attempt < 2; attempt++) {
      let token: string | undefined;
      try {
        token = await this.auth.accessToken(origin, attempt > 0);
      } catch {
        // The token could not be refreshed: the server or the network is down, which is worth retrying later.
        throw new ApiError(0, msg('errorServerUnreachable'));
      }

      if (!token) {
        throw new NotSignedInError();
      }

      const headers: Record<string, string> = { Authorization: `Bearer ${token}`, Accept: 'application/json', ...options.headers };
      if (options.workspaceId) {
        headers['X-Nabu-Workspace'] = options.workspaceId;
      }

      let body: BodyInit | undefined;
      if (options.json !== undefined) {
        headers['Content-Type'] = 'application/json';
        body = JSON.stringify(options.json);
      } else if (options.body) {
        body = options.body();
      }

      const response = await this.raw(new URL(path, origin), {
        method: options.method,
        headers,
        ...(body === undefined ? {} : { body }),
        ...(options.signal ? { signal: options.signal } : {}),
      });
      if (response.status === 401 && attempt === 0) {
        continue;
      }

      if (!response.ok) {
        throw await toError(response);
      }

      return options.expectBody === false || response.status === 204 ? (undefined as T) : ((await response.json()) as T);
    }

    throw new NotSignedInError();
  }

  private async raw(url: URL, init: RequestInit): Promise<Response> {
    try {
      return await this.fetcher(url, { ...init, credentials: 'omit', cache: 'no-store' });
    } catch {
      if (init.signal?.aborted) {
        throw new UploadAborted();
      }

      throw new ApiError(0, msg('errorServerUnreachable'));
    }
  }
}

async function toError(response: Response): Promise<ApiError> {
  if (response.status === 401) {
    return new NotSignedInError();
  }

  let problem: Record<string, unknown> = {};
  try {
    problem = (await response.json()) as Record<string, unknown>;
  } catch {
    // Not JSON.
  }

  const errors = problem['errors'] as Record<string, string[]> | undefined;
  const firstError = errors ? Object.values(errors).flat()[0] : undefined;
  const message: Wording = firstError ?? (problem['detail'] as string | undefined) ?? (problem['title'] as string | undefined) ?? msg('errorHttpStatus', response.status);
  const retryAfter = Number.parseInt(response.headers.get('Retry-After') ?? '', 10);
  return new ApiError(response.status, message, problem, Number.isFinite(retryAfter) && retryAfter >= 0 ? retryAfter * 1000 : undefined);
}
