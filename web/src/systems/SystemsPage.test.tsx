import { screen, waitFor, within } from '@testing-library/react';
import { csrf, fakeApi, me, type Call } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { Account, ConnectedSystem, SyncRun } from './api';

const aws: ConnectedSystem = {
  id: 's1',
  name: 'AWS',
  kind: 'csv',
  ownerUserId: null,
  createdAt: '2026-11-01T09:00:00Z',
  lastSyncAt: '2026-12-09T14:03:27Z',
};
const github: ConnectedSystem = { ...aws, id: 's2', name: 'GitHub acme', kind: 'github', lastSyncAt: null };

const users = {
  status: 200,
  body: [
    { id: 'u1', email: 'lead@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    { id: 'u2', email: 'owner@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    { id: 'u3', email: 'gone@example.test', role: 'member', totpEnabled: false, disabledAt: '2026-06-01T00:00:00Z', createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    { id: 'u4', email: 'audit@example.test', role: 'auditor', totpEnabled: true, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  ],
};

const run: SyncRun = {
  id: 'r1',
  source: 'csv_upload',
  status: 'succeeded',
  startedAt: '2026-12-09T14:03:00Z',
  finishedAt: '2026-12-09T14:03:01Z',
  counts: { grantsAdded: 3, grantsRemoved: 0 },
  error: null,
};

const accountsOf = (system: string, undecided = true) => `GET /accounts?systemId=${system}${undecided ? '&undecided=true' : ''}&page=1&pageSize=50`;
const noAccounts = { status: 200, body: { items: [], total: 0 } };

test('admins and auditors get a Systems link, members don’t', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'member' }), 'GET /reviews/items?page=1&pageSize=100&state=open': { status: 200, body: { items: [], total: 0 } } });
  renderApp('/reviews');

  const nav = await screen.findByRole('navigation', { name: 'Main' });
  expect(within(nav).getByRole('link', { name: 'My reviews' })).toBeInTheDocument();
  expect(within(nav).queryByRole('link', { name: 'Systems' })).not.toBeInTheDocument();
});

test('a member who types the address sees no access, and nothing is asked of the API', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'member' }) });
  renderApp('/systems');

  expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
  expect(api.calls.some((c) => c.path.startsWith('/systems'))).toBe(false);
});

test('the list shows each system’s kind and last successful sync', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'auditor' }), 'GET /systems': { status: 200, body: [aws, github] } });
  renderApp('/systems');

  const items = within(await screen.findByRole('list', { name: 'Systems' })).getAllByRole('listitem');
  expect(items[0]).toHaveTextContent('AWS');
  expect(items[0]).toHaveTextContent('CSV upload');
  expect(items[0]).toHaveTextContent('Last synced 2026-12-09 14:03 UTC');
  expect(items[1]).toHaveTextContent('GitHub acme');
  expect(items[1]).toHaveTextContent('Never synced');
  expect(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Systems' })).toBeInTheDocument();
});

test('an auditor can look but gets no form to add a system', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'auditor' }), 'GET /systems': { status: 200, body: [aws] } });
  renderApp('/systems');

  await screen.findByRole('link', { name: 'AWS' });
  expect(screen.queryByRole('heading', { name: 'Add a system' })).not.toBeInTheDocument();
  // The users list is for admins only; an auditor's page must not ask for it.
  expect(api.calls.some((c) => c.path === '/users')).toBe(false);
});

test('an admin adds a CSV system with an owner, and the list reloads', async () => {
  const systems = [aws];
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': () => ({ status: 200, body: systems }),
    'GET /users': users,
    'POST /systems': (call) => {
      const created = { ...aws, id: 's9', name: (call.body as { name: string }).name, lastSyncAt: null };
      systems.push(created);
      return { status: 201, body: created };
    },
  });
  const { user } = renderApp('/systems');

  await user.type(await screen.findByLabelText('Name'), '  Okta  ');
  const owner = screen.getByLabelText('Owner');
  // Disabled users and auditors can't own a system.
  expect(within(owner).queryByRole('option', { name: 'gone@example.test' })).not.toBeInTheDocument();
  expect(within(owner).queryByRole('option', { name: 'audit@example.test' })).not.toBeInTheDocument();
  await user.selectOptions(owner, 'owner@example.test');
  await user.click(screen.getByRole('button', { name: 'Add system' }));

  expect(await screen.findByRole('status')).toHaveTextContent('Added Okta.');
  expect(await screen.findByRole('link', { name: 'Okta' })).toBeInTheDocument();
  expect(api.calls.find((c) => c.method === 'POST')?.body).toEqual({ name: 'Okta', kind: 'csv', ownerUserId: 'u2' });
});

