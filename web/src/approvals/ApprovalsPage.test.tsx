import { screen, waitFor, within } from '@testing-library/react';
import { campaignItem, detail } from '../test/campaigns';
import { csrf, fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';
import { requestText } from './ApprovalsPage';
import type { Approval } from './api';

const admin = me({ email: 'admin@example.test', role: 'admin' });

function request(overrides: Partial<Approval> = {}): Approval {
  return {
    id: 'r1',
    kind: 'campaign_close',
    status: 'pending',
    requestedBy: 'u9',
    requestedByEmail: 'second@example.test',
    requestedAt: '2027-01-04T09:00:00Z',
    expiresAt: '2027-01-11T09:00:00Z',
    decidedByEmail: null,
    decidedAt: null,
    reason: 'Audit moved forward',
    campaignId: 'c1',
    campaignName: 'Q1 2027 review',
    item: null,
    items: 3,
    fromEmail: null,
    toEmail: null,
    email: null,
    role: null,
    fromRole: null,
    disabled: null,
    ...overrides,
  };
}

const list = (requests: Approval[], required = true) => ({ status: 200, body: { required, requests } });
const held = { status: 202, body: { approvalId: 'r1', expiresAt: '2027-01-11T09:00:00Z' } };

test('an admin reads what was asked for and approves it', async () => {
  let current = [request()];
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /approvals': () => list(current),
    'POST /approvals/r1/approve': () => {
      current = [request({ status: 'approved', decidedByEmail: 'admin@example.test', decidedAt: '2027-01-04T10:00:00Z' })];
      return { status: 200, body: { status: 'approved', invitation: null } };
    },
  });
  const { user } = renderApp('/approvals');

  const waiting = await screen.findByRole('list', { name: 'Waiting' });
  expect(waiting).toHaveTextContent('Close “Q1 2027 review” with 3 open items');
  expect(waiting).toHaveTextContent('Reason: Audit moved forward');
  expect(waiting).toHaveTextContent('Asked by second@example.test, 2027-01-04 09:00 UTC');
  await user.click(within(waiting).getByRole('button', { name: /^Approve/ }));

  expect(await screen.findByRole('status')).toHaveTextContent('Approved: Close “Q1 2027 review” with 3 open items.');
  expect(await screen.findByRole('list', { name: 'Settled' })).toHaveTextContent('Approved by admin@example.test, 2027-01-04 10:00 UTC');
  expect(screen.getByText('Nothing is waiting.')).toBeInTheDocument();
  expect(api.calls.filter((c) => c.method === 'POST')).toHaveLength(1);
});

test('your own request can only be withdrawn', async () => {
  const api = fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /approvals': list([request({ requestedBy: 'u1' })]),
    'POST /approvals/r1/reject': { status: 200, body: { status: 'withdrawn' } },
  });
  const { user } = renderApp('/approvals');

  const withdraw = await screen.findByRole('button', { name: /^Withdraw/ });
  expect(screen.queryByRole('button', { name: /^Approve/ })).not.toBeInTheDocument();
  await user.click(withdraw);

  expect(await screen.findByRole('status')).toHaveTextContent('Withdrawn: Close');
  expect(api.calls.some((c) => c.path === '/approvals/r1/reject')).toBe(true);
});

test('an auditor sees the requests but no buttons', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'auditor' }), 'GET /approvals': list([request()]) });
  renderApp('/approvals');

  expect(await screen.findByRole('list', { name: 'Waiting' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Approve|Reject|Withdraw/ })).not.toBeInTheDocument();
});

test('approving an invitation shows its link to the approver', async () => {
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /approvals': list([request({ kind: 'user_invite', email: 'new@example.test', role: 'auditor', campaignId: null, reason: null })]),
    'POST /approvals/r1/approve': {
      status: 200,
      body: { status: 'approved', invitation: { link: 'https://reviews.example.test/accept#token=abc', expiresAt: '2027-01-07T10:00:00Z' } },
    },
  });
  const { user } = renderApp('/approvals');

  await user.click(await screen.findByRole('button', { name: 'Approve: Invite new@example.test as Auditor' }));

  expect(await screen.findByLabelText('Invitation link')).toHaveValue('https://reviews.example.test/accept#token=abc');
  expect(screen.getByText(/not through whoever asked for it/)).toHaveTextContent('Send this link to new@example.test yourself');
});

test('a request that can’t go ahead any more says why and stays', async () => {
  fakeApi({
    'GET /auth/me': admin,
    'GET /auth/csrf': csrf,
    'GET /approvals': list([request()]),
    'POST /approvals/r1/approve': { status: 409, body: { title: 'The campaign is already closed' } },
  });
  const { user } = renderApp('/approvals');

  await user.click(await screen.findByRole('button', { name: /^Approve/ }));

  expect(await screen.findByRole('alert')).toHaveTextContent('The campaign is already closed');
  expect(screen.getByRole('button', { name: /^Reject/ })).toBeInTheDocument();
});

