import { screen, waitFor, within } from '@testing-library/react';
import { csrf, fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { PendingInvitation, User } from './api';

const admin = me({ email: 'admin@example.test', role: 'admin' });
const users: User[] = [
  { id: 'u1', email: 'admin@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-12-01T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u2', email: 'lead@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-12-02T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u3', email: 'old@example.test', role: 'member', totpEnabled: false, disabledAt: '2026-12-05T10:30:00Z', createdAt: '2026-12-02T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
];

const noInvitations = { status: 200, body: [] };

const row = async (email: string) =>
  within(await screen.findByRole('list', { name: 'Users' })).getByText(email).closest('li') as HTMLElement;

test('an admin sees every user, and their own row can’t be changed here', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': noInvitations, 'GET /users': { status: 200, body: users } });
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
    'GET /invitations': noInvitations,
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
    'GET /invitations': noInvitations,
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
    'GET /invitations': noInvitations,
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
    'GET /invitations': noInvitations,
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
  expect(api.calls.find((c) => c.method === 'POST' && c.path === '/invitations')?.body).toEqual({ email: 'new.person@example.test', role: 'auditor' });

  await user.click(screen.getByRole('button', { name: 'Copy link' }));
  expect(await navigator.clipboard.readText()).toBe('https://reviews.example.test/accept#token=abc');
  expect(screen.getByRole('button', { name: 'Copied' })).toBeInTheDocument();
});

test('a bad email is caught first, and an existing account is the server’s answer', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: users },
    'POST /invitations': { status: 409, body: { title: 'That email already has an account' } },
  });
  const { user } = renderApp('/users');

  await user.type(await screen.findByLabelText('Email'), 'not an email');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Enter the email address they’ll sign in with.');
  expect(screen.getByLabelText('Email')).toHaveAttribute('aria-invalid', 'true');
  expect(api.calls.some((c) => c.method === 'POST' && c.path === '/invitations')).toBe(false);

  await user.clear(screen.getByLabelText('Email'));
  await user.type(screen.getByLabelText('Email'), 'lead@example.test');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('That email already has an account');
  expect(screen.queryByLabelText('Invitation link')).not.toBeInTheDocument();
});

const withApps: User[] = [
  ...users.slice(0, 1),
  { id: 'u4', email: 'second.admin@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-12-03T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u5', email: 'reviewer@example.test', role: 'member', totpEnabled: true, disabledAt: null, createdAt: '2026-12-03T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u6', email: 'gone@example.test', role: 'member', totpEnabled: true, disabledAt: '2026-12-05T10:30:00Z', createdAt: '2026-12-03T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  ...users.slice(1, 2),
];
const resetLink = { link: 'https://reviews.example.test/accept#token=reset', expiresAt: '2026-12-18T09:00:00Z' };

test('a reset is only offered for someone else with an app and an active account', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': noInvitations, 'GET /users': { status: 200, body: withApps } });
  renderApp('/users');

  expect(within(await row('admin@example.test')).getByRole('button', { name: /Reset authenticator/ })).toBeDisabled();
  expect(within(await row('second.admin@example.test')).getByRole('button', { name: 'Reset authenticator for second.admin@example.test' })).toBeEnabled();
  expect(within(await row('gone@example.test')).queryByRole('button', { name: /Reset authenticator/ })).not.toBeInTheDocument();
  expect(within(await row('lead@example.test')).queryByRole('button', { name: /Reset authenticator/ })).not.toBeInTheDocument();
});

test('resetting an admin asks first, then shows the link once and says they can’t sign in until they use it', async () => {
  let current = withApps;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': () => ({ status: 200, body: current }),
    'POST /users/u4/totp-reset': () => {
      current = current.map((u) => (u.id === 'u4' ? { ...u, totpEnabled: false } : u));
      return { status: 200, body: resetLink };
    },
  });
  const { user } = renderApp('/users');

  await user.click(within(await row('second.admin@example.test')).getByRole('button', { name: /Reset authenticator/ }));
  const confirm = screen.getByRole('group', { name: 'Confirm authenticator reset for second.admin@example.test' });
  expect(confirm).toHaveTextContent('Their app and recovery codes stop working now');
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);

  await user.click(within(confirm).getByRole('button', { name: 'Reset now' }));

  expect(await screen.findByLabelText('Authenticator reset link')).toHaveValue(resetLink.link);
  const panel = screen.getByText(/second\.admin@example\.test’s authenticator app and recovery codes no longer work/);
  expect(panel).toHaveTextContent('until 2026-12-18 09:00 UTC');
  expect(panel).toHaveTextContent('They’ll need their current password to use it. Until then they can’t sign in.');
  expect(api.calls.find((c) => c.path === '/users/u4/totp-reset')?.headers['x-xsrf-token']).toBe('csrf-signed-in');
  // The list is read again, and the reset user no longer has an app to reset.
  expect(await within(await row('second.admin@example.test')).findByText('No authenticator app')).toBeInTheDocument();
  expect(within(await row('second.admin@example.test')).queryByRole('button', { name: /Reset authenticator/ })).not.toBeInTheDocument();

  await user.click(screen.getByRole('button', { name: 'Copy link' }));
  expect(await navigator.clipboard.readText()).toBe(resetLink.link);
});