test('a GitHub system needs a numeric installation ID before anything is sent', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'admin' }), 'GET /systems': { status: 200, body: [] }, 'GET /users': users });
  const { user } = renderApp('/systems');

  await user.type(await screen.findByLabelText('Name'), 'GitHub acme');
  await user.click(screen.getByRole('radio', { name: /GitHub organisation/ }));
  await user.type(screen.getByLabelText('Installation ID'), '1e3');
  await user.click(screen.getByRole('button', { name: 'Add system' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('The installation ID is the number');
  expect(screen.getByLabelText('Installation ID')).toHaveAttribute('aria-invalid', 'true');
  expect(screen.getByLabelText('Name')).toHaveAttribute('aria-invalid', 'false');
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
});

test('an empty name is refused on the page', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'admin' }), 'GET /systems': { status: 200, body: [] }, 'GET /users': users });
  const { user } = renderApp('/systems');

  await user.type(await screen.findByLabelText('Name'), '   ');
  await user.click(screen.getByRole('button', { name: 'Add system' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('Give the system a name');
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
});

test('the server’s reason is shown when the name or installation is taken', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': { status: 200, body: [aws] },
    'GET /users': users,
    'POST /systems': { status: 409, body: { title: 'That GitHub installation already has a system' } },
  });
  const { user } = renderApp('/systems');

  await user.type(await screen.findByLabelText('Name'), 'GitHub again');
  await user.click(screen.getByRole('radio', { name: /GitHub organisation/ }));
  await user.type(screen.getByLabelText('Installation ID'), '4242');
  await user.click(screen.getByRole('button', { name: 'Add system' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That GitHub installation already has a system');
});

test('a system page lists its sync runs with their counts and errors', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /systems': { status: 200, body: [aws] },
    'GET /systems/s1/sync-runs': {
      status: 200,
      body: [run, { ...run, id: 'r0', status: 'failed', counts: {}, error: 'Row 4: unknown column "role"' }],
    },
  });
  renderApp('/systems/s1');

  expect(await screen.findByRole('heading', { name: 'AWS' })).toBeInTheDocument();
  const runs = await within(screen.getByRole('region', { name: 'Sync runs' })).findAllByRole('listitem');
  expect(runs[0]).toHaveTextContent('Succeeded · 2026-12-09 14:03 UTC · CSV upload');
  expect(runs[0]).toHaveTextContent('grants added 3, grants removed 0');
  expect(runs[1]).toHaveTextContent('Failed');
  expect(runs[1]).toHaveTextContent('Row 4: unknown column "role"');
  expect(screen.queryByRole('button', { name: 'Sync from GitHub now' })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Change owner' })).not.toBeInTheDocument();
});

test('an unknown system id says so', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'admin' }), 'GET /systems': { status: 200, body: [aws] } });
  renderApp('/systems/nope');

  expect(await screen.findByRole('heading', { name: 'System not found' })).toBeInTheDocument();
});

