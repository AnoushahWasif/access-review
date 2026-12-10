import { screen, within } from '@testing-library/react';
import { csrf, fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { User } from './api';

const admin = me({ email: 'admin@example.test', role: 'admin' });
const users: User[] = [
  { id: 'u1', email: 'admin@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-12-01T09:00:00Z' },
  { id: 'u2', email: 'lead@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-12-02T09:00:00Z' },
  { id: 'u3', email: 'old@example.test', role: 'member', totpEnabled: false, disabledAt: '2026-12-05T10:30:00Z', createdAt: '2026-12-02T09:00:00Z' },
];

const row = async (email: string) =>
  within(await screen.findByRole('list', { name: 'Users' })).getByText(email).closest('li') as HTMLElement;

test('an admin sees every user, and their own row can’t be changed here', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /users': { status: 200, body: users } });
  renderApp('/users');

  const list = await screen.findByRole('list', { name: 'Users' });
  expect(within(list).getAllByRole('listitem')).toHaveLength(3);
  expect(screen.getByRole('link', { name: 'Users' })).toBeInTheDocument();

  const mine = await row('admin@example.test');
  expect(within(mine).getByText('(you)')).toBeInTheDocument();
  expect(within(mine).getByLabelText('Role')).toBeDisabled();
  expect(within(mine).getByRole('button', { name: 'Disable admin@example.test' })).toBeDisabled();

  const old = await row('old@example.test');
  expect(within(old).getByText(/Disabled 2026-12-05 10:30 UTC/)).toBeInTheDocument();
  expect(within(old).getByRole('button', { name: 'Enable old@example.test' })).toBeEnabled();
});

test('changing a role sends only the role and says what happened', async () => {
  let current = users;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': () => ({ status: 200, body: current }),
    'PATCH /users/u2': (call) => {
      current = current.map((u) => (u.id === 'u2' ? { ...u, ...(call.body as Partial<User>) } : u));
      return { status: 200, body: current[1] };
    },
  });
  const { user } = renderApp('/users');

  await user.selectOptions(within(await row('lead@example.test')).getByLabelText('Role'), 'Auditor');

  expect(await screen.findByRole('status')).toHaveTextContent('lead@example.test is now Auditor.');
  const patch = api.calls.find((c) => c.method === 'PATCH');
  expect(patch?.body).toEqual({ role: 'auditor' });
  expect(patch?.headers['x-xsrf-token']).toBe('csrf-signed-in');
  expect(within(await row('lead@example.test')).getByLabelText('Role')).toHaveValue('auditor');
});

test('the server’s refusal is shown in words and the role stays as it was', async () => {
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'PATCH /users/u2': {
      status: 409,
      body: {
        title: 'This user needs an authenticator app before they can be an admin',
        detail: 'Admins can’t sign in without TOTP, so promoting them now would lock them out.',
      },
    },
  });
  const { user } = renderApp('/users');

  await user.selectOptions(within(await row('lead@example.test')).getByLabelText('Role'), 'Admin');

  expect(await screen.findByRole('alert')).toHaveTextContent(
    'lead@example.test: This user needs an authenticator app before they can be an admin. Admins can’t sign in without TOTP',
  );
  expect(within(await row('lead@example.test')).getByLabelText('Role')).toHaveValue('member');
});

test('disabling and enabling send only that', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'PATCH /users/u2': { status: 200, body: { ...users[1], disabledAt: '2026-12-11T00:00:00Z' } },
    'PATCH /users/u3': { status: 200, body: { ...users[2], disabledAt: null } },
  });
  const { user } = renderApp('/users');

  await user.click(await screen.findByRole('button', { name: 'Disable lead@example.test' }));
  expect(await screen.findByRole('status')).toHaveTextContent('lead@example.test is disabled. Their session ends within a minute.');
  await user.click(screen.getByRole('button', { name: 'Enable old@example.test' }));
  expect(await screen.findByText('old@example.test is enabled again.')).toBeInTheDocument();

  expect(api.calls.filter((c) => c.method === 'PATCH').map((c) => [c.path, c.body])).toEqual([
    ['/users/u2', { disabled: true }],
    ['/users/u3', { disabled: false }],
  ]);
});

test('an invitation link is shown once, with when it expires', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'POST /invitations': {
      status: 201,
      body: { link: 'https://reviews.example.test/accept#token=abc', expiresAt: '2026-12-18T00:00:00Z' },
    },
  });
  const { user } = renderApp('/users');

  await user.type(await screen.findByLabelText('Email'), '  new.person@example.test ');
  await user.selectOptions(screen.getByLabelText('Role', { selector: 'form select' }), 'Auditor');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));

  expect(await screen.findByLabelText('Invitation link')).toHaveValue('https://reviews.example.test/accept#token=abc');
  expect(screen.getByText(/Send this link to new.person@example.test\. It works once, until 2026-12-18 00:00 UTC/)).toBeInTheDocument();
  expect(screen.getByLabelText('Email')).toHaveValue('');
  expect(api.calls.find((c) => c.path === '/invitations')?.body).toEqual({ email: 'new.person@example.test', role: 'auditor' });

  await user.click(screen.getByRole('button', { name: 'Copy link' }));
  expect(await navigator.clipboard.readText()).toBe('https://reviews.example.test/accept#token=abc');
  expect(screen.getByRole('button', { name: 'Copied' })).toBeInTheDocument();
});

test('a bad email is caught first, and an existing account is the server’s answer', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'POST /invitations': { status: 409, body: { title: 'That email already has an account' } },
  });
  const { user } = renderApp('/users');

  await user.type(await screen.findByLabelText('Email'), 'not an email');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Enter the email address they’ll sign in with.');
  expect(screen.getByLabelText('Email')).toHaveAttribute('aria-invalid', 'true');
  expect(api.calls.some((c) => c.path === '/invitations')).toBe(false);

  await user.clear(screen.getByLabelText('Email'));
  await user.type(screen.getByLabelText('Email'), 'lead@example.test');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('That email already has an account');
  expect(screen.queryByLabelText('Invitation link')).not.toBeInTheDocument();
});

test.each(['auditor', 'member'])('a %s has no users page and asks for nothing', async (role) => {
  const api = fakeApi({ 'GET /auth/me': me({ role }) });
  renderApp('/users');

  expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
  expect(screen.queryByRole('link', { name: 'Users' })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/users')).toBe(false);
});
