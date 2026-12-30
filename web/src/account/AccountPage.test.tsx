import { screen, within } from '@testing-library/react';
import { fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';

const codes = ['BCDFG-HJKMN', 'PQRTV-WXY23'];
const withApp = me({ totpEnabled: true });

test('the email in the header leads to the account page, which says how many codes are left', async () => {
  fakeApi({ 'GET /auth/me': withApp, 'GET /auth/recovery-codes': { status: 200, body: { left: 7 } } });
  const { user, location } = renderApp('/no/such/page');

  await user.click(await screen.findByRole('link', { name: 'Your account: lead@example.test' }));

  expect(await screen.findByRole('heading', { name: 'Your account' })).toBeInTheDocument();
  expect(location()).toBe('/account');
  expect(await screen.findByText('You have 7 recovery codes left.')).toBeInTheDocument();
});

test.each([
  [0, /You have no recovery codes\. If you lose your phone/],
  [1, 'You have 1 recovery code left. Make new ones soon.'],
  [3, 'You have 3 recovery codes left. Make new ones soon.'],
])('with %i left it says so', async (left, text) => {
  fakeApi({ 'GET /auth/me': withApp, 'GET /auth/recovery-codes': { status: 200, body: { left } } });
  renderApp('/account');

  expect(await screen.findByText(text)).toBeInTheDocument();
});

test('making new codes needs a code from the app, then shows them once', async () => {
  const api = fakeApi({
    'GET /auth/me': withApp,
    'GET /auth/recovery-codes': { status: 200, body: { left: 0 } },
    'POST /auth/recovery-codes': { status: 200, body: { recoveryCodes: codes } },
  });
  const { user } = renderApp('/account');

  await user.click(await screen.findByRole('button', { name: 'Make new codes' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Enter the 6 digits your authenticator app shows.');
  expect(screen.getByLabelText('6-digit code from your authenticator app')).toHaveAttribute('aria-invalid', 'true');
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);

  await user.type(screen.getByLabelText('6-digit code from your authenticator app'), '123 456');
  await user.click(screen.getByRole('button', { name: 'Make new codes' }));

  const list = await screen.findByRole('list', { name: 'Your recovery codes' });
  expect(within(list).getAllByRole('listitem').map((li) => li.textContent)).toEqual(codes);
  expect(screen.getByText('You have 2 recovery codes left. Make new ones soon.')).toBeInTheDocument();
  expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  expect(api.calls.find((c) => c.method === 'POST')?.body).toEqual({ code: '123456' });

  await user.click(screen.getByRole('button', { name: 'Copy codes' }));
  expect(await screen.findByRole('button', { name: 'Copied' })).toBeInTheDocument();
  expect(await navigator.clipboard.readText()).toBe(codes.join('\n'));
});

test('a refused code is explained on the field', async () => {
  fakeApi({
    'GET /auth/me': withApp,
    'GET /auth/recovery-codes': { status: 200, body: { left: 4 } },
    'POST /auth/recovery-codes': { status: 400, body: { errors: { code: ['That code didn’t work.'] } } },
  });
  const { user } = renderApp('/account');

  await user.type(await screen.findByLabelText('6-digit code from your authenticator app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Make new codes' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That code didn’t work.');
  expect(screen.getByLabelText('6-digit code from your authenticator app')).toHaveAttribute('aria-invalid', 'true');
  expect(screen.queryByRole('list', { name: 'Your recovery codes' })).not.toBeInTheDocument();
});

test('someone without an authenticator app is told how to get one', async () => {
  const api = fakeApi({ 'GET /auth/me': me() });
  renderApp('/account');

  expect(await screen.findByText(/You sign in without an authenticator app/)).toHaveTextContent('ask an Admin for an authenticator reset link');
  expect(screen.queryByRole('button', { name: 'Make new codes' })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/auth/recovery-codes')).toBe(false);
});
