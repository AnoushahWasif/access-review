import { screen, within } from '@testing-library/react';
import { campaignItem, detail } from '../test/campaigns';
import { fakeApi, me } from '../test/fakeApi';
import { renderApp } from '../test/render';
import { actionText, dataLines, type AuditEvent } from './api';

function event(seq: number, overrides: Partial<AuditEvent> = {}): AuditEvent {
  return {
    seq,
    id: `e${String(seq)}`,
    at: '2027-04-01T10:00:00Z',
    actorUserId: 'u1',
    actorEmail: null,
    action: 'campaign_item.decided',
    targetType: 'campaign_item',
    targetId: 'i1',
    targetEmail: null,
    data: { decision: 'revoke' },
    dataEmails: {},
    hash: 'ab'.repeat(32),
    ...overrides,
  };
}

const page = (from: number, count: number) => Array.from({ length: count }, (_, i) => event(from - i));

test('events show the action in words, the target, the actor, the data and the hash', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': {
      status: 200,
      body: [
        event(2, { action: 'campaign.closed', targetType: 'campaign', targetId: 'c1', data: { notReviewed: 1, reason: 'Reviewer left.' } }),
        event(1, { action: 'something.new', actorUserId: null, data: null }),
      ],
    },
  });
  renderApp('/audit');

  const list = await screen.findByRole('list', { name: 'Events' });
  const closed = list.querySelector(':scope > li') as HTMLElement;
  expect(closed).toHaveTextContent('#2Campaign closed2027-04-01 10:00 UTC');
  expect(closed).toHaveTextContent('campaign c1 · by u1');
  expect(closed).toHaveTextContent('notReviewed: 1');
  expect(closed).toHaveTextContent('reason: Reviewer left.');
  expect(closed).toHaveTextContent(`hash ${'ab'.repeat(8)}…`);
  expect(screen.getByText('something.new')).toBeInTheDocument();
  expect(screen.getByText(/by the system/)).toBeInTheDocument();
});

test('the actor, and a user the event is about, are named by email', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': {
      status: 200,
      body: [
        event(2, {
          action: 'user.role_changed',
          actorEmail: 'admin@example.test',
          targetType: 'user',
          targetId: 'u2',
          targetEmail: 'lead@example.test',
          data: { from: 'member', to: 'auditor' },
        }),
        event(1, { actorEmail: 'lead@example.test' }),
      ],
    },
  });
  renderApp('/audit');

  const list = await screen.findByRole('list', { name: 'Events' });
  const [changed, decided] = Array.from(list.querySelectorAll<HTMLElement>(':scope > li'));
  expect(changed).toHaveTextContent('user lead@example.test · by admin@example.test');
  expect(changed).not.toHaveTextContent('u2');
  expect(decided).toHaveTextContent('campaign_item i1 · by lead@example.test');
});

test('users inside an event’s data are named by email', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': {
      status: 200,
      body: [
        event(1, {
          action: 'system.owner_changed',
          targetType: 'system',
          targetId: 's1',
          data: { from: 'u1', to: 'u2' },
          dataEmails: { from: 'old.owner@example.test', to: 'new.owner@example.test' },
        }),
      ],
    },
  });
  renderApp('/audit');

  const list = await screen.findByRole('list', { name: 'Events' });
  expect(within(list).getByText('from: old.owner@example.test')).toBeInTheDocument();
  expect(within(list).getByText('to: new.owner@example.test')).toBeInTheDocument();
  expect(within(list).queryByText(/: u2$/)).not.toBeInTheDocument();
});

test('a reason holding markup is shown as text', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [event(1, { data: { reason: '<img src=x onerror=alert(1)>' } })] },
  });
  renderApp('/audit');

  expect(await screen.findByText('reason: <img src=x onerror=alert(1)>')).toBeInTheDocument();
  expect(document.querySelector('img')).toBeNull();
});

test('older events are fetched from before the last seq shown', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /audit-events?limit=50': { status: 200, body: page(120, 50) },
    'GET /audit-events?limit=50&before=71': { status: 200, body: page(70, 20) },
  });
  const { user } = renderApp('/audit');

  await user.click(await screen.findByRole('button', { name: 'Older events' }));

  expect(await screen.findByText('#51')).toBeInTheDocument();
  expect(screen.getByText('#120')).toBeInTheDocument();
  // A short page is the end.
  expect(screen.queryByRole('button', { name: 'Older events' })).not.toBeInTheDocument();
  expect(api.calls.map((c) => c.path)).toContain('/audit-events?limit=50&before=71');
});