test('a member who was reset can still sign in with their password, and the page says so', async () => {
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: withApps },
    'POST /users/u5/totp-reset': { status: 200, body: resetLink },
  });
  const { user } = renderApp('/users');

  await user.click(within(await row('reviewer@example.test')).getByRole('button', { name: /Reset authenticator/ }));
  await user.click(screen.getByRole('button', { name: 'Reset now' }));

  expect(await screen.findByText(/Until then they can sign in with just their password\./)).toBeInTheDocument();
});

test('cancelling sends nothing, and a refusal is shown in the server’s words', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: withApps },
    'POST /users/u5/totp-reset': { status: 409, body: { title: 'The user changed while you were resetting them', detail: 'Reload and try again.' } },
  });
  const { user } = renderApp('/users');

  await user.click(within(await row('reviewer@example.test')).getByRole('button', { name: /Reset authenticator/ }));
  await user.click(screen.getByRole('button', { name: 'Cancel' }));
  expect(screen.queryByRole('group', { name: /Confirm authenticator reset/ })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);

  await user.click(within(await row('reviewer@example.test')).getByRole('button', { name: /Reset authenticator/ }));
  await user.click(screen.getByRole('button', { name: 'Reset now' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('reviewer@example.test: The user changed while you were resetting them. Reload and try again.');
  expect(screen.queryByLabelText('Authenticator reset link')).not.toBeInTheDocument();
});

test('each user shows their HR record, and nobody can set their own', async () => {
  const mixed: User[] = users.map((u) =>
    u.id === 'u2' ? { ...u, person: { employeeId: 'E7', name: 'Lee Ada' } } : u.id === 'u3' ? { ...u, noPerson: true, ssoLinked: false } : u,
  );
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': noInvitations, 'GET /users': { status: 200, body: mixed } });
  renderApp('/users');

  const mine = await row('admin@example.test');
  expect(within(mine).getByText('Not linked to an HR record yet')).toBeInTheDocument();
  expect(within(mine).getByRole('button', { name: 'Set the HR record for admin@example.test' })).toBeDisabled();
  expect(within(await row('lead@example.test')).getByText('HR record: Lee Ada (E7)')).toBeInTheDocument();
  expect(within(await row('old@example.test')).getByText('No HR record (checked)')).toBeInTheDocument();
});

test('linking a login sends the employee ID and says which reviews need another reviewer', async () => {
  let current = users;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': () => ({ status: 200, body: current }),
    'PUT /users/u2/person': () => {
      current = current.map((u) => (u.id === 'u2' ? { ...u, person: { employeeId: 'E7', name: 'Lee Ada' } } : u));
      return { status: 200, body: { user: current[1], ownItems: 2 } };
    },
  });
  const { user } = renderApp('/users');

  await user.click(within(await row('lead@example.test')).getByRole('button', { name: /Set the HR record/ }));
  const form = screen.getByRole('form', { name: 'HR record for lead@example.test' });
  await user.click(within(form).getByRole('button', { name: 'Link' }));
  expect(within(form).getByRole('alert')).toHaveTextContent('Enter their employee ID');
  expect(api.calls.some((c) => c.method === 'PUT')).toBe(false);

  await user.type(within(form).getByLabelText('Employee ID'), ' E7 ');
  await user.click(within(form).getByRole('button', { name: 'Link' }));

  expect(await screen.findByRole('status')).toHaveTextContent(
    'lead@example.test is now linked to Lee Ada (E7). 2 open reviews are about their own access: reassign them on the campaign’s page.',
  );
  expect(api.calls.find((c) => c.method === 'PUT')?.body).toEqual({ employeeId: 'E7' });
  expect(await within(await row('lead@example.test')).findByText('HR record: Lee Ada (E7)')).toBeInTheDocument();
});

