/** What the API answers with on failure: RFC 9457 problem details. */
export interface Problem {
  title?: string;
  detail?: string;
  errors?: Record<string, string[]>;
  [key: string]: unknown;
}

export class ApiError extends Error {
  readonly status: number;
  readonly problem: Problem;

  constructor(status: number, problem: Problem) {
    super(problem.detail ?? problem.title ?? `Request failed (${status})`);
    this.name = 'ApiError';
    this.status = status;
    this.problem = problem;
  }
}

const base = '/api/v1';
let csrfToken: string | null = null;

/** The anti-forgery token is bound to the session; sign-in and sign-out change it. */
export function setCsrfToken(token: string | null) {
  csrfToken = token;
}

async function freshCsrfToken(): Promise<string> {
  const { token } = await request<{ token: string }>('GET', '/auth/csrf');
  csrfToken = token;
  return token;
}

/** Listeners for any 401: the session has ended, whatever the request was. */
const signedOutListeners = new Set<() => void>();
export function onSignedOut(listener: () => void): () => void {
  signedOutListeners.add(listener);
  return () => signedOutListeners.delete(listener);
}

async function request<T>(method: string, path: string, body?: unknown, headers: Record<string, string> = {}): Promise<T> {
  const init: RequestInit = { method, credentials: 'same-origin', headers: { Accept: 'application/json', ...headers } };
  if (method !== 'GET') {
    // SR3: every state-changing request carries the token, sign-in included.
    const token = csrfToken ?? (await freshCsrfToken());
    if (body instanceof FormData) {
      // No Content-Type: the browser adds multipart/form-data with its boundary.
      init.headers = { ...init.headers, 'X-XSRF-TOKEN': token };
      init.body = body;
    } else {
      init.headers = { ...init.headers, 'Content-Type': 'application/json', 'X-XSRF-TOKEN': token };
      init.body = JSON.stringify(body ?? {});
    }
  }
  const response = await fetch(base + path, init);
  if (!response.ok) {
    const problem = (await response.json().catch(() => ({}))) as Problem;
    if (response.status === 401) {
      signedOutListeners.forEach((listener) => listener());
    }
    throw new ApiError(response.status, problem);
  }
  if (response.status === 204) {
    return undefined as T;
  }
  return (await response.json()) as T;
}

export const api = {
  get: <T>(path: string) => request<T>('GET', path),
  post: <T>(path: string, body?: unknown) => request<T>('POST', path, body),
  put: <T>(path: string, body?: unknown, headers?: Record<string, string>) => request<T>('PUT', path, body, headers),
  patch: <T>(path: string, body?: unknown) => request<T>('PATCH', path, body),
  upload: <T>(path: string, form: FormData) => request<T>('POST', path, form),
};