test('the filter is in the address and asks the server', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [] },
    'GET /audit-events?limit=50&targetType=remediation': { status: 200, body: [event(5, { action: 'remediation.reopened', targetType: 'remediation' })] },
  });
  const { user, location } = renderApp('/audit');

  await user.selectOptions(await screen.findByLabelText('About'), 'Remediations');

  expect(await screen.findByText('Remediation reopened: access still there')).toBeInTheDocument();
  expect(location()).toBe('/audit?targetType=remediation');
  expect(api.calls.some((c) => c.path === '/audit-events?limit=50&targetType=remediation')).toBe(true);
});

test('a campaign links to its own events', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /campaigns/c1': { status: 200, body: detail() },
    'GET /campaigns/c1/items?page=1&pageSize=50': { status: 200, body: { items: [campaignItem()], total: 1, page: 1, pageSize: 50 } },
    'GET /audit-events?limit=50&targetType=campaign&targetId=c1': { status: 200, body: [event(9, { action: 'campaign.activated', targetType: 'campaign', targetId: 'c1' })] },
  });
  const { user, location } = renderApp('/campaigns/c1');

  await user.click(await screen.findByRole('link', { name: 'Audit events for this campaign' }));

  expect(await screen.findByText('Campaign activated')).toBeInTheDocument();
  expect(location()).toBe('/audit?targetType=campaign&targetId=c1');
  expect(screen.getByRole('link', { name: 'Show all' })).toHaveAttribute('href', '/audit?targetType=campaign');
});

test('an intact chain says how much was checked and where it ends', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [] },
    'GET /audit-events/verify': { status: 200, body: { valid: true, checked: 120, headSeq: 120, headHash: 'cd'.repeat(32), brokenAt: null, anchors: null } },
  });
  const { user } = renderApp('/audit');

  await user.click(await screen.findByRole('button', { name: 'Check the chain' }));

  const result = await screen.findByText(/^Intact\./);
  expect(result).toHaveTextContent(`Intact. 120 events checked; the latest is #120 with hash ${'cd'.repeat(32)}.`);
});

test('an empty log is intact with nothing to point at', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [] },
    'GET /audit-events/verify': { status: 200, body: { valid: true, checked: 0, headSeq: null, headHash: '', brokenAt: null, anchors: null } },
  });
  const { user } = renderApp('/audit');

  await user.click(await screen.findByRole('button', { name: 'Check the chain' }));

  expect(await screen.findByText(/^Intact\./)).toHaveTextContent('Intact. 0 events checked.');
});

test('a broken chain names the event where it breaks', async () => {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [] },
    'GET /audit-events/verify': {
      status: 200,
      body: { valid: false, checked: 41, headSeq: 120, headHash: 'cd'.repeat(32), brokenAt: { seq: 42, reason: 'hash mismatch' }, anchors: { matching: 1, latestSeq: 40, latestAt: '2026-12-29T00:00:00Z', problems: [] } },
    },
  });
  const { user } = renderApp('/audit');

  await user.click(await screen.findByRole('button', { name: 'Check the chain' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('Broken at #42: hash mismatch. Events from there on can’t be trusted as recorded.');
  expect(screen.queryByText(/^Matches/)).not.toBeInTheDocument();
});

const intact = { valid: true, checked: 120, headSeq: 120, headHash: 'cd'.repeat(32), brokenAt: null };

async function check(body: object) {
  fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /audit-events?limit=50': { status: 200, body: [] },
    'GET /audit-events/verify': { status: 200, body },
  });
  const { user } = renderApp('/audit');
  await user.click(await screen.findByRole('button', { name: 'Check the chain' }));
}

test('says what a chain check alone can’t show when no copies are kept', async () => {
  await check({ ...intact, anchors: null });

  expect(await screen.findByText(/No copies of the hash are kept outside the database/)).toBeInTheDocument();
});

