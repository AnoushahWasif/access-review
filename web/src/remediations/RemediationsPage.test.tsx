import { screen, within } from '@testing-library/react';
import { csrf, fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { User } from '../users/api';
import type { Remediation, RemediationPage } from './api';

const member = me({ email: 'owner@example.test', role: 'member' });
const admin = me({ email: 'admin@example.test', role: 'admin' });

const base: Remediation = {
  id: 'r1',
  campaignId: 'c1',
  campaignName: 'Q4 GitHub review',
  systemName: 'GitHub',
  accountLogin: 'octo-dev',
  personName: 'Dev Person',
  entitlement: 'admin',
  status: 'open',
  ownerUserId: 'u1',
  ownerEmail: 'owner@example.test',
  needsOwner: false,
  dueOn: '2026-12-31',
  overdue: false,
  markedDoneAt: null,
  verifiedAt: null,
  timesReopened: 0,
};

const pageOf = (items: Remediation[], total = items.length): { status: number; body: RemediationPage } => ({
  status: 200,
  body: { items, total, page: 1, pageSize: 50 },
});

const openQuery = 'GET /remediations?status=open&page=1&pageSize=50';

const users: User[] = [
  { id: 'u1', email: 'admin@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-12-01T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u2', email: 'gone@example.test', role: 'member', totpEnabled: false, disabledAt: '2026-12-10T09:00:00Z', createdAt: '2026-12-01T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u3', email: 'new@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-12-01T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  { id: 'u4', email: 'auditor@example.test', role: 'auditor', totpEnabled: true, disabledAt: null, createdAt: '2026-12-01T09:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
];

const row = async () => {
  const [first] = within(await screen.findByRole('list', { name: 'Remediations' })).getAllByRole('listitem');
  if (!first) throw new Error('no rows');
  return first;
};

test('an owner sees their open removals and can mark one done', async () => {
  let items = [base];
  const api = fakeApi({
    'GET /auth/me': member,
    'GET /auth/csrf': csrf,
    [openQuery]: () => pageOf(items),
    'POST /remediations/r1/done': () => {
      items = [];
      return { status: 200, body: { ...base, status: 'marked_done', markedDoneAt: '2026-12-24T10:00:00Z' } };
    },
  });
  const { user } = renderApp('/remediations');

  const r = await row();
  expect(within(r).getByText(/octo-dev/)).toHaveTextContent('octo-dev (Dev Person): admin on GitHub');
  expect(within(r).queryByText(/owner owner@example.test/)).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Hand over/ })).not.toBeInTheDocument();

  await user.click(within(r).getByRole('button', { name: 'Mark done: octo-dev, admin on GitHub' }));

  expect(await screen.findByRole('status')).toHaveTextContent('octo-dev, admin on GitHub is marked done. The next sync of GitHub confirms it’s gone.');
  expect(api.calls.find((c) => c.method === 'POST')?.headers['x-xsrf-token']).toBe('csrf-signed-in');
  expect(await screen.findByText('Nothing for you to remove.')).toBeInTheDocument();
});

test('nobody else gets a Mark done button, even an admin', async () => {
  fakeApi({ 'GET /auth/me': admin, [openQuery]: pageOf([{ ...base, ownerUserId: 'u9', ownerEmail: 'someone@example.test' }]) });
  renderApp('/remediations');

  const r = await row();
  expect(within(r).getByText(/owner someone@example.test/)).toBeInTheDocument();
  expect(within(r).queryByRole('button', { name: /Mark done/ })).not.toBeInTheDocument();
});

test('a refused Mark done is shown in words', async () => {
  fakeApi({
    'GET /auth/me': member,
    'GET /auth/csrf': csrf,
    [openQuery]: pageOf([base]),
    'POST /remediations/r1/done': { status: 409, body: { title: 'Already verified' } },
  });
  const { user } = renderApp('/remediations');

  await user.click(within(await row()).getByRole('button', { name: /Mark done/ }));

  expect(await screen.findByRole('alert')).toHaveTextContent('octo-dev, admin on GitHub: Already verified');
});

test('the status filter asks the server again from page 1', async () => {
  const api = fakeApi({
    'GET /auth/me': member,
    [openQuery]: pageOf([base]),
    'GET /remediations?status=verified&page=1&pageSize=50': pageOf([
      { ...base, status: 'verified', markedDoneAt: '2026-12-20T09:00:00Z', verifiedAt: '2026-12-21T09:00:00Z' },
    ]),
    'GET /remediations?page=1&pageSize=50': pageOf([base]),
  });
  const { user } = renderApp('/remediations');
  await row();

  await user.selectOptions(screen.getByLabelText('Show'), 'Verified');
  await screen.findByText(/Verified by a sync/);
  expect(await row()).toHaveTextContent('verified 2026-12-21 09:00 UTC');
  expect(screen.queryByRole('button', { name: /Mark done/ })).not.toBeInTheDocument();

  await user.selectOptions(screen.getByLabelText('Show'), 'All');
  expect(await screen.findByText('1 remediation')).toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/remediations?page=1&pageSize=50')).toBe(true);
});