test('an admin syncs a GitHub system and the page follows the job until it’s done', async () => {
  let polls = 0;
  let runs: SyncRun[] = [];
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': { status: 200, body: [github] },
    'GET /users': users,
    [accountsOf('s2')]: noAccounts,
    'GET /systems/s2/sync-runs': () => ({ status: 200, body: runs }),
    'POST /systems/s2/sync': { status: 202, body: { jobId: 'j1' } },
    'GET /jobs/j1': () => {
      polls += 1;
      if (polls < 2) {
        return { status: 200, body: { id: 'j1', status: 'running', lastError: null } };
      }
      runs = [{ ...run, source: 'github_fetch' }];
      return { status: 200, body: { id: 'j1', status: 'succeeded', lastError: null } };
    },
  });
  const { user } = renderApp('/systems/s2');

  await user.click(await screen.findByRole('button', { name: 'Sync from GitHub now' }));
  expect(await screen.findByText('Syncing… this page updates when it’s done.')).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Sync from GitHub now' })).toBeDisabled();

  expect(await screen.findByText('Sync finished. The run is listed below.', undefined, { timeout: 4000 })).toBeInTheDocument();
  await waitFor(() => expect(within(screen.getByRole('region', { name: 'Sync runs' })).getByText(/GitHub/)).toBeInTheDocument());
  expect(screen.getByRole('button', { name: 'Sync from GitHub now' })).toBeEnabled();
  expect(api.calls.filter((c: Call) => c.path === '/jobs/j1')).toHaveLength(2);
});

test('a sync already running is reported, not queued twice', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': { status: 200, body: [github] },
    'GET /users': users,
    [accountsOf('s2')]: noAccounts,
    'GET /systems/s2/sync-runs': { status: 200, body: [] },
    'POST /systems/s2/sync': { status: 409, body: { title: 'A sync of this system is already queued or running' } },
  });
  const { user } = renderApp('/systems/s2');

  await user.click(await screen.findByRole('button', { name: 'Sync from GitHub now' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('A sync of this system is already queued or running');
});

test('a failed job shows its error', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': { status: 200, body: [github] },
    'GET /users': users,
    [accountsOf('s2')]: noAccounts,
    'GET /systems/s2/sync-runs': { status: 200, body: [] },
    'POST /systems/s2/sync': { status: 202, body: { jobId: 'j1' } },
    'GET /jobs/j1': { status: 200, body: { id: 'j1', status: 'failed', lastError: 'GitHub said 401: the App key is wrong' } },
  });
  const { user } = renderApp('/systems/s2');

  await user.click(await screen.findByRole('button', { name: 'Sync from GitHub now' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('The sync failed: GitHub said 401: the App key is wrong');
});

test('an admin moves a system off an owner who can’t own it any more', async () => {
  let system: ConnectedSystem = { ...aws, ownerUserId: 'u4' };
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /auth/csrf': csrf,
    'GET /systems': () => ({ status: 200, body: [system] }),
    'GET /systems/s1/sync-runs': { status: 200, body: [] },
    'GET /users': users,
    [accountsOf('s1')]: noAccounts,
    'PATCH /systems/s1': (call) => {
      system = { ...system, ...(call.body as Partial<ConnectedSystem>) };
      return { status: 200, body: system };
    },
  });
  const { user } = renderApp('/systems/s1');

  const owner = await screen.findByRole('combobox', { name: 'Owner' });
  await waitFor(() => expect(owner).toHaveValue('u4'));
  expect(within(owner).getByRole('option', { name: 'audit@example.test (Auditor, can’t own)' })).toBeInTheDocument();
  expect(within(owner).queryByRole('option', { name: /gone@example.test/ })).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Change owner' })).toBeDisabled();

  await user.selectOptions(owner, 'owner@example.test');
  await user.click(screen.getByRole('button', { name: 'Change owner' }));

  expect(await screen.findByRole('status')).toHaveTextContent('Owner changed.');
  const patch = api.calls.find((c: Call) => c.method === 'PATCH');
  expect(patch?.body).toEqual({ ownerUserId: 'u2' });
  expect(patch?.headers['x-xsrf-token']).toBe('csrf-signed-in');
  await waitFor(() => expect(screen.getByRole('button', { name: 'Change owner' })).toBeDisabled());
  expect(within(owner).queryByRole('option', { name: /audit@example.test/ })).not.toBeInTheDocument();
});

