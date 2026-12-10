import { ApiError, api, onSignedOut, setCsrfToken } from './client';
import { csrf, fakeApi } from '../test/fakeApi';

beforeEach(() => setCsrfToken(null));

test('a state-changing request fetches a token first and sends it', async () => {
  const { calls } = fakeApi({ 'GET /auth/csrf': csrf, 'POST /things': { status: 200, body: { ok: true } } });

  await expect(api.post('/things', { a: 1 })).resolves.toEqual({ ok: true });

  expect(calls.map((c) => `${c.method} ${c.path}`)).toEqual(['GET /auth/csrf', 'POST /things']);
  expect(calls[1]?.headers['x-xsrf-token']).toBe('csrf-anonymous');
  expect(calls[1]?.body).toEqual({ a: 1 });
});

test('reads send no token and no body', async () => {
  const { calls } = fakeApi({ 'GET /things': { status: 200, body: [] } });

  await api.get('/things');

  expect(calls[0]?.headers['x-xsrf-token']).toBeUndefined();
  expect(calls[0]?.body).toBeUndefined();
});

test('extra headers like If-Match are passed through', async () => {
  setCsrfToken('t');
  const { calls } = fakeApi({ 'PUT /things/1': { status: 200, body: {} } });

  await api.put('/things/1', {}, { 'If-Match': '"42"' });

  expect(calls[0]?.headers['if-match']).toBe('"42"');
});

test('a problem response becomes an ApiError with its detail', async () => {
  fakeApi({ 'GET /things': { status: 409, body: { title: 'Changed', detail: 'Someone else decided this.', current: { id: 1 } } } });

  const error = await api.get('/things').catch((e: unknown) => e);

  expect(error).toBeInstanceOf(ApiError);
  expect((error as ApiError).status).toBe(409);
  expect((error as ApiError).message).toBe('Someone else decided this.');
  expect((error as ApiError).problem.current).toEqual({ id: 1 });
});

test('a body that isn’t JSON still gives an ApiError', async () => {
  fakeApi({});
  vi.mocked(fetch).mockResolvedValue(new Response('<html>Bad gateway</html>', { status: 502 }));

  const error = await api.get('/things').catch((e: unknown) => e);

  expect((error as ApiError).status).toBe(502);
  expect((error as ApiError).message).toBe('Request failed (502)');
});

test('any 401 tells the app the session has ended', async () => {
  fakeApi({ 'GET /reviews/items': { status: 401, body: {} } });
  const listener = vi.fn();
  const stop = onSignedOut(listener);

  await api.get('/reviews/items').catch(() => undefined);
  stop();
  await api.get('/reviews/items').catch(() => undefined);

  expect(listener).toHaveBeenCalledTimes(1);
});

test('204 No Content resolves to nothing', async () => {
  setCsrfToken('t');
  fakeApi({ 'POST /auth/logout': { status: 204 } });

  await expect(api.post('/auth/logout')).resolves.toBeUndefined();
});

test('an upload is sent as the browser builds it, with the token and no JSON content type', async () => {
  const { calls } = fakeApi({ 'GET /auth/csrf': csrf, 'POST /people/import': { status: 202, body: { jobId: 'j1' } } });
  const form = new FormData();
  form.append('file', new File(['employee_id\n'], 'people.csv', { type: 'text/csv' }));

  await expect(api.upload('/people/import', form)).resolves.toEqual({ jobId: 'j1' });

  expect(calls[1]?.headers['x-xsrf-token']).toBe('csrf-anonymous');
  expect(calls[1]?.headers['content-type']).toBeUndefined();
  expect(calls[1]?.body).toBe(form);
});
