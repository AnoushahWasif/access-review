// @vitest-environment node
import { vi } from 'vitest';
import { generateOrg } from './generate.ts';
import { loadOrg, tokenOf } from './load.ts';
import { ApiFailure, Session } from './session.ts';
import { base32Decode, nextTotp, totp, totpStep } from './totp.ts';

/** Base32 for test keys, so no key-shaped literal sits in the source for secret scanners to flag. */
function base32(bytes: Buffer): string {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const byte of bytes) bits += byte.toString(2).padStart(8, '0');
  return (bits.match(/.{1,5}/g) ?? []).map((chunk) => alphabet[parseInt(chunk.padEnd(5, '0'), 2)]).join('');
}

// RFC 6238's published test key: the ASCII bytes "12345678901234567890".
const rfcKey = base32(Buffer.from('12345678901234567890'));

test('TOTP matches the RFC 6238 SHA-1 test vectors', () => {
  const secret = rfcKey;
  expect(totp(secret, new Date(59_000))).toBe('287082');
  expect(totp(secret, new Date(1_111_111_109_000))).toBe('081804');
  expect(totp(secret, new Date(2_000_000_000_000))).toBe('279037');
  expect(base32Decode('gezd gnbv').toString()).toBe('12345');
  expect(() => base32Decode('not base32!')).toThrow('Not a base32 key.');
});

test('the next code waits for a step after the used one, and not when one has already started', async () => {
  vi.useFakeTimers();
  try {
    vi.setSystemTime(new Date(1_000_000 * 30_000 + 12_000));
    const waits: number[] = [];
    const sleep = (ms: number) => {
      waits.push(ms);
      vi.setSystemTime(Date.now() + ms);
      return Promise.resolve();
    };

    const fresh = await nextTotp(rfcKey, 1_000_000, sleep);
    expect(fresh.step).toBe(1_000_001);
    expect(fresh.code).toBe(totp(rfcKey, new Date(1_000_001 * 30_000)));
    expect(waits).toEqual([18_050]);

    // Used a step ahead, as the seed does: two steps to wait for.
    vi.setSystemTime(new Date(1_000_000 * 30_000 + 12_000));
    waits.length = 0;
    expect((await nextTotp(rfcKey, 1_000_001, sleep)).step).toBe(1_000_002);
    expect(waits).toEqual([48_050]);

    waits.length = 0;
    expect((await nextTotp(rfcKey, 999_999, sleep)).step).toBe(1_000_002);
    expect(waits).toEqual([]);
  } finally {
    vi.useRealTimers();
  }
});

test('the token is read from after the # of a link', () => {
  expect(tokenOf('https://localhost:8443/accept#token=abc_123')).toBe('abc_123');
  expect(() => tokenOf('https://localhost:8443/accept')).toThrow('#token=');
  expect(() => tokenOf('abc_123')).toThrow('isn’t a link');
});

interface Seen {
  method: string;
  path: string;
  headers: Record<string, string>;
  body: unknown;
}

type Handler = (call: Seen) => { status: number; body?: unknown; cookies?: string[] };

function fakeServer(routes: Record<string, Handler>) {
  const seen: Seen[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init: RequestInit) => {
      const path = url.replace('https://app.test/api/v1', '');
      const call: Seen = {
        method: init.method ?? 'GET',
        path,
        headers: init.headers as Record<string, string>,
        body: typeof init.body === 'string' ? JSON.parse(init.body) : init.body,
      };
      seen.push(call);
      const route = routes[`${call.method} ${path}`] ?? Object.entries(routes).find(([k]) => new RegExp(`^${k}$`).test(`${call.method} ${path}`))?.[1];
      if (!route) {
        throw new Error(`no route for ${call.method} ${path}`);
      }
      const reply = route(call);
      const headers = new Headers({ 'Content-Type': 'application/json' });
      for (const cookie of reply.cookies ?? []) {
        headers.append('Set-Cookie', cookie);
      }
      return new Response(reply.body === undefined ? null : JSON.stringify(reply.body), { status: reply.status, headers });
    }),
  );
  return seen;
}

