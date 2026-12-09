import { screen } from '@testing-library/react';
import { csrf, fakeApi, me, signedOut } from '../test/fakeApi';
import { renderApp } from '../test/render';

test('sign out ends the session and leaves nothing of it on screen', async () => {
  let signedIn = true;
  const api = fakeApi({
    'GET /auth/me': () => (signedIn ? me() : signedOut),
    'GET /auth/csrf': csrf,
    'POST /auth/logout': () => {
      signedIn = false;
      return { status: 204 };
    },
  });
  const { user, location } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Sign out' }));

  await screen.findByRole('heading', { name: 'Sign in to Access review' });
  expect(location()).toBe('/sign-in');
  expect(screen.queryByText('lead@example.test')).not.toBeInTheDocument();
  expect(api.calls.find((c) => c.path === '/auth/logout')?.headers['x-xsrf-token']).toBe('csrf-signed-in');
});

test('the shell has a skip link, the main navigation and a main landmark', async () => {
  fakeApi({ 'GET /auth/me': me() });
  renderApp('/reviews');

  expect(await screen.findByRole('link', { name: 'Skip to content' })).toHaveAttribute('href', '#main');
  expect(screen.getByRole('navigation', { name: 'Main' })).toBeInTheDocument();
  expect(screen.getByRole('main')).toHaveAttribute('id', 'main');
});

test('the start page is my reviews', async () => {
  fakeApi({ 'GET /auth/me': me() });
  const { location } = renderApp('/');

  await screen.findByRole('heading', { name: 'My reviews' });
  expect(location()).toBe('/reviews');
});

test('an unknown address says so inside the shell', async () => {
  fakeApi({ 'GET /auth/me': me() });
  renderApp('/no/such/page');

  expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Sign out' })).toBeInTheDocument();
});

test('an unreachable server is an error, not a sign-in page', async () => {
  fakeApi({ 'GET /auth/me': { status: 503, body: {} } });
  renderApp('/reviews');

  expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't reach the server");
});
