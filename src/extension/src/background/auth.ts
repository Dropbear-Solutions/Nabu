import { LocalisedError, msg } from '../shared/i18n';

/**
 * SEC-09: sign-in with OpenID Connect authorization code + PKCE through chrome.identity.launchWebAuthFlow. The
 * person signs in on the server's own login page (password or "Sign in with Microsoft"); the extension never sees a
 * password. The access token lives in chrome.storage.session (memory, cleared when the browser closes), the refresh
 * token in chrome.storage.local.
 */

export const CLIENT_ID = 'nabu-extension';
export const SCOPES = 'openid email profile offline_access nabu.api';

/** Refresh this long before the access token expires. */
const EXPIRY_SKEW_MS = 60_000;

export interface KeyValueStore {
  get(key: string): Promise<Record<string, unknown>>;
  set(items: Record<string, unknown>): Promise<void>;
  remove(key: string | string[]): Promise<void>;
}

export interface AuthDependencies {
  launchWebAuthFlow: (details: { url: string; interactive: boolean }) => Promise<string | undefined>;
  fetch: typeof fetch;
  session: KeyValueStore;
  local: KeyValueStore;
  redirectUri: string;
  now?: () => number;
}

interface StoredAccessToken {
  token: string;
  expiresAt: number;
}

interface TokenResponse {
  access_token?: string;
  refresh_token?: string;
  expires_in?: number;
  error?: string;
  error_description?: string;
}

/** Why signing in did not work, for the person (L10N-01): the extension's words, or the server's own description. */
export class SignInError extends LocalisedError {}

export function base64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const byte of bytes) {
    binary += String.fromCharCode(byte);
  }

  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export function randomString(byteCount = 32): string {
  return base64Url(crypto.getRandomValues(new Uint8Array(byteCount)));
}

/** RFC 7636 S256: BASE64URL(SHA-256(verifier)). */
export async function pkceChallenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier));
  return base64Url(new Uint8Array(digest));
}

export function authorizeUrl(origin: string, redirectUri: string, challenge: string, state: string): string {
  const url = new URL('/connect/authorize', origin);
  url.search = new URLSearchParams({
    client_id: CLIENT_ID,
    redirect_uri: redirectUri,
    response_type: 'code',
    scope: SCOPES,
    code_challenge: challenge,
    code_challenge_method: 'S256',
    state,
  }).toString();
  return url.toString();
}

/** The code from the redirect, after checking it answers our own request (state) and comes back to our URI. */
export function parseRedirect(redirect: string, redirectUri: string, expectedState: string): string {
  if (!redirect.startsWith(redirectUri)) {
    throw new SignInError(msg('errorSignInWrongAddress'));
  }

  const parameters = new URL(redirect).searchParams;
  if (parameters.get('state') !== expectedState) {
    throw new SignInError(msg('errorSignInMismatch'));
  }

  const error = parameters.get('error');
  if (error) {
    throw new SignInError(parameters.get('error_description') ?? msg('errorSignInFailed', error));
  }

  const code = parameters.get('code');
  if (!code) {
    throw new SignInError(msg('errorSignInNoCode'));
  }

  return code;
}

export class Auth {
  private readonly now: () => number;
  private refreshing = new Map<string, Promise<string | undefined>>();

  constructor(private readonly deps: AuthDependencies) {
    this.now = deps.now ?? (() => Date.now());
  }

  /** Opens the server's sign-in page and stores the tokens. */
  async signIn(origin: string): Promise<void> {
    const verifier = randomString(48);
    const state = randomString(16);
    const url = authorizeUrl(origin, this.deps.redirectUri, await pkceChallenge(verifier), state);
    let redirect: string | undefined;
    try {
      redirect = await this.deps.launchWebAuthFlow({ url, interactive: true });
    } catch (error) {
      throw new SignInError(msg('errorSignInCancelledOrUnreachable', (error as Error).message));
    }

    if (!redirect) {
      throw new SignInError(msg('errorSignInCancelled'));
    }

    const code = parseRedirect(redirect, this.deps.redirectUri, state);
    const tokens = await this.tokenRequest(origin, {
      grant_type: 'authorization_code',
      code,
      redirect_uri: this.deps.redirectUri,
      client_id: CLIENT_ID,
      code_verifier: verifier,
    });
    if (!tokens.access_token || !tokens.refresh_token) {
      throw new SignInError(tokens.error_description ?? msg('errorSignInNoTokens'));
    }

    await this.store(origin, tokens.access_token, tokens.refresh_token, tokens.expires_in);
  }

