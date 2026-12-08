// @vitest-environment node
// The service worker has no DOM: test it with the platform fetch, FormData and Blob.
import { describe as group, expect, it } from 'vitest';
import { Auth, authorizeUrl, base64Url, CLIENT_ID, parseRedirect, pkceChallenge, SignInError } from '../../src/background/auth';
import { json, MemoryStore } from '../helpers';

const ORIGIN = 'https://nabu.example.com';
const REDIRECT = 'https://abcdefghijklmnopabcdefghijklmnop.chromiumapp.org/';

group('PKCE (SEC-09)', () => {
  it('matches the RFC 7636 appendix B example', async () => {
    expect(await pkceChallenge('dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk')).toBe('E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM');
  });

  it('encodes base64url without padding', () => {
    expect(base64Url(new Uint8Array([251, 255, 191]))).toBe('-_-_');
    expect(base64Url(new Uint8Array([1]))).toBe('AQ');
  });

  it('asks for the code flow with S256 and the extension client', () => {
    const url = new URL(authorizeUrl(ORIGIN, REDIRECT, 'challenge', 'state-1'));
    expect(url.origin + url.pathname).toBe(`${ORIGIN}/connect/authorize`);
    expect(Object.fromEntries(url.searchParams)).toEqual({
      client_id: CLIENT_ID,
      redirect_uri: REDIRECT,
      response_type: 'code',
      scope: 'openid email profile offline_access nabu.api',
      code_challenge: 'challenge',
      code_challenge_method: 'S256',
      state: 'state-1',
    });
  });
});

group('parseRedirect', () => {
  it('returns the code', () => {
    expect(parseRedirect(`${REDIRECT}?code=abc&state=s1`, REDIRECT, 's1')).toBe('abc');
  });

  it('refuses another address', () => {
    expect(() => parseRedirect('https://evil.example/?code=abc&state=s1', REDIRECT, 's1')).toThrow(SignInError);
  });

  it('refuses a state that is not ours', () => {
    expect(() => parseRedirect(`${REDIRECT}?code=abc&state=other`, REDIRECT, 's1')).toThrow(/did not match/);
  });

  it('reports the server error', () => {
    expect(() => parseRedirect(`${REDIRECT}?error=access_denied&error_description=Nope&state=s1`, REDIRECT, 's1')).toThrow('Nope');
  });
});

function setup(responses: ((request: Request) => Response)[] = []) {
  const session = new MemoryStore();
  const local = new MemoryStore();
  const requests: { url: string; form: URLSearchParams }[] = [];
  let launched: string | undefined;
  let now = 1_000_000;
  const auth = new Auth({
    launchWebAuthFlow: async ({ url }) => {
      launched = url;
      const state = new URL(url).searchParams.get('state');
      return `${REDIRECT}?code=the-code&state=${state}`;
    },
    fetch: async (input, init) => {
      const request = new Request(input as URL, init);
      const form = new URLSearchParams(await request.text());
      requests.push({ url: request.url, form });
      const next = responses.shift();
      if (!next) {
        throw new Error(`Unexpected request to ${request.url}`);
      }

      return next(request);
    },
    session,
    local,
    redirectUri: REDIRECT,
    now: () => now,
  });
  return { auth, session, local, requests, launched: () => launched, advance: (ms: number) => (now += ms) };
}

group('Auth (SEC-09)', () => {
  it('exchanges the code with the verifier and stores access in session storage and refresh in local storage', async () => {
    const t = setup([() => json({ access_token: 'access-1', refresh_token: 'refresh-1', expires_in: 900 })]);
    await t.auth.signIn(ORIGIN);

    const challenge = new URL(t.launched()!).searchParams.get('code_challenge')!;
    const exchange = t.requests[0]!;
    expect(exchange.url).toBe(`${ORIGIN}/connect/token`);
    expect(exchange.form.get('grant_type')).toBe('authorization_code');
    expect(exchange.form.get('code')).toBe('the-code');
    expect(exchange.form.get('redirect_uri')).toBe(REDIRECT);
    expect(await pkceChallenge(exchange.form.get('code_verifier')!)).toBe(challenge);

    expect(t.session.dump()).toContain('access-1');
    expect(t.session.dump()).not.toContain('refresh-1');
    expect(t.local.dump()).toContain('refresh-1');
    expect(t.local.dump()).not.toContain('access-1');
    expect(await t.auth.isSignedIn(ORIGIN)).toBe(true);
    expect(await t.auth.accessToken(ORIGIN)).toBe('access-1');
  });

  it('refreshes once when two calls need a new token at the same time', async () => {
    const t = setup([
      () => json({ access_token: 'access-1', refresh_token: 'refresh-1', expires_in: 900 }),
      () => json({ access_token: 'access-2', refresh_token: 'refresh-2', expires_in: 900 }),
    ]);
    await t.auth.signIn(ORIGIN);
    t.advance(900_000);

    const [a, b] = await Promise.all([t.auth.accessToken(ORIGIN), t.auth.accessToken(ORIGIN)]);
    expect([a, b]).toEqual(['access-2', 'access-2']);
    expect(t.requests).toHaveLength(2);
    expect(t.requests[1]!.form.get('grant_type')).toBe('refresh_token');
    expect(t.requests[1]!.form.get('refresh_token')).toBe('refresh-1');
    expect(t.local.dump()).toContain('refresh-2');
  });

  it('refreshes a minute before the token expires', async () => {
    const t = setup([
      () => json({ access_token: 'access-1', refresh_token: 'refresh-1', expires_in: 900 }),
      () => json({ access_token: 'access-2', expires_in: 900 }),
    ]);
    await t.auth.signIn(ORIGIN);
    t.advance(839_000);
    expect(await t.auth.accessToken(ORIGIN)).toBe('access-1');
    t.advance(2_000);
    expect(await t.auth.accessToken(ORIGIN)).toBe('access-2');
    // The server kept the same refresh token.
    expect(t.local.dump()).toContain('refresh-1');
  });

  it('forgets the tokens when the refresh token is refused', async () => {
    const t = setup([
      () => json({ access_token: 'access-1', refresh_token: 'refresh-1' }),
      () => json({ error: 'invalid_grant' }, 400),
    ]);
    await t.auth.signIn(ORIGIN);
    expect(await t.auth.accessToken(ORIGIN, true)).toBeUndefined();
    expect(await t.auth.isSignedIn(ORIGIN)).toBe(false);
    expect(t.session.items.size + t.local.items.size).toBe(0);
  });

  it('fails sign-in when no refresh token is issued', async () => {
    const t = setup([() => json({ access_token: 'access-1' })]);
    await expect(t.auth.signIn(ORIGIN)).rejects.toThrow(SignInError);
    expect(await t.auth.isSignedIn(ORIGIN)).toBe(false);
  });

  it('revokes the refresh token when signing out', async () => {
    const t = setup([
      () => json({ access_token: 'access-1', refresh_token: 'refresh-1' }),
      () => new Response(null, { status: 200 }),
    ]);
    await t.auth.signIn(ORIGIN);
    await t.auth.signOut(ORIGIN);
    expect(t.requests[1]!.url).toBe(`${ORIGIN}/connect/revoke`);
    expect(t.requests[1]!.form.get('token')).toBe('refresh-1');
    expect(await t.auth.isSignedIn(ORIGIN)).toBe(false);
  });
});
