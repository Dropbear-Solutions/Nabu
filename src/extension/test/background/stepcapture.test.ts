// @vitest-environment node
import { beforeEach, describe as group, expect, it } from 'vitest';
import type { CaptureTarget } from '../../src/background/capture';
import { NO_RULES, type RecordingRules } from '../../src/background/policy';
import type { TabInfo } from '../../src/background/recorder';
import { StepCapture, type CaptureSender, type StepCapturePort } from '../../src/background/stepcapture';
import type { BridgeCaptureMessage, BridgeResultMessage } from '../../src/shared/protocol';
import { MemoryStore } from '../helpers';

/**
 * EDT-10 (ADR 0076): "Capture for step N" in the guide editor. Only the top page of a server the extension knows and
 * is signed in to can ask; nothing is captured until the person chooses a tab in the extension's own window; the
 * screenshot follows the workspace's rules and goes back only to the editor that asked.
 */
const SERVER = 'https://nabu.example.com';
const WORKSPACE = '0b4f7f5e-1111-4c1d-9e7a-5d3c2b1a0f9e';
const strict: RecordingRules = { ...NO_RULES, strict: true, sites: { blocked: ['*.bank.example'], allowed: [] } };

let t: Awaited<ReturnType<typeof setup>>;

function setup() {
  const tabs = new Map<number, TabInfo>([
    [1, { id: 1, windowId: 10, url: `${SERVER}/guides/42/edit`, title: 'Edit guide' }],
    [2, { id: 2, windowId: 10, url: 'https://app.example.com/expenses', title: 'Expenses' }],
    [3, { id: 3, windowId: 11, url: 'https://online.bank.example/accounts', title: 'Bank' }],
    [4, { id: 4, windowId: 12, url: 'https://app.example.com/private', title: 'Private', incognito: true }],
    [5, { id: 5, windowId: 10, url: 'chrome://settings/', title: 'Settings' }],
  ]);
  const calls: string[] = [];
  const replies: [number, BridgeResultMessage][] = [];
  const captured: CaptureTarget[] = [];
  const session = new MemoryStore();
  let signedIn = true;
  let recording = false;
  let captureFails = false;
  const port: StepCapturePort = {
    getTab: async (id) => tabs.get(id),
    allTabs: async () => [...tabs.values()],
    openChooser: async (token) => (calls.push(`open ${token}`), 99),
    closeWindow: async (id) => void calls.push(`close ${id}`),
    showTab: async (id, windowId) => void calls.push(`show ${id} in ${windowId}`),
    inject: async (id, rules) => void calls.push(`inject ${id}${rules.strict ? ' strict' : ''}`),
    detach: async (id) => void calls.push(`detach ${id}`),
    capture: async (target) => {
      if (captureFails) {
        throw new Error('no');
      }

      captured.push(target);
      return 'data:image/png;base64,AAAA';
    },
    reply: async (id, message) => void replies.push([id, message]),
    sleep: async () => undefined,
  };
  const capture = new StepCapture(port, session, {
    servers: async () => [SERVER],
    signedIn: async () => signedIn,
    rules: async () => strict,
    recording: async () => recording,
    newToken: () => 'token-1',
  });
  const editor: CaptureSender = { tabId: 1, windowId: 10, frameId: 0, url: `${SERVER}/guides/42/edit`, incognito: false };
  const ask = (extra: Partial<BridgeCaptureMessage> = {}, sender: Partial<CaptureSender> = {}) =>
    capture.request({ ...editor, ...sender }, { kind: 'nabu/bridge-capture', requestId: 'r-1', workspaceId: WORKSPACE, step: 3, ...extra });
  return {
    capture, tabs, calls, replies, captured, session, ask,
    signOut: () => (signedIn = false),
    startRecording: () => (recording = true),
    failCaptures: () => (captureFails = true),
  };
}

beforeEach(() => {
  t = setup();
});