test('says how many outside copies match', async () => {
  const now = new Date().toISOString();
  await check({ ...intact, anchors: { matching: 3, latestSeq: 118, latestAt: now, problems: [] } });
  expect(await screen.findByText(/^Matches all 3 copies/)).toHaveTextContent('(#118)');
  expect(screen.queryByText(/One should be saved every day/)).not.toBeInTheDocument();
});

test('warns when the latest outside copy is old', async () => {
  await check({ ...intact, anchors: { matching: 1, latestSeq: 118, latestAt: '2026-01-01T00:00:00Z', problems: [] } });

  expect(await screen.findByText(/^Matches the 1 copy/)).toBeInTheDocument();
  expect(screen.getByText(/One should be saved every day, and the latest is from 2026-01-01 00:00 UTC/)).toBeInTheDocument();
});

test('a rewritten log is an alert, and never “intact”', async () => {
  await check({
    ...intact,
    valid: false,
    anchors: {
      matching: 0,
      latestSeq: 118,
      latestAt: '2026-12-29T00:00:00Z',
      problems: [
        { file: 'audit-head-2026-12-27.json', seq: null, reason: 'unreadable' },
        { file: 'audit-head-2026-12-28.json', seq: 90, reason: 'rewritten' },
        { file: 'audit-head-2026-12-29.json', seq: 121, reason: 'cut_short' },
      ],
    },
  });

  const alert = await screen.findByRole('alert');
  expect(alert).toHaveTextContent('audit-head-2026-12-27.json: this copy can’t be read');
  expect(alert).toHaveTextContent('audit-head-2026-12-28.json: event #90 has a different hash now');
  expect(alert).toHaveTextContent('audit-head-2026-12-29.json: event #121 is gone from the end of the log');
  expect(screen.queryByText(/^Intact/)).not.toBeInTheDocument();
  expect(screen.queryByText(/^Broken/)).not.toBeInTheDocument();
});

test('members get no audit log, and no link to it', async () => {
  const api = fakeApi({ 'GET /auth/me': me({ role: 'member' }) });
  renderApp('/audit');

  expect(await screen.findByRole('heading', { name: 'No access' })).toBeInTheDocument();
  expect(within(screen.getByRole('navigation', { name: 'Main' })).queryByRole('link', { name: 'Audit log' })).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.path.startsWith('/audit-events'))).toBe(false);
});

test('auditors start on Campaigns, members on My reviews', async () => {
  fakeApi({ 'GET /auth/me': me({ role: 'auditor' }), 'GET /campaigns': { status: 200, body: [] } });
  const { location, unmount } = renderApp('/');
  await screen.findByRole('heading', { name: 'Campaigns' });
  expect(location()).toBe('/campaigns');
  unmount();

  fakeApi({ 'GET /auth/me': me({ role: 'member' }), 'GET /reviews/items?page=1&pageSize=100&state=open': { status: 200, body: { items: [], total: 0 } } });
  const member = renderApp('/');
  await screen.findByRole('heading', { name: 'My reviews' });
  expect(member.location()).toBe('/reviews');
});

test('helpers: unknown actions pass through, data of any shape becomes lines', () => {
  expect(actionText('campaign.evidence_exported')).toBe('Evidence downloaded');
  expect(actionText('user.disabled')).toBe('User disabled');
  expect(actionText('system.owner_changed')).toBe('System owner changed');
  expect(actionText('user.totp_reset')).toBe('Authenticator reset');
  expect(actionText('user.totp_enrolled')).toBe('New authenticator set up');
  expect(actionText('user.recovery_codes_made')).toBe('Recovery codes made');
  expect(actionText('user.recovery_code_used')).toBe('Signed in with a recovery code');
  expect(actionText('brand.new')).toBe('brand.new');
  expect(dataLines({ systems: 2, ids: ['a'], note: 'x' })).toEqual(['systems: 2', 'ids: ["a"]', 'note: x']);
  expect(dataLines({ from: 'u1', to: null, reason: 'Left' }, { from: 'lead@example.test' })).toEqual([
    'from: lead@example.test',
    'to: null',
    'reason: Left',
  ]);
  expect(dataLines({ toString: 'x' }, {})).toEqual(['toString: x']);
  expect(dataLines(null)).toEqual([]);
  expect(dataLines([1, 2])).toEqual(['[1,2]']);
  expect(dataLines('plain')).toEqual(['"plain"']);
});
