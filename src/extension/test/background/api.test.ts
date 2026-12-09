// @vitest-environment node
// The service worker has no DOM: test it with the platform fetch, FormData and Blob.
import { describe as group, expect, it } from 'vitest';
import { ApiError, NabuApi, NotSignedInError, UploadAborted } from '../../src/background/api';
import type { Auth } from '../../src/background/auth';
import { json, problem } from '../helpers';

const ORIGIN = 'https://nabu.example.com';

function setup(responses: ((request: Request) => Response | Promise<Response>)[], tokens = ['token-1', 'token-2']) {
  const requests: Request[] = [];
  const inits: RequestInit[] = [];
  const forced: boolean[] = [];
  const auth = {
    accessToken: async (_origin: string, force = false) => {
      forced.push(force);
      return force ? tokens[1] : tokens[0];
    },
  } as unknown as Auth;
  const api = new NabuApi(auth, async (input, init) => {
    const request = new Request(input as URL, init);
    requests.push(request.clone());
    inits.push(init ?? {});
    const next = responses.shift();
    if (!next) {
      throw new TypeError('Failed to fetch');
    }

    return next(request);
  });
  return { api, requests, inits, forced };
}

group('NabuApi (CAP-08)', () => {
  it('sends the bearer token and the workspace, never cookies', async () => {
    const t = setup([() => json({ id: 'r1', status: 'Uploading' }, 201)]);
    await t.api.startRecording(ORIGIN, 'w1');
    const request = t.requests[0]!;
    expect(request.url).toBe(`${ORIGIN}/api/v1/recordings`);
    expect(request.headers.get('Authorization')).toBe('Bearer token-1');
    expect(request.headers.get('X-Nabu-Workspace')).toBe('w1');
    expect(t.inits[0]!.credentials).toBe('omit');
    expect(t.inits[0]!.cache).toBe('no-store');
  });

  it('asks the library for a site’s guides by host, and by the page’s address when it is given (GUI-01, ADR 0076)', async () => {
    const t = setup([() => json({ items: [], total: 0 }), () => json({ items: [], total: 0 })]);
    await t.api.listGuides(ORIGIN, 'w1', { domain: 'app.example.com', pageSize: 20 });
    await t.api.listGuides(ORIGIN, 'w1', { domain: 'app.example.com', site: 'https://app.example.com/claims/new', pageSize: 20 });
    expect(t.requests.map((r) => r.url)).toEqual([
      `${ORIGIN}/api/v1/guides?domain=app.example.com&pageSize=20`,
      `${ORIGIN}/api/v1/guides?domain=app.example.com&site=https%3A%2F%2Fapp.example.com%2Fclaims%2Fnew&pageSize=20`,
    ]);
  });

  it('uploads a step as multipart with the event and the screenshot', async () => {
    const t = setup([() => new Response(null, { status: 204 })]);
    const image = new Blob([new Uint8Array([1, 2, 3])], { type: 'image/png' });
    await t.api.uploadStep(ORIGIN, 'r1', { version: 1, sequence: 7, type: 'click', timestamp: '2026-12-06T10:00:00Z', devicePixelRatio: 2 }, image);
    const form = await t.requests[0]!.formData();
    expect(JSON.parse(form.get('event') as string)).toMatchObject({ sequence: 7, type: 'click' });
    const file = form.get('image') as File;
    expect(file.name).toBe('step-7.png');
    expect(file.size).toBe(3);
  });

  it('refreshes the token once on 401 and sends the body again', async () => {
    const t = setup([() => new Response(null, { status: 401 }), () => new Response(null, { status: 204 })]);
    await t.api.uploadStep(ORIGIN, 'r1', { version: 1, sequence: 1, type: 'click', timestamp: 't', devicePixelRatio: 1 }, undefined);
    expect(t.forced).toEqual([false, true]);
    expect(t.requests[1]!.headers.get('Authorization')).toBe('Bearer token-2');
    expect((await t.requests[1]!.formData()).get('event')).not.toBeNull();
  });

  it('reports a second 401 as signed out', async () => {
    const t = setup([() => new Response(null, { status: 401 }), () => new Response(null, { status: 401 })]);
    await expect(t.api.me(ORIGIN)).rejects.toBeInstanceOf(NotSignedInError);
  });

  it('reports signed out without calling the server when there is no token', async () => {
    const t = setup([], [undefined as unknown as string, undefined as unknown as string]);
    await expect(t.api.me(ORIGIN)).rejects.toBeInstanceOf(NotSignedInError);
    expect(t.requests).toHaveLength(0);
  });

  it('returns the missing sequence numbers from a 409 on complete', async () => {
    const t = setup([() => problem(409, { title: 'Steps are missing', missingSequences: [2, 5] })]);
    expect(await t.api.complete(ORIGIN, 'r1', 5)).toEqual([2, 5]);
    expect(await t.requests[0]!.json()).toEqual({ eventCount: 5 });
  });

  it('turns Problem Details into a readable error', async () => {
    const t = setup([
      () => problem(400, { title: 'Bad request', errors: { event: ['The event is not valid.'] } }),
      () => problem(403, { title: 'Forbidden', detail: 'Viewers cannot record.' }),
    ]);
    await expect(t.api.startRecording(ORIGIN, 'w1')).rejects.toMatchObject({ status: 400, message: 'The event is not valid.' });
    await expect(t.api.startRecording(ORIGIN, 'w1')).rejects.toMatchObject({ status: 403, message: 'Viewers cannot record.', transient: false });
  });

  it('starts a v1.1 recording with its source and this computer\'s id for it', async () => {
    const t = setup([() => json({ id: 'r1', status: 'Uploading' }, 201)]);
    await t.api.startRecording(ORIGIN, 'w1', { clientId: 'local-7' });
    expect(await t.requests[0]!.json()).toEqual({ source: 'browser', clientId: 'local-7' });
    expect(t.requests[0]!.headers.get('Content-Type')).toBe('application/json');
  });

  it('puts a v1.1 step under its id, with its screenshot or the size of one sent in chunks', async () => {
    const t = setup([
      () => json({ id: 's1', order: 4, hasImage: true }),
      () => json({ id: 's2', order: 5, hasImage: false, imageBytes: 3000, receivedBytes: 1000 }),
    ]);
    const event = { version: 2 as const, order: 4, type: 'click' as const, timestamp: 't', devicePixelRatio: 1 };
    await t.api.putStep(ORIGIN, 'r1', 's1', event, new Blob([new Uint8Array([1, 2])], { type: 'image/png' }));
    const step = await t.api.putStep(ORIGIN, 'r1', 's2', { ...event, order: 5 }, { bytes: 3000 });

    expect(t.requests[0]!.method).toBe('PUT');
    expect(t.requests[0]!.url).toBe(`${ORIGIN}/api/v1/recordings/r1/steps/s1`);
    const first = await t.requests[0]!.formData();
    expect(JSON.parse(first.get('event') as string)).toMatchObject({ version: 2, order: 4 });
    expect((first.get('image') as File).size).toBe(2);
    const second = await t.requests[1]!.formData();
    expect(second.get('imageBytes')).toBe('3000');
    expect(second.get('image')).toBeNull();
    expect(step).toMatchObject({ hasImage: false, receivedBytes: 1000 });
  });

  it('sends a chunk with its Content-Range, and continues from where the server says when it expected another', async () => {
    const t = setup([
      () => json({ receivedBytes: 2000, totalBytes: 3000, complete: false }),
      () => problem(409, { title: 'This part of the screenshot is not the next one.', receivedBytes: 1000, totalBytes: 3000 }),
      () => problem(409, { title: 'Send the step with the size of its screenshot before the screenshot.' }),
    ]);
    const chunk = new Blob([new Uint8Array(1000)]);

    expect(await t.api.putImageChunk(ORIGIN, 'r1', 's1', chunk, 1000, 3000)).toEqual({ receivedBytes: 2000, totalBytes: 3000, complete: false });
    expect(await t.api.putImageChunk(ORIGIN, 'r1', 's1', chunk, 2000, 3000)).toEqual({ receivedBytes: 1000, complete: false });
    await expect(t.api.putImageChunk(ORIGIN, 'r1', 's1', chunk, 0, 3000)).rejects.toMatchObject({ status: 409 });

    expect(t.requests[0]!.url).toBe(`${ORIGIN}/api/v1/recordings/r1/steps/s1/image`);
    expect(t.requests[0]!.headers.get('Content-Range')).toBe('bytes 1000-1999/3000');
    expect(t.requests[0]!.headers.get('Content-Type')).toBe('application/octet-stream');
    expect((await t.requests[0]!.arrayBuffer()).byteLength).toBe(1000);
  });

  it('completes a v1.1 upload with the step ids and returns what the server is missing', async () => {
    const t = setup([
      () => problem(409, { title: 'Some steps are missing.', missingStepIds: ['s2'], missingImageStepIds: ['s3'] }),
      () => new Response(null, { status: 202 }),
    ]);
    expect(await t.api.completeSteps(ORIGIN, 'r1', ['s1', 's2', 's3'])).toEqual({ stepIds: ['s2'], imageStepIds: ['s3'] });
    expect(await t.requests[0]!.json()).toEqual({ stepIds: ['s1', 's2', 's3'] });
    expect(await t.api.completeSteps(ORIGIN, 'r1', ['s1', 's2', 's3'])).toBeUndefined();
  });

  it('reads how long a busy server asks to wait', async () => {
    const t = setup([() => new Response(JSON.stringify({ title: 'Too many requests' }), { status: 429, headers: { 'Retry-After': '12' } })]);
    await expect(t.api.me(ORIGIN)).rejects.toMatchObject({ status: 429, transient: true, retryAfterMs: 12_000 });
  });

  it('stops a request when the upload is discarded', async () => {
    const controller = new AbortController();
    const auth = { accessToken: async () => 'token' } as unknown as Auth;
    const api = new NabuApi(auth, async (_input, init) => {
      controller.abort();
      init?.signal?.throwIfAborted();
      return new Response(null, { status: 204 });
    });
    await expect(api.getRecording(ORIGIN, 'r1', controller.signal)).rejects.toBeInstanceOf(UploadAborted);
  });

  it('reports a token that could not be refreshed (the server is down) as worth retrying, not as signed out', async () => {
    const auth = { accessToken: async () => { throw new TypeError('Failed to fetch'); } } as unknown as Auth;
    await expect(new NabuApi(auth, async () => new Response()).me(ORIGIN)).rejects.toMatchObject({ status: 0, transient: true });
  });

  it('treats network failures and server errors as transient', async () => {
    const t = setup([() => problem(503, { title: 'Unavailable' })]);
    await expect(t.api.me(ORIGIN)).rejects.toMatchObject({ status: 503, transient: true });
    await expect(t.api.me(ORIGIN)).rejects.toMatchObject({ status: 0, transient: true });
    expect(new ApiError(429, 'x').transient).toBe(true);
    expect(new ApiError(404, 'x').transient).toBe(false);
  });
});
