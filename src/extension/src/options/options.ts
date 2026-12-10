import '../shared/browser';
import { normaliseServer } from '../background/settings';
import { t, localise, words } from '../shared/i18n';
import { element, getStatus, send, show } from '../shared/messaging';
import type { CommandMessage, PersonalStatus, Status } from '../shared/protocol';
import { parseSiteList } from '../shared/sites';
import { applyColourMode } from '../shared/theme';

/**
 * CAP-25 and SEC-09: choose the server, sign in with PKCE, choose the workspace. ADM-08: a server the organisation set
 * cannot be changed, unless the organisation unlocked it. CAP-16 and PRV-04: the person's own blocked and allowed sites
 * and strict mode, next to what the organisation and the workspace already require.
 */

localise(document);

/** The server's setting for the extension's redirect address (ADR 0010): a name in its configuration, never translated. */
const REDIRECT_SETTING = 'Authentication__Extension__RedirectUris__0';

function message(text: string | undefined, kind: 'danger' | 'success' = 'danger'): void {
  const box = element('message');
  box.textContent = text ?? '';
  box.className = `alert alert-${kind}${text ? '' : ' d-none'}`;
}

function render(status: Status): void {
  const managed = status.managedServer;
  // ADM-08 (ADR 0082): with lockServerUrl false the organisation's server is only suggested, and nothing is locked.
  const locked = managed !== undefined && status.managedServerUnlocked !== true;
  const list = element('servers');
  list.replaceChildren(...status.servers.map((origin) => {
    const item = document.createElement('li');
    item.className = 'list-group-item d-flex align-items-center gap-2';
    const radio = document.createElement('input');
    radio.type = 'radio';
    radio.name = 'server';
    radio.className = 'form-check-input mt-0';
    radio.id = `server-${btoa(origin)}`;
    radio.checked = status.server?.origin === origin;
    radio.disabled = locked && origin !== managed;
    radio.addEventListener('change', () => void run({ kind: 'nabu/use-server', origin }));
    const label = document.createElement('label');
    label.htmlFor = radio.id;
    label.className = 'flex-fill';
    label.textContent = origin;
    item.append(radio, label);
    if (!locked) {
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'btn btn-link btn-sm text-danger p-0';
      remove.textContent = t('remove');
      remove.setAttribute('aria-label', t('removeServer', origin));
      remove.addEventListener('click', () => void run({ kind: 'nabu/remove-server', origin }));
      item.append(remove);
    }

    return item;
  }));

  // ADM-08: the organisation's server is the only one (or, unlocked, the one suggested); it is connected once the
  // browser lets Nabu reach it.
  show('managed-server', managed !== undefined);
  element('managed-badge').textContent = locked ? t('managedBadge') : t('suggestedBadge');
  element('managed-server-note').textContent = locked ? t('managedServerNote') : t('suggestedServerNote');
  show('server-help', !locked);
  show('add-server', !locked);
  const connect = element<HTMLButtonElement>('connect-managed');
  show('connect-managed', managed !== undefined && !status.servers.includes(managed));
  if (managed) {
    connect.textContent = t('connectManaged', managed);
    connect.dataset['origin'] = managed;
  }

  const server = status.server;
  show('account-section', server !== undefined);
  show('signed-out', !server?.signedIn);
  show('signed-in', server?.signedIn === true);
  if (server?.signedIn) {
    element('user-name').textContent = server.user?.name ?? '';
    element('user-email').textContent = server.problem === undefined ? server.user?.email ?? '' : words(server.problem);
    const select = element<HTMLSelectElement>('workspace');
    select.replaceChildren(...server.workspaces.map((w) => {
      const option = document.createElement('option');
      option.value = w.id;
      option.textContent = t('workspaceWithRole', w.name, roleName(w.role));
      option.selected = w.id === server.workspaceId;
      return option;
    }));
  }

  if (server?.colourMode) {
    applyColourMode(server.colourMode);
  }

  element('redirect-setting').textContent = `${REDIRECT_SETTING}=${status.redirectUri}`;
}

/** A role in a workspace (the server's WorkspaceRole) in the browser's language; one this version does not know as it is. */
function roleName(role: string): string {
  const names: Record<string, () => string> = {
    Owner: () => t('roleOwner'),
    Admin: () => t('roleAdmin'),
    Editor: () => t('roleEditor'),
    Viewer: () => t('roleViewer'),
    Guest: () => t('roleGuest'),
  };
  return names[role]?.() ?? role;
}

