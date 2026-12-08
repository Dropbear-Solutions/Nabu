import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { KeyValueStore } from '../src/background/auth';

/** The extension's English messages (public/_locales/en/messages.json, ADR 0049). */
export const messages = JSON.parse(readFileSync(join(__dirname, '..', 'public', '_locales', 'en', 'messages.json'), 'utf8')) as Record<string, { message: string; placeholders?: Record<string, { content: string }> }>;

/** What chrome.i18n.getMessage does with a message and its substitutions, for tests. */
export function getMessage(key: string, substitutions: string | string[] = []): string {
  const entry = messages[key];
  if (!entry) {
    return '';
  }

  const values = Array.isArray(substitutions) ? substitutions : [substitutions];
  return entry.message.replace(/\$([A-Za-z0-9_]+)\$/g, (_, name: string) => {
    const content = entry.placeholders?.[name.toLowerCase()]?.content ?? '';
    return content.replace(/\$(\d)/g, (__, n: string) => values[Number(n) - 1] ?? '');
  });
}

/** chrome.storage stand-in. */
export class MemoryStore implements KeyValueStore {
  readonly items = new Map<string, unknown>();

  get(key: string): Promise<Record<string, unknown>> {
    return Promise.resolve(this.items.has(key) ? { [key]: structuredClone(this.items.get(key)) } : {});
  }

  set(items: Record<string, unknown>): Promise<void> {
    for (const [key, value] of Object.entries(items)) {
      if (value === undefined) {
        this.items.delete(key);
      } else {
        this.items.set(key, structuredClone(value));
      }
    }

    return Promise.resolve();
  }

  remove(key: string | string[]): Promise<void> {
    for (const k of Array.isArray(key) ? key : [key]) {
      this.items.delete(k);
    }

    return Promise.resolve();
  }

  dump(): string {
    return JSON.stringify([...this.items.entries()]);
  }
}

export function json(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

export function problem(status: number, body: Record<string, unknown>): Response {
  return new Response(JSON.stringify({ status, ...body }), { status, headers: { 'Content-Type': 'application/problem+json' } });
}

/** Lets queued promise callbacks run. */
export async function settle(times = 10): Promise<void> {
  for (let i = 0; i < times; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
}
