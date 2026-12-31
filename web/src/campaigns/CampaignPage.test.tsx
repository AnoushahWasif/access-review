import { screen, waitFor, within } from '@testing-library/react';
import { campaignItem, detail, summary } from '../test/campaigns';
import { fakeApi, me, type Call } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { CampaignDetail } from './api';

const items = (list = [campaignItem()]) => ({ status: 200, body: { items: list, total: list.length, page: 1, pageSize: 50 } });
const firstItems = 'GET /campaigns/c1/items?page=1&pageSize=50';

const users = {
  status: 200,
  body: [
    { id: 'u1', email: 'lead@example.test', role: 'admin', totpEnabled: true, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    { id: 'u2', email: 'owner@example.test', role: 'member', totpEnabled: false, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: true, ssoLinked: false, hasPassword: true },
    { id: 'u3', email: 'gone@example.test', role: 'member', totpEnabled: false, disabledAt: '2026-12-01T00:00:00Z', createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
    { id: 'u4', email: 'audit@example.test', role: 'auditor', totpEnabled: true, disabledAt: null, createdAt: '2026-01-01T00:00:00Z', person: null, noPerson: false, ssoLinked: false, hasPassword: true },
  ],
};

function campaignApi(role: string, current: () => CampaignDetail, extra: Record<string, unknown> = {}) {
  return fakeApi({
    'GET /auth/me': me({ role }),
    'GET /campaigns/c1': () => ({ status: 200, body: current() }),
    [firstItems]: items(),
    ...extra,
  } as Parameters<typeof fakeApi>[0]);
}

test('progress by reviewer and by system, with disabled and overdue reviewers marked', async () => {
  campaignApi('auditor', () => detail());
  renderApp('/campaigns/c1');

  const reviewers = within(await screen.findByRole('region', { name: 'By reviewer' })).getAllByRole('listitem');
  expect(reviewers[1]).toHaveTextContent('gone@example.test');
  expect(reviewers[1]).toHaveTextContent('Disabled');
  expect(reviewers[1]).toHaveTextContent('49 decided, 1 open, 1 overdue');
  expect(within(screen.getByRole('region', { name: 'By system' })).getByRole('listitem')).toHaveTextContent('AWS199 decided, 1 open');
  expect(screen.getByText(/199 of 200 decided \(99%\)/)).toBeInTheDocument();
});

test('who was emailed, when and about what, and whose email is failing', async () => {
  campaignApi('auditor', () =>
    detail({
      reviewers: detail().reviewers.map((r) =>
        r.userId === 'u2' ? { ...r, lastReminder: { kind: 'due_soon', sentAt: '2026-12-28T08:01:30Z' } } : { ...r, reminderFailing: true },
      ),
    }),
  );
  renderApp('/campaigns/c1');

  const [owner, gone] = within(await screen.findByRole('region', { name: 'By reviewer' })).getAllByRole('listitem');
  expect(owner).toHaveTextContent('Last emailed 2026-12-28 08:01 UTC about the due date coming up');
  expect(owner).not.toHaveTextContent('couldn’t be sent');
  expect(gone).toHaveTextContent('A reminder email couldn’t be sent.');
  expect(gone).not.toHaveTextContent('Last emailed');
});

const withUnknown = () => detail({ reviewers: detail().reviewers.map((r) => ({ ...r, personKnown: r.userId !== 'u2' })) });

test('reviewers without an HR record are named, with the fix for whoever can make it', async () => {
  campaignApi('admin', withUnknown);
  renderApp('/campaigns/c1');

  const warning = (await screen.findByText('These reviewers aren’t linked to an HR record')).parentElement as HTMLElement;
  expect(within(warning).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['owner@example.test']);
  expect(within(warning).getByRole('link', { name: 'Users page' })).toHaveAttribute('href', '/users');
});

test('a draft with an unlinked reviewer can’t be started, and the page says how to fix it', async () => {
  campaignApi('admin', () => ({ ...withUnknown(), campaign: summary({ status: 'draft', decided: 0 }) }));
  renderApp('/campaigns/c1');

  expect(await screen.findByText(/The campaign can’t start until each one has a record or is marked as having none/)).toHaveTextContent(
    'or move their items to someone else below.',
  );
  expect(screen.getByRole('button', { name: 'Activate' })).toBeDisabled();
  expect(screen.queryByText(/You can’t set your own record/)).not.toBeInTheDocument();
});

test('an Admin who is the unlinked reviewer is told that someone else has to fix it', async () => {
  campaignApi('admin', () => ({
    ...detail({ reviewers: detail().reviewers.map((r, i) => (i === 0 ? { ...r, email: me().body.email, personKnown: false } : r)) }),
    campaign: summary({ status: 'draft', decided: 0 }),
  }));
  renderApp('/campaigns/c1');

  expect(await screen.findByText(/You can’t set your own record: ask another Admin, or move your items/)).toBeInTheDocument();
});

test('an auditor sees the warning without a link they can’t use, and a closed campaign has none', async () => {
  campaignApi('auditor', withUnknown);
  const { unmount } = renderApp('/campaigns/c1');
  expect(await screen.findByText(/An Admin can set their HR record/)).toBeInTheDocument();
  expect(screen.queryByRole('link', { name: 'Users page' })).not.toBeInTheDocument();
  unmount();

  campaignApi('auditor', () => ({ ...withUnknown(), campaign: { ...withUnknown().campaign, status: 'closed' } }));
  renderApp('/campaigns/c1');
  await screen.findByRole('link', { name: /Download the evidence/ });
  expect(screen.queryByText('These reviewers aren’t linked to an HR record')).not.toBeInTheDocument();
});

test('items show the person, the hints and the reviewer', async () => {
  campaignApi('auditor', () => detail());
  renderApp('/campaigns/c1');

  const item = within(await screen.findByRole('list', { name: 'Items' })).getAllByRole('listitem')[0];
  expect(item).toHaveTextContent('Sam Lee · sam, Administrator on AWS');
  expect(item).toHaveTextContent('Reviewer: gone@example.test');
  expect(item).toHaveTextContent('Left the company on 2026-11-30');
  expect(item).toHaveTextContent('Open');
});

test('an auditor gets no controls that change anything', async () => {
  const api = campaignApi('auditor', () => detail());
  renderApp('/campaigns/c1');

  await screen.findByRole('list', { name: 'Items' });
  expect(screen.queryByRole('button', { name: /Close the campaign/ })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Reassign' })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Move open items/ })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Activate' })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/users')).toBe(false);
});

test('filters ask the server for matching items and start again from page 1', async () => {
  const api = campaignApi('auditor', () => detail(), {
    'GET /campaigns/c1/items?page=1&pageSize=50&reviewerUserId=u3': items(),
    'GET /campaigns/c1/items?page=1&pageSize=50&reviewerUserId=u3&system=AWS&state=open': items([]),
  });
  const { user } = renderApp('/campaigns/c1');

  await user.selectOptions(await screen.findByLabelText('Reviewer'), 'gone@example.test');
  await user.selectOptions(screen.getByLabelText('System'), 'AWS');
  await user.selectOptions(screen.getByLabelText('State'), 'Open');

  expect(await screen.findByText('No items match.')).toBeInTheDocument();
  expect(api.calls.some((c) => c.path === '/campaigns/c1/items?page=1&pageSize=50&reviewerUserId=u3&system=AWS&state=open')).toBe(true);
});

test('a pending snapshot is followed until it’s ready', async () => {
  let checks = 0;
  campaignApi('admin', () => {
    checks += 1;
    return checks < 2
      ? detail({ reviewers: [], systems: [] }, { status: 'draft', snapshotStatus: 'pending', snapshotAt: null, items: 0, decided: 0 })
      : detail({}, { status: 'draft', decided: 0 });
  });
  renderApp('/campaigns/c1');

  expect(await screen.findByText(/Copying the grants into this campaign/)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Activate' })).toBeDisabled();
  expect(await screen.findByText(/Grants as of 2027-01-02 08:00 UTC/, undefined, { timeout: 4000 })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Activate' })).toBeEnabled();
});

test('a failed snapshot says the campaign can’t be used, with the problems', async () => {
  campaignApi('admin', () =>
    detail({ snapshotProblems: ['GitHub acme: no successful sync in the last 7 days'], reviewers: [], systems: [] }, { status: 'draft', snapshotStatus: 'failed' }),
  );
  renderApp('/campaigns/c1');

  expect(await screen.findByRole('alert')).toHaveTextContent('The snapshot failed, so this campaign can’t be used.');
  expect(screen.getByText('GitHub acme: no successful sync in the last 7 days')).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Activate' })).toBeDisabled();
});

test('activating a draft with items on a disabled reviewer says what to do', async () => {
  const api = campaignApi('admin', () => detail({}, { status: 'draft', decided: 0 }), {
    'POST /campaigns/c1/activate': { status: 409, body: { title: 'Some items are assigned to a disabled user', items: 3 } },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Activate' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('3 items are assigned to a disabled user. Reassign them below, then activate.');
  expect(api.calls.find((c) => c.path === '/campaigns/c1/activate')?.headers['x-xsrf-token']).toBe('csrf-signed-in');
});

test('activating reloads the campaign as active', async () => {
  let status: 'draft' | 'active' = 'draft';
  campaignApi('admin', () => detail({}, { status, decided: 0 }), {
    'POST /campaigns/c1/activate': () => {
      status = 'active';
      return { status: 200, body: summary({ decided: 0 }) };
    },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Activate' }));

  expect(await screen.findByRole('button', { name: 'Close the campaign…' })).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Activate' })).not.toBeInTheDocument();
});

const closes = (calls: Call[]) => calls.filter((c) => c.path === '/campaigns/c1/close');

test('closing with open items needs a reason and warns they become “not reviewed”', async () => {
  let status: 'active' | 'closed' = 'active';
  const api = campaignApi('admin', () => detail({}, { status, closedAt: status === 'closed' ? '2027-04-01T10:00:00Z' : null }), {
    'POST /campaigns/c1/close': () => {
      status = 'closed';
      return { status: 200, body: { campaign: summary({ status: 'closed' }), notReviewed: 1, remediations: 12 } };
    },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Close the campaign…' }));
  const panel = screen.getByRole('region', { name: 'Close the campaign' });
  expect(panel).toHaveTextContent('1 item is still open. It will be marked “not reviewed”, not kept.');
  await user.click(within(panel).getByRole('button', { name: 'Close now' }));
  expect(within(panel).getByRole('alert')).toHaveTextContent('Write why the campaign is closing with items still open.');
  expect(closes(api.calls)).toHaveLength(0);

  await user.type(within(panel).getByLabelText(/Reason/), '  Reviewer left; owner confirmed by email.  ');
  await user.click(within(panel).getByRole('button', { name: 'Close now' }));

  expect(await screen.findByText('Closed. 1 marked not reviewed, 12 remediations for system owners.')).toBeInTheDocument();
  expect(await screen.findByRole('link', { name: 'Download the evidence (ZIP)' })).toBeInTheDocument();
  expect(closes(api.calls)[0]?.body).toEqual({ reason: 'Reviewer left; owner confirmed by email.' });
});

test('closing with everything decided needs no reason', async () => {
  let status: 'active' | 'closed' = 'active';
  const api = campaignApi('admin', () => detail({}, { status, decided: 200 }), {
    'POST /campaigns/c1/close': () => {
      status = 'closed';
      return { status: 200, body: { campaign: summary({ status: 'closed' }), notReviewed: 0, remediations: 1 } };
    },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Close the campaign…' }));
  await user.click(screen.getByRole('button', { name: 'Close now' }));

  expect(await screen.findByText('Closed. 0 marked not reviewed, 1 remediation for system owners.')).toBeInTheDocument();
  expect(closes(api.calls)[0]?.body).toEqual({ reason: null });
});

test('a closed campaign offers the evidence ZIP to an auditor', async () => {
  campaignApi('auditor', () => detail({}, { status: 'closed', closedAt: '2027-04-01T10:00:00Z', decided: 200 }));
  renderApp('/campaigns/c1');

  const link = await screen.findByRole('link', { name: 'Download the evidence (ZIP)' });
  expect(link).toHaveAttribute('href', '/api/v1/campaigns/c1/evidence');
  expect(screen.getByText('Each download is recorded in the audit log.')).toBeInTheDocument();
});

test('an open campaign has no evidence link yet', async () => {
  campaignApi('auditor', () => detail());
  renderApp('/campaigns/c1');

  await screen.findByRole('list', { name: 'Items' });
  expect(screen.queryByRole('link', { name: /evidence/ })).not.toBeInTheDocument();
});

test('an admin reassigns an open item with a reason, to an enabled non-auditor', async () => {
  const api = campaignApi('admin', () => detail(), {
    'GET /users': users,
    'PUT /campaigns/c1/items/i1/reviewer': { status: 200, body: campaignItem({ reviewerUserId: 'u2' }) },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Reassign' }));
  const select = await screen.findByLabelText('New reviewer');
  await waitFor(() => expect(within(select).getAllByRole('option')).toHaveLength(3));
  expect(within(select).queryByRole('option', { name: 'audit@example.test' })).not.toBeInTheDocument();
  // Neither linked to an HR record nor marked as having none: shown, so it's clear why, but not a choice.
  expect(within(select).getByRole('option', { name: 'lead@example.test (no HR record set)' })).toBeDisabled();
  expect(within(select).queryByRole('option', { name: 'gone@example.test' })).not.toBeInTheDocument();

  await user.selectOptions(select, 'owner@example.test');
  await user.click(screen.getByRole('button', { name: 'Reassign' }));
  expect(screen.getByRole('alert')).toHaveTextContent('Write why.');

  await user.type(screen.getByLabelText('Reason'), 'Sam’s manager left.');
  await user.click(screen.getByRole('button', { name: 'Reassign' }));

  await waitFor(() => expect(screen.queryByLabelText('New reviewer')).not.toBeInTheDocument());
  expect(api.calls.find((c) => c.method === 'PUT')?.body).toEqual({ reviewerUserId: 'u2', reason: 'Sam’s manager left.' });
});

test('handing someone their own access is refused with the server’s reason', async () => {
  campaignApi('admin', () => detail(), {
    'GET /users': users,
    'PUT /campaigns/c1/items/i1/reviewer': { status: 409, body: { title: 'That user is the person whose access this is' } },
  });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: 'Reassign' }));
  await waitFor(() => expect(within(screen.getByLabelText('New reviewer')).getAllByRole('option')).toHaveLength(3));
  await user.selectOptions(screen.getByLabelText('New reviewer'), 'owner@example.test');
  await user.type(screen.getByLabelText('Reason'), 'Covering.');
  await user.click(screen.getByRole('button', { name: 'Reassign' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That user is the person whose access this is');
});

test('an admin moves everything a reviewer hadn’t decided', async () => {
  let moved = false;
  const api = campaignApi(
    'admin',
    () => (moved ? detail({ reviewers: detail().reviewers.map((r) => ({ ...r, open: r.userId === 'u2' ? 1 : 0, overdue: 0 })) }) : detail()),
    {
      'GET /users': users,
      'POST /campaigns/c1/reassign': () => {
        moved = true;
        return { status: 200, body: { moved: 1 } };
      },
    },
  );
  const { user } = renderApp('/campaigns/c1');

  // Only the reviewer with something open can be moved from.
  await user.click(await screen.findByRole('button', { name: /^Move open items/ }));
  const form = screen.getByRole('form', { name: 'Move open items from gone@example.test' });
  await user.selectOptions(within(form).getByLabelText('New reviewer'), await within(form).findByRole('option', { name: 'owner@example.test' }));
  await user.type(within(form).getByLabelText('Reason'), ' Left the company. ');
  await user.click(within(form).getByRole('button', { name: 'Move 1 open item' }));

  expect(await screen.findByText('Moved 1 open item from gone@example.test.')).toBeInTheDocument();
  expect(api.calls.find((c) => c.path === '/campaigns/c1/reassign')?.body).toEqual({ fromUserId: 'u3', reviewerUserId: 'u2', reason: 'Left the company.' });
  expect(await screen.findByRole('button', { name: 'Move open items from owner@example.test' })).toBeInTheDocument();
});

test('a refused move keeps the form and says why', async () => {
  const title = "Nothing was moved: 1 of these items is about the new reviewer's own access";
  campaignApi('admin', () => detail(), { 'GET /users': users, 'POST /campaigns/c1/reassign': { status: 409, body: { title } } });
  const { user } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('button', { name: /^Move open items/ }));
  const form = screen.getByRole('form', { name: 'Move open items from gone@example.test' });
  await user.selectOptions(within(form).getByLabelText('New reviewer'), await within(form).findByRole('option', { name: 'owner@example.test' }));
  await user.type(within(form).getByLabelText('Reason'), 'Covering.');
  await user.click(within(form).getByRole('button', { name: 'Move 1 open item' }));

  expect(await within(form).findByRole('alert')).toHaveTextContent(title);
  expect(within(form).getByLabelText('Reason')).toHaveValue('Covering.');
});

test('decided items and closed campaigns can’t be reassigned', async () => {
  campaignApi('admin', () => detail(), { [firstItems]: items([campaignItem({ decision: 'revoke', reason: 'Left.' })]) });
  renderApp('/campaigns/c1');

  const item = within(await screen.findByRole('list', { name: 'Items' })).getAllByRole('listitem')[0];
  expect(item).toHaveTextContent('Revoked · “Left.”');
  expect(screen.queryByRole('button', { name: 'Reassign' })).not.toBeInTheDocument();
});

test('an unknown campaign says so', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'admin' }), 'GET /campaigns/nope': { status: 404, body: { title: 'No such campaign' } } });
  renderApp('/campaigns/nope');

  expect(await screen.findByRole('heading', { name: 'Campaign not found' })).toBeInTheDocument();
});