test('a login can be marked as having no HR record, and a refusal is shown', async () => {
  let refuse = true;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: users },
    'PUT /users/u2/person': () =>
      refuse ? { status: 409, body: { title: 'That person already has another login' } } : { status: 200, body: { user: { ...users[1], noPerson: true, ssoLinked: false }, ownItems: 0 } },
  });
  const { user } = renderApp('/users');
  const choose = async () => {
    await user.click(within(await row('lead@example.test')).getByRole('button', { name: /Set the HR record/ }));
    await user.click(screen.getByRole('button', { name: 'No HR record' }));
  };

  await choose();
  expect(await screen.findByRole('alert')).toHaveTextContent('lead@example.test: That person already has another login');
  refuse = false;
  await choose();

  expect(await screen.findByRole('status')).toHaveTextContent('lead@example.test is marked as having no HR record.');
  expect(api.calls.filter((c) => c.method === 'PUT').map((c) => c.body)).toEqual([{ noPerson: true }, { noPerson: true }]);
});

test.each(['auditor', 'member'])('a %s has no users page and asks for nothing', async (role) => {
  const api = fakeApi({ 'GET /auth/me': me({ role }) });
  renderApp('/users');

  expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
  expect(screen.queryByRole('link', { name: 'Users' })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/users')).toBe(false);
});

const pending: PendingInvitation[] = [
  {
    id: 'i1',
    email: 'wrong@example.test',
    role: 'admin',
    reset: false,
    createdBy: 'u1',
    createdByEmail: 'admin@example.test',
    createdAt: '2026-12-20T09:00:00Z',
    expiresAt: '2026-12-23T09:00:00Z',
  },
  {
    id: 'i2',
    email: 'lead@example.test',
    role: 'member',
    reset: true,
    createdBy: 'u1',
    createdByEmail: 'admin@example.test',
    createdAt: '2026-12-21T09:00:00Z',
    expiresAt: '2026-12-22T09:00:00Z',
  },
  {
    id: 'i3',
    email: 'first@example.test',
    role: 'admin',
    reset: false,
    createdBy: null,
    createdByEmail: null,
    createdAt: '2026-12-01T09:00:00Z',
    expiresAt: '2026-12-02T09:00:00Z',
  },
];

const pendingRow = async (email: string) =>
  within(await screen.findByRole('list', { name: 'Pending invitations' })).getByText(email).closest('li') as HTMLElement;

test('pending links are listed with what they are, who sent them and until when they work', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': { status: 200, body: pending }, 'GET /users': { status: 200, body: users } });
  renderApp('/users');

  expect(within(await pendingRow('wrong@example.test')).getByText(/Invited as Admin by admin@example.test · works until 2026-12-23 09:00 UTC/)).toBeInTheDocument();
  expect(within(await pendingRow('lead@example.test')).getByText(/Authenticator reset by admin@example.test/)).toBeInTheDocument();
  // The bootstrap link has no sender.
  expect(within(await pendingRow('first@example.test')).getByText(/^Invited as Admin · works until/)).toBeInTheDocument();
});

test('with nothing pending the page says so', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': noInvitations, 'GET /users': { status: 200, body: users } });
  renderApp('/users');

  expect(await screen.findByText('No links are waiting to be used.')).toBeInTheDocument();
  expect(screen.queryByRole('list', { name: 'Pending invitations' })).not.toBeInTheDocument();
});

test('revoking asks first, then removes the link from the list', async () => {
  let current = pending;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'GET /invitations': () => ({ status: 200, body: current }),
    'POST /invitations/i1/revoke': () => {
      current = current.filter((i) => i.id !== 'i1');
      return { status: 204 };
    },
  });
  const { user } = renderApp('/users');

  await user.click(within(await pendingRow('wrong@example.test')).getByRole('button', { name: 'Revoke the link for wrong@example.test' }));
  const confirm = screen.getByRole('group', { name: 'Confirm revoking the link for wrong@example.test' });
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
  await user.click(within(confirm).getByRole('button', { name: 'Revoke now' }));

  expect(await screen.findByRole('status')).toHaveTextContent('The invitation for wrong@example.test no longer works.');
  expect(api.calls.find((c) => c.path === '/invitations/i1/revoke')?.headers['x-xsrf-token']).toBe('csrf-signed-in');
  await within(await screen.findByRole('list', { name: 'Pending invitations' })).findByText('lead@example.test');
  expect(screen.queryByText('wrong@example.test')).not.toBeInTheDocument();
});

