import { LocalisedError, msg } from '../shared/i18n';
import type { SidePanelAddress } from '../shared/protocol';
import { cleanSites } from '../shared/sites';
import type { KeyValueStore } from './auth';
import type { PersonalSettings } from './policy';

/**
 * CAP-25: the servers this extension knows, the one in use, and the workspace chosen on each. CAP-16 and PRV-04: the
 * person's own blocked and allowed sites and whether they always record in strict mode.
 */
export class Settings {
  constructor(private readonly local: KeyValueStore) {}

  /** CAP-16 and PRV-04 (ADR 0047): the person's own settings; they can only make recording stricter. */
  async personal(): Promise<PersonalSettings> {
    const stored = (await this.local.get('personal'))['personal'] as Partial<PersonalSettings> | undefined;
    return {
      strictMode: stored?.strictMode === true,
      blockedSites: cleanSites(stored?.blockedSites),
      allowedSites: cleanSites(stored?.allowedSites),
    };
  }

  async setPersonal(settings: PersonalSettings): Promise<void> {
    await this.local.set({
      personal: {
        strictMode: settings.strictMode,
        blockedSites: cleanSites(settings.blockedSites),
        allowedSites: cleanSites(settings.allowedSites),
      } satisfies PersonalSettings,
    });
  }

  /** GUI-01 (ADR 0076): what the side panel sends to find a page's guides; only the host name unless the person chose. */
  async sidePanelAddress(): Promise<SidePanelAddress> {
    return (await this.local.get('sidePanelAddress'))['sidePanelAddress'] === 'page' ? 'page' : 'host';
  }

  async setSidePanelAddress(value: SidePanelAddress): Promise<void> {
    await this.local.set({ sidePanelAddress: value === 'page' ? 'page' : 'host' });
  }

  async servers(): Promise<string[]> {
    return ((await this.local.get('servers'))['servers'] as string[] | undefined) ?? [];
  }

  async activeServer(): Promise<string | undefined> {
    const value = (await this.local.get('activeServer'))['activeServer'] as string | undefined;
    return value && (await this.servers()).includes(value) ? value : undefined;
  }

  async addServer(origin: string): Promise<void> {
    const servers = await this.servers();
    if (!servers.includes(origin)) {
      servers.push(origin);
    }

    await this.local.set({ servers, activeServer: origin });
  }

  async removeServer(origin: string): Promise<void> {
    const servers = (await this.servers()).filter((s) => s !== origin);
    const active = await this.activeServer();
    await this.local.set({ servers, activeServer: active === origin ? servers[0] : active });
    await this.local.remove(`workspace:${origin}`);
  }

  async useServer(origin: string): Promise<void> {
    if ((await this.servers()).includes(origin)) {
      await this.local.set({ activeServer: origin });
    }
  }

  async workspace(origin: string): Promise<string | undefined> {
    return (await this.local.get(`workspace:${origin}`))[`workspace:${origin}`] as string | undefined;
  }

  async setWorkspace(origin: string, workspaceId: string | undefined): Promise<void> {
    if (workspaceId) {
      await this.local.set({ [`workspace:${origin}`]: workspaceId });
    } else {
      await this.local.remove(`workspace:${origin}`);
    }
  }
}

/**
 * Normalises what a person typed into a server origin: https only, except http on the loopback address for
 * development. Paths are ignored: Nabu runs at the root of its address (PublicBaseUrl).
 */
export function normaliseServer(input: string): string {
  const text = input.trim();
  let url: URL;
  try {
    url = new URL(/^[a-z][a-z0-9+.-]*:\/\//i.test(text) ? text : `https://${text}`);
  } catch {
    throw new LocalisedError(msg('errorNotAddress'));
  }

  const loopback = url.hostname === 'localhost' || url.hostname === '127.0.0.1' || url.hostname === '[::1]';
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) {
    throw new LocalisedError(msg('errorHttpsOnly'));
  }

  if (url.username || url.password) {
    throw new LocalisedError(msg('errorAddressWithPassword'));
  }

  return url.origin;
}
