import { afterEach, describe as group, expect, it, vi } from 'vitest';
import { ApiError } from '../../src/background/api';
import { RecorderError } from '../../src/background/recorder';
import { LocalisedError, msg, useMessages, words } from '../../src/shared/i18n';
import { failure, send } from '../../src/shared/messaging';
import type { Reply } from '../../src/shared/protocol';

/**
 * L10N-01: an error crosses from the service worker to the page that shows it as its message's key and substitutions,
 * and the page puts it into words in the browser's language. A stand-in language marks each message it finds.
 */
const standIn = (key: string, substitutions: string | string[] = []): string => (key.startsWith('error') ? `⟦${key}:${[substitutions].flat().join('|')}⟧` : '');

function answering(reply: Reply<unknown> | undefined): void {
  vi.stubGlobal('chrome', { runtime: { sendMessage: async () => reply } });
}

afterEach(() => vi.unstubAllGlobals());

group('errors from the service worker (L10N-01)', () => {
  it('send their wording, and the words the service worker put them in', () => {
    expect(failure(new RecorderError(msg('errorNotRecording')))).toEqual({ ok: false, error: 'Nothing is being recorded.', wording: { key: 'errorNotRecording' } });
    expect(failure(new ApiError(0, msg('errorHttpStatus', 502)))).toEqual({ ok: false, error: 'The server answered HTTP 502.', wording: { key: 'errorHttpStatus', substitutions: ['502'] } });
  });

  it('send what the server said, and an error of the browser’s own, as they are', () => {
    expect(failure(new ApiError(403, 'Viewers cannot record.'))).toEqual({ ok: false, error: 'Viewers cannot record.', wording: 'Viewers cannot record.' });
    expect(failure(new Error('No tab with id: 7.'))).toEqual({ ok: false, error: 'No tab with id: 7.' });
    expect(failure('nothing useful')).toEqual({ ok: false, error: 'Something went wrong.', wording: { key: 'errorSomethingWentWrong' } });
  });

  it('are put into words by the page that shows them', async () => {
    useMessages(standIn);
    answering(failure(new LocalisedError(msg('errorSignInServer', 503))));
    await expect(send({ kind: 'nabu/sign-in' })).rejects.toThrow('⟦errorSignInServer:503⟧');

    answering({ ok: false, error: 'Viewers cannot record.', wording: 'Viewers cannot record.' });
    await expect(send({ kind: 'nabu/start', tabId: 1 })).rejects.toThrow('Viewers cannot record.');

    answering(undefined);
    await expect(send({ kind: 'nabu/status' })).rejects.toThrow('⟦errorNoAnswer:⟧');
  });

  it('fall back to the service worker’s words for a message the page does not have', async () => {
    answering({ ok: false, error: 'Words from the service worker.', wording: { key: 'errorFromANewerVersion' } });
    await expect(send({ kind: 'nabu/status' })).rejects.toThrow('Words from the service worker.');
    expect(words({ key: 'errorFromANewerVersion' })).toBe('errorFromANewerVersion');
  });
});