group('asking (EDT-10)', () => {
  it('tells a page of the server whether the extension is signed in to it, and any other page no', async () => {
    expect(await t.capture.hello(`${SERVER}/guides/42/edit`)).toEqual({ signedIn: true });
    expect(await t.capture.hello('https://evil.example/')).toEqual({ signedIn: false });
    t.signOut();
    expect(await t.capture.hello(`${SERVER}/`)).toEqual({ signedIn: false });
  });

  it('opens the chooser for the editor of a server it is signed in to, and captures nothing yet', async () => {
    await t.ask();
    expect(t.calls).toEqual(['open token-1']);
    expect(t.captured).toEqual([]);
    expect(t.session.items.get('stepCapture')).toMatchObject({ requestId: 'r-1', origin: SERVER, workspaceId: WORKSPACE, step: 3, tabId: 1, chooserWindowId: 99 });
  });

  it('refuses pages of other sites, frames, odd requests, and servers it is not signed in to', async () => {
    await expect(t.ask({}, { url: 'https://evil.example/guides/42/edit' })).rejects.toThrow(/cannot ask/);
    await expect(t.ask({}, { frameId: 3 })).rejects.toThrow(/cannot ask/);
    await expect(t.ask({ requestId: '<script>' })).rejects.toThrow(/cannot ask/);
    await expect(t.ask({ workspaceId: 'w1' })).rejects.toThrow(/cannot ask/);
    await expect(t.ask({ step: 0 })).rejects.toThrow(/cannot ask/);
    t.signOut();
    await expect(t.ask()).rejects.toThrow(/Sign in to nabu.example.com/);
    expect(t.calls).toEqual([]);
  });

  it('waits for a recording being made to finish', async () => {
    t.startRecording();
    await expect(t.ask()).rejects.toThrow(/Finish the recording/);
  });
});

group('choosing a tab (EDT-10)', () => {
  beforeEach(async () => {
    await t.ask();
    t.calls.length = 0;
  });

  it('offers the person’s web tabs of the same kind but the editor, with sites never recorded shown but not allowed', async () => {
    const choices = await t.capture.choices('token-1');
    expect(choices).toEqual({
      server: 'nabu.example.com',
      step: 3,
      tabs: [
        { id: 2, title: 'Expenses', host: 'app.example.com', allowed: true },
        { id: 3, title: 'Bank', host: 'online.bank.example', allowed: false },
      ],
    });
    await expect(t.capture.choices('another')).rejects.toThrow(/has ended/);
  });

  it('shows the chosen tab, captures it with the workspace’s rules, gives the editor the picture and brings it back', async () => {
    await t.capture.choose('token-1', 2);
    expect(t.captured).toEqual([{ tabId: 2, windowId: 10, rules: strict }]);
    expect(t.calls).toEqual(['show 2 in 10', 'inject 2 strict', 'detach 2', 'show 1 in 10', 'close 99']);
    expect(t.replies).toEqual([[1, { kind: 'nabu/bridge-result', requestId: 'r-1', image: 'data:image/png;base64,AAAA' }]]);
    expect(t.session.items.has('stepCapture')).toBe(false);
  });

  it('never captures a site never recorded, a private tab for a normal editor, or a browser page', async () => {
    await expect(t.capture.choose('token-1', 3)).rejects.toThrow(/does not take screenshots of this site/);
    await expect(t.capture.choose('token-1', 4)).rejects.toThrow(/cannot be captured/);
    await expect(t.capture.choose('token-1', 5)).rejects.toThrow(/cannot be captured/);
    await expect(t.capture.choose('token-1', 1)).rejects.toThrow(/cannot be captured/);
    expect(t.captured).toEqual([]);
    expect(t.replies).toEqual([]);
  });

  it('keeps the request open when the capture fails, so another tab can be chosen', async () => {
    t.failCaptures();
    await expect(t.capture.choose('token-1', 2)).rejects.toThrow(/could not be captured/);
    expect(t.calls).toContain('detach 2');
    expect(t.replies).toEqual([]);
    expect(t.session.items.has('stepCapture')).toBe(true);
  });

  it('gives the screenshot only to the editor’s tab while it still shows the server', async () => {
    t.tabs.set(1, { ...t.tabs.get(1)!, url: 'https://evil.example/' });
    await t.capture.choose('token-1', 2);
    expect(t.replies).toEqual([]);
    expect(t.calls).not.toContain('show 1 in 10');
  });

  it('tells the editor nothing was captured when the person cancels or closes the window', async () => {
    await t.capture.cancel('token-1');
    expect(t.replies).toEqual([[1, { kind: 'nabu/bridge-result', requestId: 'r-1', failed: 'cancelled' }]]);
    expect(t.calls).toContain('close 99');

    await t.ask({ requestId: 'r-2' });
    t.calls.length = 0;
    await t.capture.onWindowRemoved(99);
    expect(t.replies.at(-1)).toEqual([1, { kind: 'nabu/bridge-result', requestId: 'r-2', failed: 'cancelled' }]);
    expect(t.calls).not.toContain('close 99');
    expect(t.session.items.has('stepCapture')).toBe(false);
  });

  it('ends an earlier request when the editor asks again, and the chooser when the editor’s tab closes', async () => {
    await t.ask({ requestId: 'r-2' });
    expect(t.replies).toEqual([[1, { kind: 'nabu/bridge-result', requestId: 'r-1', failed: 'cancelled' }]]);
    t.calls.length = 0;
    await t.capture.onTabRemoved(1);
    expect(t.calls).toEqual(['close 99']);
    expect(t.session.items.has('stepCapture')).toBe(false);
  });
});