test('more than one page shows Previous and Next', async () => {
  fakeApi({
    'GET /auth/me': member,
    [openQuery]: pageOf([base], 120),
    'GET /remediations?status=open&page=2&pageSize=50': {
      status: 200,
      body: { items: [{ ...base, id: 'r2', accountLogin: 'second-page' }], total: 120, page: 2, pageSize: 50 },
    },
  });
  const { user } = renderApp('/remediations');
  await row();

  expect(screen.getByText('Page 1 of 3')).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Previous' })).toBeDisabled();
  await user.click(screen.getByRole('button', { name: 'Next' }));

  expect(await screen.findByText(/second-page/)).toBeInTheDocument();
  expect(screen.getByText('Page 2 of 3')).toBeInTheDocument();
});

test('an admin hands a stuck one to an enabled, non-auditor user with a reason', async () => {
  const stuck = { ...base, ownerUserId: 'u2', ownerEmail: 'gone@example.test', needsOwner: true, overdue: true };
  let items = [stuck];
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    [openQuery]: () => pageOf(items),
    'PUT /remediations/r1/owner': () => {
      const moved = { ...stuck, ownerUserId: 'u3', ownerEmail: 'new@example.test', needsOwner: false };
      items = [moved];
      return { status: 200, body: moved };
    },
  });
  const { user } = renderApp('/remediations');

  const r = await row();
  expect(within(r).getByText(/overdue/)).toBeInTheDocument();
  expect(within(r).getByText(/Its owner is disabled, so nobody can mark it done\. Hand it to someone/)).toBeInTheDocument();

  await user.click(within(r).getByRole('button', { name: 'Hand over: octo-dev, admin on GitHub' }));
  const form = screen.getByRole('form', { name: 'Hand over octo-dev, admin on GitHub' });
  const select = within(form).getByLabelText('New owner');
  await within(form).findByRole('option', { name: 'new@example.test' });
  expect(within(select).getAllByRole('option').map((o) => o.textContent)).toEqual(['Choose…', 'admin@example.test', 'new@example.test']);

  await user.click(within(form).getByRole('button', { name: 'Hand over' }));
  expect(within(form).getByRole('alert')).toHaveTextContent('Choose the new owner.');
  await user.selectOptions(select, 'new@example.test');
  await user.click(within(form).getByRole('button', { name: 'Hand over' }));
  expect(within(form).getByRole('alert')).toHaveTextContent('Write why.');
  expect(api.calls.some((c) => c.method === 'PUT')).toBe(false);

  await user.type(within(form).getByLabelText('Reason'), '  Old owner left the team  ');
  await user.click(within(form).getByRole('button', { name: 'Hand over' }));

  expect(await screen.findByRole('status')).toHaveTextContent('octo-dev, admin on GitHub now belongs to new@example.test.');
  expect(api.calls.find((c) => c.method === 'PUT')?.body).toEqual({ ownerUserId: 'u3', reason: 'Old owner left the team' });
  expect(await screen.findByText(/owner new@example.test/)).toBeInTheDocument();
  expect(screen.queryByText(/nobody can mark it done/)).not.toBeInTheDocument();
});

test('the server’s reason for refusing a hand-over is shown in the form', async () => {
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /users': { status: 200, body: users },
    [openQuery]: pageOf([base]),
    'PUT /remediations/r1/owner': { status: 409, body: { title: 'That user is the person whose access this is' } },
  });
  const { user } = renderApp('/remediations');

  await user.click(within(await row()).getByRole('button', { name: /Hand over/ }));
  const form = screen.getByRole('form', { name: /Hand over/ });
  await user.selectOptions(await within(form).findByLabelText('New owner'), await within(form).findByRole('option', { name: 'new@example.test' }));
  await user.type(within(form).getByLabelText('Reason'), 'Team change');
  await user.click(within(form).getByRole('button', { name: 'Hand over' }));

  expect(await within(form).findByRole('alert')).toHaveTextContent('That user is the person whose access this is');
});

test('a remediation with no owner says so, and members are told an admin can fix it', async () => {
  fakeApi({ 'GET /auth/me': member, [openQuery]: pageOf([{ ...base, ownerUserId: null, ownerEmail: null, needsOwner: true }]) });
  renderApp('/remediations');

  expect(await screen.findByText(/Nobody owns this/)).toHaveTextContent('Nobody owns this, so nobody can mark it done. An Admin can hand it to someone else.');
});

test('a failed load says so', async () => {
  fakeApi({ 'GET /auth/me': member, [openQuery]: { status: 500, body: { title: 'Server error' } } });
  renderApp('/remediations');

  expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load the remediations.');
});
