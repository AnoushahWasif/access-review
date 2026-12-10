import { fireEvent, screen, within } from '@testing-library/react';
import { summary } from '../test/campaigns';
import { fakeApi, me, type Call } from '../test/fakeApi';
import { renderApp } from '../test/render';

const systems = {
  status: 200,
  body: [
    { id: 's1', name: 'AWS', kind: 'csv', ownerUserId: null, createdAt: '2026-11-01T09:00:00Z', lastSyncAt: '2026-12-09T14:03:00Z' },
    { id: 's2', name: 'GitHub acme', kind: 'github', ownerUserId: null, createdAt: '2026-11-01T09:00:00Z', lastSyncAt: null },
  ],
};

test('the list shows status, due date and progress rounded down', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /campaigns': { status: 200, body: [summary(), summary({ id: 'c2', name: 'Empty draft', status: 'draft', items: 0, decided: 0 })] },
  });
  renderApp('/campaigns');

  const rows = within(await screen.findByRole('list', { name: 'Campaigns' })).getAllByRole('listitem');
  expect(rows[0]).toHaveTextContent('Q1 2027 review');
  expect(rows[0]).toHaveTextContent('Active');
  expect(rows[0]).toHaveTextContent('due 2027-03-31');
  expect(rows[0]).toHaveTextContent('199 of 200 decided (99%)');
  expect(rows[1]).toHaveTextContent('No items');
  expect(screen.queryByRole('heading', { name: 'New campaign' })).not.toBeInTheDocument();
});

async function fillNewCampaign(user: ReturnType<typeof renderApp>['user'], due = '2027-03-31') {
  await user.type(await screen.findByLabelText('Name'), 'Q1 2027 review');
  await user.click(screen.getByRole('checkbox', { name: 'AWS' }));
  await user.click(screen.getByRole('checkbox', { name: 'GitHub acme' }));
  fireEvent.change(screen.getByLabelText('Due on'), { target: { value: due } });
  await user.click(screen.getByRole('button', { name: 'Create draft' }));
}

const posts = (calls: Call[]) => calls.filter((c) => c.method === 'POST' && c.path === '/campaigns');

test('creating a campaign sends the choices and opens the new draft', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /campaigns': { status: 200, body: [] },
    'GET /systems': systems,
    'POST /campaigns': { status: 202, body: { campaignId: 'c9', jobId: 'j1' } },
    'GET /campaigns/c9': {
      status: 200,
      body: { campaign: summary({ id: 'c9', status: 'draft', snapshotStatus: 'pending', items: 0, decided: 0 }), systemIds: [], snapshotProblems: [], reviewers: [], systems: [] },
    },
  });
  const { user, location } = renderApp('/campaigns');

  await fillNewCampaign(user);

  await screen.findByText('Copying the grants into this campaign… this page updates when it’s done.');
  expect(location()).toBe('/campaigns/c9');
  expect(posts(api.calls)[0]?.body).toEqual({ name: 'Q1 2027 review', systemIds: ['s1', 's2'], dueOn: '2027-03-31' });
});

test('missing choices and a past due date are refused before sending', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'admin' }), 'GET /campaigns': { status: 200, body: [] }, 'GET /systems': systems });
  const { user } = renderApp('/campaigns');

  await user.click(await screen.findByRole('button', { name: 'Create draft' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Give the campaign a name');

  await user.type(screen.getByLabelText('Name'), 'Q1');
  await user.click(screen.getByRole('button', { name: 'Create draft' }));
  expect(screen.getByRole('alert')).toHaveTextContent('Choose at least one system.');

  await user.click(screen.getByRole('checkbox', { name: 'AWS' }));
  fireEvent.change(screen.getByLabelText('Due on'), { target: { value: '2020-01-01' } });
  await user.click(screen.getByRole('button', { name: 'Create draft' }));
  expect(screen.getByRole('alert')).toHaveTextContent('Choose a due date after today.');

  expect(posts(api.calls)).toHaveLength(0);
});

test('systems without a recent sync are named, with links to sync them', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /campaigns': { status: 200, body: [] },
    'GET /systems': systems,
    'POST /campaigns': {
      status: 409,
      body: { title: 'Some systems have no successful sync in the last 7 days', staleSystems: ['GitHub acme', 'Removed system'] },
    },
  });
  const { user } = renderApp('/campaigns');

  await fillNewCampaign(user);

  const alert = await screen.findByRole('alert');
  expect(alert).toHaveTextContent('These systems have no successful sync in the last 7 days.');
  expect(within(alert).getByRole('link', { name: 'GitHub acme' })).toHaveAttribute('href', '/systems/s2');
  // A name the list doesn't know is still shown, just not as a link.
  expect(within(alert).getByText('Removed system').closest('a')).toBeNull();
});

test('field errors from the server are shown', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /campaigns': { status: 200, body: [] },
    'GET /systems': systems,
    'POST /campaigns': { status: 400, body: { title: 'Validation failed', errors: { dueOn: ['The due date must be after today and within a year.'] } } },
  });
  const { user } = renderApp('/campaigns');

  await fillNewCampaign(user, '2030-01-01');

  expect(await screen.findByRole('alert')).toHaveTextContent('The due date must be after today and within a year.');
});