test('choosing no owner sends null, and a refusal is shown in words', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /auth/csrf': csrf,
    'GET /systems': { status: 200, body: [{ ...aws, ownerUserId: 'u2' }] },
    'GET /systems/s1/sync-runs': { status: 200, body: [] },
    'GET /users': users,
    [accountsOf('s1')]: noAccounts,
    'PATCH /systems/s1': { status: 400, body: { title: 'One or more validation errors occurred.', errors: { ownerUserId: ['The owner must be an active user who isn’t an Auditor.'] } } },
  });
  const { user } = renderApp('/systems/s1');

  const owner = await screen.findByRole('combobox', { name: 'Owner' });
  await waitFor(() => expect(owner).toHaveValue('u2'));
  await user.selectOptions(owner, 'No owner');
  await user.click(screen.getByRole('button', { name: 'Change owner' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('The owner must be an active user who isn’t an Auditor.');
  expect(api.calls.find((c: Call) => c.method === 'PATCH')?.body).toEqual({ ownerUserId: null });
  expect(screen.queryByText('Owner changed.')).not.toBeInTheDocument();
});

const sam = { employeeId: 'E7', name: 'Sam Lee', email: 'sam.lee@example.test', status: 'left' as const };
const accounts: Account[] = [
  { id: 'a1', login: 'samlee92', email: null, linkSource: null, person: null, suggestion: sam },
  { id: 'a2', login: 'deploy-bot', email: null, linkSource: null, person: null, suggestion: null },
];

function accountsApi(extra: Parameters<typeof fakeApi>[0] = {}) {
  let list = accounts;
  const decide = (id: string, change: Partial<Account>) => () => {
    const decided = { ...accounts.find((a) => a.id === id), suggestion: null, linkSource: 'manual' as const, ...change } as Account;
    list = list.filter((a) => a.id !== id);
    return { status: 200, body: decided };
  };
  return fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /auth/csrf': csrf,
    'GET /systems': { status: 200, body: [github] },
    'GET /users': users,
    'GET /systems/s2/sync-runs': { status: 200, body: [] },
    [accountsOf('s2')]: () => ({ status: 200, body: { items: list, total: list.length } }),
    'PUT /accounts/a1/person': decide('a1', { person: sam }),
    'PUT /accounts/a2/person': decide('a2', {}),
    ...extra,
  });
}

test('a suggested person is linked in one click, and a bot is marked as nobody’s', async () => {
  const api = accountsApi();
  const { user } = renderApp('/systems/s2');

  expect(await screen.findByText('Could be Sam Lee (E7), sam.lee@example.test, has left')).toBeInTheDocument();
  expect(screen.getByText(/People choose their own logins, so check before you link/)).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Link samlee92 to Sam Lee' }));
  expect(await screen.findByText('samlee92 is now linked to Sam Lee (E7).')).toBeInTheDocument();
  await waitFor(() => expect(screen.queryByText('samlee92')).not.toBeInTheDocument());

  expect(screen.queryByRole('button', { name: /^Link deploy-bot/ })).not.toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Choose the person for deploy-bot' }));
  await user.click(within(screen.getByRole('form', { name: 'Person for deploy-bot' })).getByRole('button', { name: 'No person' }));

  expect(await screen.findByText('Nothing left to link.')).toBeInTheDocument();
  expect(api.calls.filter((c) => c.method === 'PUT').map((c) => c.body)).toEqual([{ employeeId: 'E7' }, { personId: null }]);
});

test('all accounts can be listed to fix a wrong link, and a refusal is shown', async () => {
  const linked: Account = { id: 'a3', login: 'kim', email: 'kim@example.test', linkSource: 'email', person: { ...sam, name: 'Kim', employeeId: 'E8', status: 'active' }, suggestion: null };
  accountsApi({
    [accountsOf('s2', false)]: { status: 200, body: { items: [linked], total: 1 } },
    'PUT /accounts/a3/person': { status: 400, body: { errors: { employeeId: ['Nobody in the HR data has that employee ID.'] } } },
  });
  const { user } = renderApp('/systems/s2');

  await user.selectOptions(await screen.findByLabelText('Show'), 'All accounts');
  expect(await screen.findByText('Kim (E8), matched by email')).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Choose the person for kim' }));
  await user.type(screen.getByLabelText('Employee ID'), 'E99');
  await user.click(within(screen.getByRole('form', { name: 'Person for kim' })).getByRole('button', { name: 'Link' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('kim: Nobody in the HR data has that employee ID.');
});