/** CAP-16 and PRV-04: the person's own settings, and what the organisation and the workspace already require. */
function renderPersonal(personal: PersonalStatus, fill: boolean): void {
  const strict = element<HTMLInputElement>('strict-mode');
  const required = personal.managed.strictMode ? t('strictRequiredOrganisation') : personal.workspaceStrict ? t('strictRequiredWorkspace') : '';
  strict.checked = required !== '' || personal.strictMode;
  strict.disabled = required !== '';
  element('strict-required').textContent = required;

  if (fill) {
    element<HTMLTextAreaElement>('blocked-sites').value = personal.blockedSites.join('\n');
    element<HTMLTextAreaElement>('allowed-sites').value = personal.allowedSites.join('\n');
    element<HTMLInputElement>(personal.sidePanelAddress === 'page' ? 'side-panel-page' : 'side-panel-host').checked = true;
  }

  const list = (sites: string[]): string | undefined => (sites.length > 0 ? sites.join(', ') : undefined);
  const also = (organisation: string | undefined, workspace: string | undefined, messages: [string, string]): string =>
    [organisation && messages[0], workspace && messages[1]].filter(Boolean).join(' ');
  const blockedByOrganisation = list(personal.managed.blockedSites);
  const blockedByWorkspace = list(personal.workspaceBlockedSites);
  element('blocked-also').textContent = also(blockedByOrganisation, blockedByWorkspace, [
    t('alsoBlockedOrganisation', blockedByOrganisation ?? ''),
    t('alsoBlockedWorkspace', blockedByWorkspace ?? ''),
  ]);
  const allowedByOrganisation = list(personal.managed.allowedSites);
  const allowedByWorkspace = list(personal.workspaceAllowedSites);
  element('allowed-also').textContent = also(allowedByOrganisation, allowedByWorkspace, [
    t('alsoAllowedOrganisation', allowedByOrganisation ?? ''),
    t('alsoAllowedWorkspace', allowedByWorkspace ?? ''),
  ]);
}

async function refresh(): Promise<void> {
  try {
    render(await getStatus());
  } catch (error) {
    message((error as Error).message);
  }
}

async function run(command: CommandMessage, success?: string): Promise<boolean> {
  message(undefined);
  try {
    await send(command);
    if (success) {
      message(success, 'success');
    }

    return true;
  } catch (error) {
    message((error as Error).message);
    return false;
  } finally {
    await refresh();
  }
}

/** Asks the browser to let Nabu reach the server (straight from the click: it shows its prompt only then), then adds it. */
async function connect(origin: string, input?: HTMLInputElement): Promise<void> {
  const granted = await chrome.permissions.request({ origins: [`${origin}/*`] });
  if (!granted) {
    message(t('needsServerPermission'));
    return;
  }

  if (await run({ kind: 'nabu/add-server', origin }, t('connected', origin)) && input) {
    input.value = '';
  }
}

element<HTMLFormElement>('add-server').addEventListener('submit', (event) => {
  event.preventDefault();
  const input = element<HTMLInputElement>('server-url');
  let origin: string;
  try {
    origin = normaliseServer(input.value);
  } catch (error) {
    message((error as Error).message);
    return;
  }

  void connect(origin, input);
});

element('connect-managed').addEventListener('click', (event) => {
  const origin = (event.currentTarget as HTMLElement).dataset['origin'];
  if (origin) {
    void connect(origin);
  }
});

element<HTMLFormElement>('privacy-form').addEventListener('submit', (event) => {
  event.preventDefault();
  const blocked = parseSiteList(element<HTMLTextAreaElement>('blocked-sites').value);
  const allowed = parseSiteList(element<HTMLTextAreaElement>('allowed-sites').value);
  const invalid = [...blocked.invalid, ...allowed.invalid];
  if (invalid.length > 0) {
    message(t('notSites', invalid.join(', ')));
    return;
  }

  const strict = element<HTMLInputElement>('strict-mode');
  void (async () => {
    message(undefined);
    try {
      const sidePanelAddress = element<HTMLInputElement>('side-panel-page').checked ? 'page' : 'host';
      const personal = await send<PersonalStatus>({ kind: 'nabu/save-personal', strictMode: strict.disabled ? false : strict.checked, blockedSites: blocked.sites, allowedSites: allowed.sites, sidePanelAddress });
      renderPersonal(personal, true);
      message(t('privacySaved'), 'success');
    } catch (error) {
      message((error as Error).message);
    }
  })();
});

element('sign-in').addEventListener('click', () => void run({ kind: 'nabu/sign-in' }, t('signedIn')).then(() => loadPersonal()));
element('sign-out').addEventListener('click', () => void run({ kind: 'nabu/sign-out' }, t('signedOut')));
element<HTMLSelectElement>('workspace').addEventListener('change', (event) => {
  void run({ kind: 'nabu/select-workspace', workspaceId: (event.target as HTMLSelectElement).value }).then(() => loadPersonal());
});
element('copy').addEventListener('click', () => {
  void navigator.clipboard.writeText(element('redirect-setting').textContent ?? '').then(() => message(t('copied'), 'success'));
});

async function loadPersonal(): Promise<void> {
  try {
    renderPersonal(await send<PersonalStatus>({ kind: 'nabu/personal' }), true);
  } catch (error) {
    message((error as Error).message);
  }
}

void refresh();
void loadPersonal();