  /** A valid access token, refreshed if needed; undefined when the person must sign in again. */
  async accessToken(origin: string, forceRefresh = false): Promise<string | undefined> {
    if (!forceRefresh) {
      const stored = (await this.deps.session.get(accessKey(origin)))[accessKey(origin)] as StoredAccessToken | undefined;
      if (stored && stored.expiresAt - EXPIRY_SKEW_MS > this.now()) {
        return stored.token;
      }
    }

    // One refresh at a time: refresh tokens are single-use, so two parallel refreshes would sign the person out.
    let pending = this.refreshing.get(origin);
    if (!pending) {
      pending = this.refresh(origin).finally(() => this.refreshing.delete(origin));
      this.refreshing.set(origin, pending);
    }

    return pending;
  }

  async isSignedIn(origin: string): Promise<boolean> {
    return (await this.deps.local.get(refreshKey(origin)))[refreshKey(origin)] !== undefined;
  }

  /** Revokes the refresh token on the server (best effort) and forgets both tokens. */
  async signOut(origin: string): Promise<void> {
    const refresh = (await this.deps.local.get(refreshKey(origin)))[refreshKey(origin)] as string | undefined;
    await this.forget(origin);
    if (refresh) {
      try {
        await this.deps.fetch(new URL('/connect/revoke', origin), {
          method: 'POST',
          headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
          body: new URLSearchParams({ client_id: CLIENT_ID, token: refresh, token_type_hint: 'refresh_token' }),
        });
      } catch {
        // Offline: the token expires on its own.
      }
    }
  }

  async forget(origin: string): Promise<void> {
    await this.deps.session.remove(accessKey(origin));
    await this.deps.local.remove(refreshKey(origin));
  }

  private async refresh(origin: string): Promise<string | undefined> {
    const refreshToken = (await this.deps.local.get(refreshKey(origin)))[refreshKey(origin)] as string | undefined;
    if (!refreshToken) {
      return undefined;
    }

    const tokens = await this.tokenRequest(origin, { grant_type: 'refresh_token', refresh_token: refreshToken, client_id: CLIENT_ID });
    if (!tokens.access_token) {
      // invalid_grant: revoked, expired, password changed. The person must sign in again.
      await this.forget(origin);
      return undefined;
    }

    await this.store(origin, tokens.access_token, tokens.refresh_token ?? refreshToken, tokens.expires_in);
    return tokens.access_token;
  }

  private async tokenRequest(origin: string, form: Record<string, string>): Promise<TokenResponse> {
    const response = await this.deps.fetch(new URL('/connect/token', origin), {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded', Accept: 'application/json' },
      body: new URLSearchParams(form),
    });
    if (response.status >= 500) {
      throw new SignInError(msg('errorSignInServer', response.status));
    }

    return (await response.json()) as TokenResponse;
  }

  /** The access token lives only in session storage (cleared when the browser closes); the refresh token in local storage. */
  private async store(origin: string, accessToken: string, refreshToken: string, expiresIn: number | undefined): Promise<void> {
    const expiresAt = this.now() + (expiresIn ?? 300) * 1000;
    await this.deps.session.set({ [accessKey(origin)]: { token: accessToken, expiresAt } satisfies StoredAccessToken });
    await this.deps.local.set({ [refreshKey(origin)]: refreshToken });
  }
}

function accessKey(origin: string): string {
  return `access:${origin}`;
}

function refreshKey(origin: string): string {
  return `refresh:${origin}`;
}
