import { screen } from '@testing-library/react';
import { csrf, fakeApi, me, signedOut } from '../test/fakeApi';
import { renderApp } from '../test/render';
import { leaveFor } from './leave';

vi.mock('./leave', () => ({ leaveFor: vi.fn() }));

const on = { status: 200, body: { sso: 'Example ID' } };
const provider = 'https://idp.example.test/authorize?state=s';

beforeEach(() => vi.mocked(leaveFor).mockClear());

test('with company sign-in off there is no button and no account section', async () => {
  fakeApi({ 'GET /auth/me': me() });
  const { unmount } = renderApp('/sign-in');
  expect(await screen.findByRole('button', { name: 'Sign in' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Sign in with/ })).not.toBeInTheDocument();
  unmount();

  renderApp('/account');
  expect(await screen.findByRole('heading', { name: 'Recovery codes' })).toBeInTheDocument();
  expect(screen.queryByRole('heading', { name: 'Company account' })).not.toBeInTheDocument();
});

test('the button goes to the provider and remembers the page asked for', async () => {
  const api = fakeApi({ 'GET /auth/csrf': csrf, 'GET /auth/methods': on, 'POST /auth/sso/start': { status: 200, body: { url: provider } } });
  const { user } = renderApp('/sign-in?next=%2Freviews%3Fpage%3D2');

  await user.click(await screen.findByRole('button', { name: 'Sign in with Example ID' }));

  await vi.waitFor(() => expect(leaveFor).toHaveBeenCalledWith(provider));
  const start = api.calls.find((c) => c.method === 'POST');
  expect(start?.body).toEqual({ next: '/reviews?page=2' });
  expect(start?.headers['x-xsrf-token']).toBe('csrf-anonymous');
});

test('a provider that can’t be reached is explained, and the password still works', async () => {
  fakeApi({
    'GET /auth/csrf': csrf,
    'GET /auth/methods': on,
    'POST /auth/sso/start': { status: 502, body: { title: 'Couldn’t reach the company sign-in', detail: 'Try again in a minute.' } },
  });
  const { user } = renderApp('/sign-in');

  await user.click(await screen.findByRole('button', { name: 'Sign in with Example ID' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('Try again in a minute.');
  expect(leaveFor).not.toHaveBeenCalled();
  expect(screen.getByRole('button', { name: 'Sign in' })).toBeEnabled();
});

test('coming back signed in goes to the page asked for', async () => {
  fakeApi({ 'GET /auth/me': me() });
  const { location } = renderApp('/sign-in?sso=done&next=%2Faccount');

  await screen.findByRole('heading', { name: 'Your account' });
  expect(location()).toBe('/account');
});

test('coming back never leads to another site', async () => {
  fakeApi({ 'GET /auth/me': me() });
  const { location } = renderApp('/sign-in?sso=done&next=%2F%2Fevil.test');

  await screen.findByText('lead@example.test');
  expect(location()).not.toContain('evil');
});

test('someone with an authenticator app is asked for the code next', async () => {
  let signedIn = false;
  fakeApi({
    'GET /auth/me': () => (signedIn ? me({ totpEnabled: true, ssoLinked: true }) : signedOut),
    'GET /auth/csrf': csrf,
    'GET /auth/recovery-codes': { status: 200, body: { left: 9 } },
    'POST /auth/totp': () => {
      signedIn = true;
      return { status: 200, body: { status: 'signed_in' } };
    },
  });
  const { user, location } = renderApp('/sign-in?sso=totp&next=%2Faccount');

  await user.type(await screen.findByLabelText('6-digit code from your authenticator app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Continue' }));

  await screen.findByRole('heading', { name: 'Your account' });
  expect(location()).toBe('/account');
});

test.each([
  ['not-linked', /isn’t linked to a login here/],
  ['cancelled', /was cancelled/],
  ['failed', /didn’t work/],
])('coming back with “%s” is explained', async (outcome, text) => {
  fakeApi({ 'GET /auth/methods': on });
  renderApp(`/sign-in?sso=${outcome}`);

  expect(await screen.findByRole('alert')).toHaveTextContent(text);
  expect(await screen.findByRole('button', { name: 'Sign in with Example ID' })).toBeInTheDocument();
});

test('linking sends the password and a code, then goes to the provider', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ totpEnabled: true }),
    'GET /auth/methods': on,
    'GET /auth/recovery-codes': { status: 200, body: { left: 9 } },
    'POST /auth/sso/link': { status: 200, body: { url: provider } },
  });
  const { user } = renderApp('/account');

  await user.type(await screen.findByLabelText('Your current password'), 'violet tractor');
  await user.type(screen.getByLabelText('Code from your authenticator app'), '123456');
  await user.click(screen.getByRole('button', { name: 'Link Example ID' }));

  await vi.waitFor(() => expect(leaveFor).toHaveBeenCalledWith(provider));
  expect(api.calls.find((c) => c.method === 'POST')?.body).toEqual({ password: 'violet tractor', code: '123456' });
});

