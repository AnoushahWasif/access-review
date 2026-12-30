import { vi } from 'vitest';

export interface Call {
  method: string;
  path: string;
  headers: Record<string, string>;
  body: unknown;
}

type Reply = { status: number; body?: unknown; headers?: Record<string, string>; delayMs?: number };
type Handler = (call: Call) => Reply;

/** Asked for on every visit to the sign-in and account pages: company sign-in is off unless a test turns it on. */
const defaults: Record<string, Reply> = { 'GET /auth/methods': { status: 200, body: { sso: null } } };

/**
 * Stands in for the API: "METHOD /path" (after /api/v1, query included) → a reply. Anything
 * not listed fails the test loudly instead of hanging.
 */
export function fakeApi(routes: Record<string, Handler | Reply>) {
  const calls: Call[] = [];
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    const path = url.replace(/^\/api\/v1/, '');
    const call: Call = {
      method,
      path,
      headers: Object.fromEntries(new Headers(init?.headers).entries()),
      body: typeof init?.body === 'string' ? (JSON.parse(init.body) as unknown) : (init?.body ?? undefined),
    };
    calls.push(call);
    const route = routes[`${method} ${path}`] ?? defaults[`${method} ${path}`];
    if (route === undefined) {
      throw new Error(`fakeApi: no route for ${method} ${path}`);
    }
    const reply = typeof route === 'function' ? route(call) : route;
    if (reply.delayMs) {
      await new Promise((resolve) => setTimeout(resolve, reply.delayMs));
    }
    const contentType = reply.status >= 400 ? 'application/problem+json' : 'application/json';
    return new Response(reply.status === 204 ? null : JSON.stringify(reply.body ?? {}), {
      status: reply.status,
      headers: { 'Content-Type': contentType, ...reply.headers },
    });
  });
  vi.stubGlobal('fetch', fetchMock);
  return { calls };
}

export const csrf = { status: 200, body: { token: 'csrf-anonymous' } };

export function me(overrides: Partial<{ email: string; role: string; totpEnabled: boolean; ssoLinked: boolean }> = {}) {
  return {
    status: 200,
    body: { id: 'u1', email: 'lead@example.test', role: 'member', totpEnabled: false, ssoLinked: false, csrfToken: 'csrf-signed-in', ...overrides },
  };
}

export const signedOut = { status: 401, body: { title: 'Unauthorized' } };