test('a session keeps its cookies, sends the anti-forgery token and forgets cleared cookies', async () => {
  const seen = fakeServer({
    'GET /auth/csrf': () => ({ status: 200, body: { token: 't1' }, cookies: ['__Host-ar-xsrf=x1; path=/; secure; samesite=strict; httponly'] }),
    'POST /auth/login': () => ({ status: 200, body: { status: 'signed_in' }, cookies: ['__Host-ar-session=s1; path=/; secure'] }),
    'GET /auth/me': () => ({ status: 200, body: { csrfToken: 't2' } }),
    'POST /things': () => ({ status: 200, body: {}, cookies: ['__Host-ar-session=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/'] }),
    'GET /things': () => ({ status: 200, body: [] }),
  });
  const session = new Session('https://app.test/');

  await session.signIn('a@example.test', 'pw');
  await session.post('/things', { a: 1 });
  await session.get('/things');

  expect(seen[1]?.headers['X-XSRF-TOKEN']).toBe('t1');
  expect(seen[2]?.headers.Cookie).toBe('__Host-ar-xsrf=x1; __Host-ar-session=s1');
  // After sign-in, the session's own token.
  expect(seen[3]?.headers['X-XSRF-TOKEN']).toBe('t2');
  expect(seen[4]?.headers.Cookie).toBe('__Host-ar-xsrf=x1');
});

test('a 429 is waited out and retried; other failures stop with the server’s answer', async () => {
  let calls = 0;
  fakeServer({
    'GET /slow': () => (++calls < 3 ? { status: 429 } : { status: 200, body: { ok: true } }),
    'GET /broken': () => ({ status: 409, body: { title: 'Taken' } }),
  });
  const log = vi.fn();
  const session = new Session('https://app.test', { retryDelayMs: 1, log });

  await expect(session.get('/slow')).resolves.toEqual({ ok: true });
  expect(log).toHaveBeenCalledTimes(2);
  const error = await session.get('/broken').catch((e: unknown) => e);
  expect(error).toBeInstanceOf(ApiFailure);
  expect((error as ApiFailure).status).toBe(409);
});

test('an account that needs TOTP gets a code, one that doesn’t is refused without one', async () => {
  const seen = fakeServer({
    'GET /auth/csrf': () => ({ status: 200, body: { token: 't' } }),
    'POST /auth/login': () => ({ status: 200, body: { status: 'totp_required' } }),
    'POST /auth/totp': () => ({ status: 200, body: { status: 'signed_in' } }),
    'GET /auth/me': () => ({ status: 200, body: { csrfToken: 't2' } }),
  });

  await new Session('https://app.test').signIn('a@example.test', 'pw', () => '123456');
  expect(seen.find((c) => c.path === '/auth/totp')?.body).toEqual({ code: '123456' });
  await expect(new Session('https://app.test').signIn('a@example.test', 'pw')).rejects.toThrow('needs a TOTP code');
});