test('cancelling a revoke sends nothing', async () => {
  const api = fakeApi({ 'GET /auth/me': admin, 'GET /invitations': { status: 200, body: pending }, 'GET /users': { status: 200, body: users } });
  const { user } = renderApp('/users');

  await user.click(within(await pendingRow('lead@example.test')).getByRole('button', { name: 'Revoke the link for lead@example.test' }));
  await user.click(screen.getByRole('button', { name: 'Cancel' }));

  expect(screen.queryByRole('group', { name: /Confirm revoking/ })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
});

test('a link used meanwhile gets the server’s answer and the list refreshes', async () => {
  let current = pending;
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'GET /invitations': () => ({ status: 200, body: current }),
    'POST /invitations/i2/revoke': () => {
      current = current.filter((i) => i.id !== 'i2');
      return { status: 404, body: { title: 'No pending invitation with that id', detail: 'It may have been used, expired or revoked already.' } };
    },
  });
  const { user } = renderApp('/users');

  await user.click(within(await pendingRow('lead@example.test')).getByRole('button', { name: 'Revoke the link for lead@example.test' }));
  await user.click(screen.getByRole('button', { name: 'Revoke now' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('lead@example.test: No pending invitation with that id. It may have been used, expired or revoked already.');
  await waitFor(() => expect(within(screen.getByRole('list', { name: 'Pending invitations' })).queryByText('lead@example.test')).not.toBeInTheDocument());
});

test('a new invitation shows up in the pending list', async () => {
  let current: PendingInvitation[] = [];
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    'GET /invitations': () => ({ status: 200, body: current }),
    'POST /invitations': () => {
      current = pending.slice(0, 1).map((i) => ({ ...i, email: 'new@example.test' }));
      return { status: 201, body: { link: 'https://reviews.example.test/accept#token=abc', expiresAt: '2026-12-23T09:00:00Z' } };
    },
  });
  const { user } = renderApp('/users');

  await screen.findByText('No links are waiting to be used.');
  await user.type(screen.getByLabelText('Email'), 'new@example.test');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));

  expect(await pendingRow('new@example.test')).toBeInTheDocument();
});

test('if the pending list can’t load, the rest of the page still works', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /invitations': { status: 500, body: {} }, 'GET /users': { status: 200, body: users } });
  renderApp('/users');

  expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load the pending invitations.');
  expect(await screen.findByRole('list', { name: 'Users' })).toBeInTheDocument();
});

test('a linked company account is shown, and another admin can unlink it', async () => {
  let linked = true;
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /invitations': noInvitations,
    'GET /users': () => ({ status: 200, body: users.map((u) => (u.id === 'u2' ? { ...u, ssoLinked: linked } : u)) }),
    'POST /users/u2/sso-unlink': () => {
      linked = false;
      return { status: 200, body: { user: users[1], setupLink: null } };
    },
  });
  const { user } = renderApp('/users');

  expect(within(await row('lead@example.test')).getByText(/Signs in with a company account/)).toBeInTheDocument();
  expect(within(await row('admin@example.test')).queryByRole('button', { name: /Unlink/ })).not.toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Unlink the company account of lead@example.test' }));

  expect(await screen.findByRole('status')).toHaveTextContent('lead@example.test’s company account is unlinked. They sign in with their password again');
  await waitFor(() => expect(screen.queryByRole('button', { name: /Unlink/ })).not.toBeInTheDocument());
  expect(api.calls.some((c) => c.path === '/users/u2/sso-unlink')).toBe(true);
});

test('unlinking someone without a password gives a link to set one', async () => {
  const joined = { ...users[1], ssoLinked: true, hasPassword: false };
  fakeApi({
    'GET /auth/me': admin,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: [users[0], joined] },
    'POST /users/u2/sso-unlink': {
      status: 200,
      body: { user: { ...joined, ssoLinked: false }, setupLink: { link: 'https://reviews.example.test/accept#token=t1', expiresAt: '2026-12-06T10:30:00Z' } },
    },
  });
  const { user } = renderApp('/users');

  expect(within(await row('lead@example.test')).getByText(/No password/)).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Unlink the company account of lead@example.test' }));

  expect(await screen.findByLabelText('Set-up link')).toHaveValue('https://reviews.example.test/accept#token=t1');
  expect(screen.getByText(/can’t sign in until they set one/)).toBeInTheDocument();
});

test('someone without a password can be sent a set-up link before becoming an Admin', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /invitations': noInvitations,
    'GET /users': { status: 200, body: [users[0], { ...users[1], ssoLinked: true, hasPassword: false }] },
    'POST /users/u2/totp-reset': { status: 200, body: { link: 'https://reviews.example.test/accept#token=t2', expiresAt: '2026-12-06T10:30:00Z' } },
  });
  const { user } = renderApp('/users');

  await user.click(await screen.findByRole('button', { name: 'Set-up link for lead@example.test' }));
  expect(screen.getByText(/set a password and an authenticator app, which an Admin needs/)).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Make the link' }));

  expect(await screen.findByLabelText('Set-up link')).toHaveValue('https://reviews.example.test/accept#token=t2');
  expect(api.calls.some((c) => c.path === '/users/u2/totp-reset')).toBe(true);
});
