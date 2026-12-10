/**
 * A signed-in (or anonymous) client for the API, for scripts: keeps its own cookies and the
 * anti-forgery token, the way the browser app does. Nothing here bypasses the API's rules.
 */

export class ApiFailure extends Error {
  readonly status: number;
  readonly body: unknown;

  constructor(method: string, path: string, status: number, body: unknown) {
    super(`${method} ${path} answered ${String(status)}: ${JSON.stringify(body)}`);
    this.status = status;
    this.body = body;
  }
}

export interface SessionOptions {
  /** Waits before retrying a 429; tests make it short. */
  retryDelayMs?: number;
  log?: (message: string) => void;
}

export class Session {
  private readonly cookies = new Map<string, string>();
  private csrf: string | null = null;
  private readonly baseUrl: string;
  private readonly retryDelayMs: number;
  private readonly log: (message: string) => void;

  // Plain fields, not constructor parameter properties: Node runs this file by stripping types only.
  constructor(baseUrl: string, options: SessionOptions = {}) {
    this.baseUrl = baseUrl.replace(/\/+$/, '');
    this.retryDelayMs = options.retryDelayMs ?? 15_000;
    this.log = options.log ?? (() => undefined);
  }

  get<T>(path: string): Promise<T> {
    return this.request<T>('GET', path);
  }

  post<T>(path: string, body?: unknown): Promise<T> {
    return this.request<T>('POST', path, body);
  }

  upload<T>(path: string, fileName: string, content: string, confirm = false): Promise<T> {
    const form = new FormData();
    form.append('file', new Blob([content], { type: 'text/csv' }), fileName);
    if (confirm) {
      form.append('confirm', 'true');
    }
    return this.request<T>('POST', path, form);
  }

  /** Signing in changes the session, and with it the anti-forgery token. */
  async signIn(email: string, password: string, totpCode?: () => string): Promise<void> {
    const { status } = await this.post<{ status: string }>('/auth/login', { email, password });
    if (status === 'totp_required') {
      if (!totpCode) {
        throw new Error(`${email} needs a TOTP code to sign in.`);
      }
      await this.post('/auth/totp', { code: totpCode() });
    }
    const me = await this.get<{ csrfToken: string }>('/auth/me');
    this.csrf = me.csrfToken;
  }

  private async request<T>(method: string, path: string, body?: unknown): Promise<T> {
    for (let attempt = 1; ; attempt++) {
      const headers: Record<string, string> = { Accept: 'application/json' };
      let payload: BodyInit | undefined;
      if (method !== 'GET') {
        headers['X-XSRF-TOKEN'] = this.csrf ?? (await this.freshCsrf());
        if (body instanceof FormData) {
          payload = body;
        } else {
          headers['Content-Type'] = 'application/json';
          payload = JSON.stringify(body ?? {});
        }
      }
      if (this.cookies.size > 0) {
        headers.Cookie = [...this.cookies].map(([name, value]) => `${name}=${value}`).join('; ');
      }
      const response = await fetch(`${this.baseUrl}/api/v1${path}`, { method, headers, body: payload, redirect: 'manual' });
      this.keepCookies(response);
      const text = await response.text();
      const parsed: unknown = text ? JSON.parse(text) : undefined;
      // The sign-in and job endpoints allow 10 a minute; a script doing setup can hit that.
      if (response.status === 429 && attempt < 6) {
        this.log(`Rate limited on ${method} ${path}; waiting ${String(this.retryDelayMs / 1000)} s.`);
        await new Promise((resolve) => setTimeout(resolve, this.retryDelayMs));
        continue;
      }
      if (!response.ok) {
        throw new ApiFailure(method, path, response.status, parsed);
      }
      return parsed as T;
    }
  }

  private async freshCsrf(): Promise<string> {
    const { token } = await this.get<{ token: string }>('/auth/csrf');
    this.csrf = token;
    return token;
  }

  private keepCookies(response: Response) {
    for (const line of response.headers.getSetCookie()) {
      const [pair = ''] = line.split(';');
      const at = pair.indexOf('=');
      const name = pair.slice(0, at).trim();
      const value = pair.slice(at + 1).trim();
      const expired = /expires=Thu, 01 Jan 1970/i.test(line) || /max-age=0/i.test(line);
      if (!name) {
        continue;
      }
      if (value === '' || expired) {
        this.cookies.delete(name);
      } else {
        this.cookies.set(name, value);
      }
    }
  }
}