test('says so when the server doesn’t ask for a second admin', async () => {
  fakeApi({ 'GET /auth/me': admin, 'GET /approvals': list([], false) });
  renderApp('/approvals');

  expect(await screen.findByText(/This server doesn’t ask for a second Admin/)).toBeInTheDocument();
});

test.each([
  [request({ items: 1 }), 'Close “Q1 2027 review” with 1 open item'],
  [
    request({
      kind: 'item_reassign',
      item: { systemName: 'AWS', accountLogin: 'sam', entitlementName: 'Administrator', personName: null },
      fromEmail: 'lead@example.test',
      toEmail: 'other@example.test',
    }),
    'Move sam’s Administrator on AWS from lead@example.test to other@example.test',
  ],
  [
    request({ kind: 'reviewer_reassign', items: 12, fromEmail: 'lead@example.test', toEmail: 'other@example.test' }),
    'Move all open items from lead@example.test to other@example.test (12 open items when asked)',
  ],
  [request({ kind: 'user_change', email: 'x@example.test', role: 'admin', fromRole: 'member' }), 'Change x@example.test from Member to Admin'],
  [request({ kind: 'user_change', email: 'x@example.test', fromRole: 'auditor', disabled: false }), 'Enable x@example.test as Auditor'],
])('each kind of request reads as a sentence: %#', (r, text) => {
  expect(requestText(r)).toBe(text);
});

const campaign = {
  'GET /auth/me': admin,
  'GET /auth/csrf': csrf,
  'GET /campaigns/c1': { status: 200, body: detail() },
  'GET /campaigns/c1/items?page=1&pageSize=50': { status: 200, body: { items: [campaignItem()], total: 1, page: 1, pageSize: 50 } },
  'GET /users': {
    status: 200,
    body: [
      { id: 'u1', email: 'admin@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
      { id: 'u2', email: 'owner@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    ],
  },
  'GET /invitations': { status: 200, body: [] },
};
const waitingNote = /Nothing has changed yet: another Admin has to approve this by 2027-01-11 09:00 UTC/;

test('a held close says nothing has changed yet, and never “closed”', async () => {
  fakeApi({ ...campaign, 'POST /campaigns/c1/close': held });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Close the campaign…' }));
  await user.type(screen.getByLabelText(/^Reason/), 'Audit moved forward');
  await user.click(screen.getByRole('button', { name: 'Close now' }));

  expect(await screen.findByText(waitingNote)).toBeInTheDocument();
  expect(screen.queryByText(/^Closed/)).not.toBeInTheDocument();
  expect(screen.getAllByRole('link', { name: 'Approvals page' })[0]).toHaveAttribute('href', '/approvals');
});

test.each([
  ['Reassign', 'Reassign', 'PUT /campaigns/c1/items/i1/reviewer'],
  ['Move open items from gone@example.test', 'Move 1 open item', 'POST /campaigns/c1/reassign'],
])('a held move says nothing has changed yet: %s', async (openName, submitName, route) => {
  fakeApi({ ...campaign, [route]: held });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: openName }));
  const to = screen.getByLabelText('New reviewer');
  await within(to).findByRole('option', { name: 'owner@example.test' });
  await user.selectOptions(to, 'owner@example.test');
  await user.type(screen.getByLabelText('Reason'), 'On leave');
  await user.click(screen.getByRole('button', { name: submitName }));

  expect(await screen.findByText(waitingNote)).toBeInTheDocument();
  expect(screen.queryByText(/^Moved/)).not.toBeInTheDocument();
});

test('a held role change and a held invitation say so instead of “done”', async () => {
  fakeApi({ ...campaign, 'PATCH /users/u2': held, 'POST /invitations': held });
  const { user } = renderApp('/users');

  const row = within(await screen.findByRole('list', { name: 'Users' })).getByText('owner@example.test').closest('li') as HTMLElement;
  await user.selectOptions(within(row).getByLabelText('Role'), 'Auditor');
  expect(await screen.findByText(waitingNote)).toBeInTheDocument();
  expect(screen.queryByText(/is now/)).not.toBeInTheDocument();
  expect(within(row).getByLabelText('Role')).toHaveValue('member');

  await user.type(screen.getByLabelText('Email'), 'new@example.test');
  await user.click(screen.getByRole('button', { name: 'Make an invitation link' }));
  await waitFor(() => expect(screen.getAllByText(waitingNote)).toHaveLength(2));
  expect(screen.queryByLabelText('Invitation link')).not.toBeInTheDocument();
});