test('loading goes through the API in order: admin, invitations, people, systems, campaign', async () => {
  const org = generateOrg({ today: new Date('2027-01-15T00:00:00Z'), people: 60 });
  let jobs = 0;
  let nextSystem = 0;
  let snapshotChecks = 0;
  const seen = fakeServer({
    'GET /auth/csrf': () => ({ status: 200, body: { token: 't' } }),
    'POST /invitations/preview': () => ({
      status: 200,
      body: { email: 'boss@example.test', role: 'admin', totpSecret: rfcKey, enrolment: 'sealed' },
    }),
    'POST /invitations/accept': () => ({ status: 201, body: { status: 'account_created' } }),
    'POST /auth/login': () => ({ status: 200, body: { status: 'totp_required' } }),
    'POST /auth/totp': () => ({ status: 200, body: { status: 'signed_in' } }),
    'GET /auth/me': () => ({ status: 200, body: { csrfToken: 'admin-token' } }),
    'POST /invitations': (call) => ({ status: 201, body: { link: `https://app.test/accept#token=${(call.body as { email: string }).email}` } }),
    'POST /people/import': () => ({ status: 202, body: { jobId: `j${String(++jobs)}` } }),
    'POST /systems/s\\d+/import': () => ({ status: 202, body: { jobId: `j${String(++jobs)}` } }),
    'GET /jobs/j\\d+': () => ({ status: 200, body: { status: 'succeeded', outcome: { status: 'applied', problems: [], counts: { added: 1 } } } }),
    'GET /users': () => ({ status: 200, body: org.logins.map((l, i) => ({ id: `u${String(i)}`, email: l.email.toUpperCase() })) }),
    'POST /systems': () => ({ status: 201, body: { id: `s${String(++nextSystem)}` } }),
    'POST /campaigns': () => ({ status: 202, body: { campaignId: 'c1', jobId: 'jc' } }),
    'GET /campaigns/c1': () => ({ status: 200, body: { campaign: { snapshotStatus: ++snapshotChecks < 2 ? 'pending' : 'ready' } } }),
    'POST /campaigns/c1/activate': () => ({ status: 200, body: {} }),
  });

  const before = totpStep();
  const loaded = await loadOrg({
    baseUrl: 'https://app.test',
    setupLink: 'https://app.test/accept#token=setup',
    password: 'violet tractor under nine moons',
    org,
    campaign: { name: 'Q1', dueOn: '2027-02-14' },
    pollMs: 1,
  });

  expect(loaded).toEqual({
    adminEmail: 'boss@example.test',
    adminTotpSecret: rfcKey,
    adminTotpStep: expect.any(Number) as number,
    systemIds: ['s1', 's2', 's3', 's4', 's5'],
    campaignId: 'c1',
  });
  // The admin signed in a step after enrolling, and that's the step handed on, so the next sign-in waits past it.
  expect(loaded.adminTotpStep).toBeGreaterThan(before);
  expect(seen.find((c) => c.path === '/auth/totp')?.body).toEqual({ code: totp(rfcKey, new Date(loaded.adminTotpStep * 30_000)) });
  const accepts = seen.filter((c) => c.path === '/invitations/accept').map((c) => c.body as Record<string, string>);
  expect(accepts[0]).toMatchObject({ token: 'setup', enrolment: 'sealed', code: expect.stringMatching(/^\d{6}$/) as string });
  // Everyone but the admin, each with their own token and no TOTP.
  expect(accepts.slice(1).map((a) => a.token)).toEqual(org.logins.slice(1).map((l) => l.email));
  expect(accepts.slice(1).every((a) => a.code === undefined && a.password === 'violet tractor under nine moons')).toBe(true);
  // Owners matched by email whatever the case.
  const firstSystem = seen.find((c) => c.method === 'POST' && c.path === '/systems')?.body;
  expect(firstSystem).toEqual({ name: 'AWS', kind: 'csv', ownerUserId: `u${String(org.logins.findIndex((l) => l.email === org.systems[0]?.owner))}` });
  const order = seen.filter((c) => c.method === 'POST').map((c) => c.path.replace(/s\d+/, 's'));
  expect(order.indexOf('/people/import')).toBeLessThan(order.indexOf('/systems'));
  expect(order.at(-1)).toBe('/campaigns/c1/activate');
  // The admin session's own token after sign-in, not the anonymous one.
  expect(seen.find((c) => c.path === '/people/import')?.headers['X-XSRF-TOKEN']).toBe('admin-token');
});

test('a rejected file stops the load and says why', async () => {
  const org = generateOrg({ today: new Date('2027-01-15T00:00:00Z'), people: 60 });
  fakeServer({
    'GET /auth/csrf': () => ({ status: 200, body: { token: 't' } }),
    'POST /invitations/preview': () => ({ status: 200, body: { email: 'boss@example.test', totpSecret: rfcKey, enrolment: 'e' } }),
    'POST /invitations/accept': () => ({ status: 201, body: {} }),
    'POST /auth/login': () => ({ status: 200, body: { status: 'totp_required' } }),
    'POST /auth/totp': () => ({ status: 200, body: {} }),
    'GET /auth/me': () => ({ status: 200, body: { csrfToken: 'a' } }),
    'POST /invitations': () => ({ status: 201, body: { link: 'https://app.test/accept#token=x' } }),
    'POST /people/import': () => ({ status: 202, body: { jobId: 'j1' } }),
    'GET /jobs/j1': () => ({
      status: 200,
      body: { status: 'succeeded', outcome: { status: 'rejected', problems: [{ row: 3, column: 'email', reason: 'Needs an email address.' }], counts: {} } },
    }),
  });

  await expect(
    loadOrg({ baseUrl: 'https://app.test', setupLink: 'https://app.test/accept#token=s', password: 'pw-long-enough-1', org, pollMs: 1 }),
  ).rejects.toThrow(/people\.csv wasn't imported: .*Needs an email address/);
});
