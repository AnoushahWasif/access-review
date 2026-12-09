import { screen, waitFor } from '@testing-library/react';
import { csrf, fakeApi, me, signedOut } from '../test/fakeApi';
import { renderApp } from '../test/render';

/** An API where signing in works once the right answers are given. */
function signInApi(options: { totp?: boolean; login?: { status: number; body?: unknown } } = {}) {
  let signedIn = false;
  let passwordOk = false;
  return fakeApi({
    'GET /auth/me': () => (signedIn ? me() : signedOut),
    'GET /auth/csrf': csrf,
    'POST /auth/login': () => {
      if (options.login) {
        return options.login;
      }
      passwordOk = true;
      signedIn = !options.totp;
      return { status: 200, body: { status: options.totp ? 'totp_required' : 'signed_in' } };
    },
    'POST /auth/totp': (call) => {
      const body = call.body as { code?: string; recoveryCode?: string };
      if (passwordOk && (body.code === '123456' || body.recoveryCode === 'abcd-efgh')) {
        signedIn = true;
        return { status: 200, body: { status: 'signed_in' } };
      }
      return { status: 401, body: { title: 'Sign-in failed', detail: 'The email or password is wrong, or this account can’t sign in right now.' } };
    },
  });
}

async function enterPassword(user: ReturnType<typeof renderApp>['user']) {
  await user.type(await screen.findByLabelText('Email'), 'lead@example.test');
  await user.type(screen.getByLabelText('Password'), 'violet tractor under nine moons');
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
}

test('a signed-out visitor is sent to sign-in and comes back to the page they asked for', async () => {
  const api = signInApi();
  const { user, location } = renderApp('/reviews?campaignId=c1');

  await screen.findByRole('heading', { name: 'Sign in to Access review' });
  expect(location()).toBe('/sign-in?next=%2Freviews%3FcampaignId%3Dc1');
  await enterPassword(user);

  await screen.findByRole('heading', { name: 'My reviews' });
  expect(location()).toBe('/reviews?campaignId=c1');
  expect(screen.getByText('lead@example.test')).toBeInTheDocument();
  const login = api.calls.find((c) => c.path === '/auth/login');
  expect(login?.headers['x-xsrf-token']).toBe('csrf-anonymous');
  expect(login?.body).toEqual({ email: 'lead@example.test', password: 'violet tractor under nine moons' });
});

test('an account with TOTP asks for the code next', async () => {
  signInApi({ totp: true });
  const { user } = renderApp('/sign-in');

  await enterPassword(user);
  await user.type(await screen.findByLabelText('6-digit code from your authenticator app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Continue' }));

  await screen.findByRole('heading', { name: 'My reviews' });
});

test('a recovery code can stand in for the TOTP code', async () => {
  const api = signInApi({ totp: true });
  const { user } = renderApp('/sign-in');

  await enterPassword(user);
  await user.click(await screen.findByRole('button', { name: 'Use a recovery code instead' }));
  await user.type(screen.getByLabelText('Recovery code'), 'abcd-efgh');
  await user.click(screen.getByRole('button', { name: 'Continue' }));

  await screen.findByRole('heading', { name: 'My reviews' });
  expect(api.calls.find((c) => c.path === '/auth/totp')?.body).toEqual({ recoveryCode: 'abcd-efgh' });
});

test('a wrong TOTP code shows the server’s message and stays on the code step', async () => {
  signInApi({ totp: true });
  const { user } = renderApp('/sign-in');

  await enterPassword(user);
  await user.type(await screen.findByLabelText('6-digit code from your authenticator app'), '000000');
  await user.click(screen.getByRole('button', { name: 'Continue' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('The email or password is wrong');
  expect(screen.getByLabelText('6-digit code from your authenticator app')).toBeInTheDocument();
});

test('a failed sign-in shows the one message the server gives for every reason', async () => {
  signInApi({
    login: { status: 401, body: { title: 'Sign-in failed', detail: 'The email or password is wrong, or this account can’t sign in right now.' } },
  });
  const { user, location } = renderApp('/sign-in');

  await enterPassword(user);

  expect(await screen.findByRole('alert')).toHaveTextContent('The email or password is wrong, or this account can’t sign in right now.');
  expect(location()).toBe('/sign-in');
  expect(screen.getByRole('button', { name: 'Sign in' })).toBeEnabled();
});

test('too many attempts get their own message', async () => {
  signInApi({ login: { status: 429, body: {} } });
  const { user } = renderApp('/sign-in');

  await enterPassword(user);

  expect(await screen.findByRole('alert')).toHaveTextContent('Too many attempts from here. Wait a minute and try again.');
});

test('a server that can’t be reached is said plainly', async () => {
  fakeApi({ 'GET /auth/csrf': csrf });
  vi.mocked(fetch).mockImplementation((input) =>
    String(input).endsWith('/auth/csrf') ? Promise.resolve(new Response(JSON.stringify({ token: 't' }))) : Promise.reject(new TypeError('Failed to fetch')),
  );
  const { user } = renderApp('/sign-in');

  await enterPassword(user);

  await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent("Couldn't reach the server"));
});

test('a slow answer about the new session still lands on the page asked for', async () => {
  let signedIn = false;
  fakeApi({
    'GET /auth/me': () => (signedIn ? { ...me(), delayMs: 300 } : signedOut),
    'GET /auth/csrf': csrf,
    'POST /auth/login': () => {
      signedIn = true;
      return { status: 200, body: { status: 'signed_in' } };
    },
  });
  const { user, location } = renderApp('/reviews');

  await enterPassword(user);

  await screen.findByRole('heading', { name: 'My reviews' }, { timeout: 3000 });
  expect(location()).toBe('/reviews');
});