test('a wrong password is explained and nobody is sent anywhere', async () => {
  fakeApi({
    'GET /auth/me': me(),
    'GET /auth/methods': on,
    'POST /auth/sso/link': { status: 400, body: { title: 'One or more validation errors occurred.', errors: { password: ['That password didn’t work.'] } } },
  });
  const { user } = renderApp('/account');

  await user.type(await screen.findByLabelText('Your current password'), 'wrong');
  expect(screen.queryByLabelText('Code from your authenticator app')).not.toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Link Example ID' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That password didn’t work.');
  expect(leaveFor).not.toHaveBeenCalled();
});

test('after linking, the account page says so and has no form', async () => {
  fakeApi({ 'GET /auth/me': me({ ssoLinked: true }), 'GET /auth/methods': on });
  renderApp('/account?sso=linked');

  expect(await screen.findByText(/your password no longer signs you in/)).toBeInTheDocument();
  expect(await screen.findByText(/You sign in with Example ID/)).toBeInTheDocument();
  expect(screen.queryByLabelText('Your current password')).not.toBeInTheDocument();
});

test('an address that claims it is linked is not believed', async () => {
  fakeApi({ 'GET /auth/me': me(), 'GET /auth/methods': on });
  renderApp('/account?sso=linked');

  expect(await screen.findByLabelText('Your current password')).toBeInTheDocument();
  expect(screen.queryByText(/Your company account is linked/)).not.toBeInTheDocument();
});

test('a company account that belongs to someone else is refused in words', async () => {
  fakeApi({ 'GET /auth/me': me(), 'GET /auth/methods': on });
  renderApp('/account?sso=taken');

  expect(await screen.findByRole('alert')).toHaveTextContent('already linked to another login');
});

const invitation = {
  email: 'new.person@example.test', role: 'member', totpRequired: false, totpSecret: 'JBSWY3DPEHPK3PXP', totpUri: 'otpauth://totp/x',
  enrolment: 'sealed', reset: false, setsPassword: true,
};

test('someone invited can join with the company account instead of a password', async () => {
  const api = fakeApi({
    'GET /auth/csrf': csrf, 'GET /auth/methods': on,
    'POST /invitations/preview': { status: 200, body: invitation },
    'POST /invitations/sso': { status: 200, body: { url: provider } },
  });
  const { user } = renderApp('/accept#token=tok-1');

  await user.click(await screen.findByRole('button', { name: 'Join with Example ID' }));

  await vi.waitFor(() => expect(leaveFor).toHaveBeenCalledWith(provider));
  expect(api.calls.find((c) => c.path === '/invitations/sso')?.body).toEqual({ token: 'tok-1' });
});

test.each([
  ['an admin invitation', { ...invitation, role: 'admin', totpRequired: true }],
  ['a reset link', { ...invitation, totpRequired: true, reset: true }],
])('%s still needs a password', async (_, preview) => {
  fakeApi({ 'GET /auth/csrf': csrf, 'GET /auth/methods': on, 'POST /invitations/preview': { status: 200, body: preview } });
  renderApp('/accept#token=tok-1');

  expect(await screen.findByLabelText('Password')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Join with/ })).not.toBeInTheDocument();
});

test.each([
  ['cancelled', /Open your invitation link again/],
  ['taken', /already belongs to another login/],
  ['failed', /account wasn’t created/],
  ['unusable', /Ask an Admin for a new one/],
])('coming back to the invitation page with "%s" says what happened', async (outcome, text) => {
  fakeApi({ 'GET /auth/methods': on });
  renderApp(`/accept?sso=${outcome}`);

  expect(await screen.findByRole('alert')).toHaveTextContent(text);
});
