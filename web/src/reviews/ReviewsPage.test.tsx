import { screen, waitFor, within } from '@testing-library/react';
import { fakeApi, me, type Call } from '../test/fakeApi';
import { renderApp } from '../test/render';
import type { ReviewItem } from './api';

let next = 0;

function item(overrides: Partial<ReviewItem> = {}): ReviewItem {
  next += 1;
  return {
    id: `item-${next}`,
    campaignId: 'c1',
    campaignName: 'Q1 review',
    campaignStatus: 'active',
    dueOn: '2027-03-31',
    overdue: false,
    systemName: 'AWS',
    accountLogin: `user${next}`,
    personName: 'Sam Lee',
    personEmail: 'sam@example.test',
    personDepartment: 'Engineering',
    personStatus: 'active',
    entitlement: 'ReadOnly',
    entitlementName: 'Read only',
    privileged: false,
    hints: [],
    hintDetails: {},
    decision: null,
    reason: null,
    decidedAt: null,
    etag: '"1"',
    ...overrides,
  };
}

/** The review API with real rules: If-Match, reasons for flagged keeps, all-or-nothing bulk keep. */
function reviewsApi(items: ReviewItem[], overrides: Record<string, (call: Call) => { status: number; body?: unknown }> = {}) {
  const flagged = (i: ReviewItem) => i.privileged || i.hints.length > 0;
  const list = (state: string) => () => {
    const shown = items.filter((i) => (state === 'open' ? i.decision === null : state === 'decided' ? i.decision !== null : true));
    return { status: 200, body: { items: shown, total: shown.length, page: 1, pageSize: 100 } };
  };
  const routes: Record<string, (call: Call) => { status: number; body?: unknown }> = {
    'GET /auth/me': () => me(),
    'GET /reviews/items?page=1&pageSize=100&state=open': list('open'),
    'GET /reviews/items?page=1&pageSize=100&state=decided': list('decided'),
    'GET /reviews/items?page=1&pageSize=100': list('all'),
    'POST /reviews/items/bulk-keep': (call) => {
      const ids = (call.body as { itemIds: string[] }).itemIds;
      const chosen = items.filter((i) => ids.includes(i.id));
      const decided = chosen.filter((i) => i.decision !== null).map((i) => i.id);
      if (decided.length > 0) {
        return { status: 409, body: { title: 'Some items are already decided', decidedItems: decided } };
      }
      chosen.forEach((i) => Object.assign(i, { decision: 'keep', etag: `"${Number(i.etag.slice(1, -1)) + 1}"` }));
      return { status: 200, body: { items: chosen.map((i) => ({ id: i.id, etag: i.etag })) } };
    },
  };
  for (const i of items) {
    routes[`PUT /reviews/items/${i.id}/decision`] = (call) => {
      const body = call.body as { decision: 'keep' | 'revoke'; reason: string | null };
      if (call.headers['if-match'] !== i.etag) {
        return { status: 409, body: { title: 'Someone changed this item since you loaded it', current: i } };
      }
      if (body.decision === 'keep' && flagged(i) && !body.reason) {
        return { status: 422, body: { title: 'Keeping privileged or flagged access needs a reason' } };
      }
      Object.assign(i, { decision: body.decision, reason: body.reason, etag: `"${Number(i.etag.slice(1, -1)) + 1}"` });
      return { status: 200, body: { id: i.id, decision: i.decision, reason: i.reason } };
    };
  }
  return fakeApi({ ...routes, ...overrides });
}

const putsTo = (calls: Call[], id: string) => calls.filter((c) => c.method === 'PUT' && c.path === `/reviews/items/${id}/decision`);

beforeEach(() => {
  next = 0;
});

test('items are grouped by person, with each risk hint in words', async () => {
  reviewsApi([
    item({ personName: 'Sam Lee', hints: ['rare_for_team'], hintDetails: { rare_for_team: { department: 'Engineering', holders: 2, size: 14 } } }),
    item({ personName: 'Kim Park', hints: ['leaver'], hintDetails: { leaver: { status: 'left', endedOn: '2027-01-10' } } }),
    item({ personName: null, personEmail: null, accountLogin: 'old-bot', hints: ['unlinked'] }),
  ]);
  renderApp('/reviews');

  const sam = await screen.findByRole('region', { name: 'Sam Lee' });
  expect(within(sam).getByText('2 of 14 in Engineering have this')).toBeInTheDocument();
  expect(within(screen.getByRole('region', { name: 'Kim Park' })).getByText('Left the company on 2027-01-10')).toBeInTheDocument();
  expect(within(screen.getByRole('region', { name: 'No person linked' })).getByText('No person is linked to this account')).toBeInTheDocument();
});

test('keeping a flagged item asks for a reason before sending anything', async () => {
  const flaggedItem = item({ privileged: true, hints: ['privileged'], entitlementName: 'Administrator' });
  const api = reviewsApi([flaggedItem]);
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Keep' }));

  expect(screen.getByText('Write why this access should stay. It’s privileged or has a risk hint.')).toBeInTheDocument();
  expect(putsTo(api.calls, flaggedItem.id)).toHaveLength(0);
  const reason = screen.getByLabelText('Reason (needed to keep this)');
  await waitFor(() => expect(reason).toHaveFocus());

  await user.type(reason, 'Break-glass account for incidents');
  await user.click(screen.getByRole('button', { name: 'Keep with this reason' }));

  expect(await screen.findByRole('status')).toHaveTextContent('Kept user1, Administrator on AWS.');
  const [put] = putsTo(api.calls, flaggedItem.id);
  expect(put?.headers['if-match']).toBe('"1"');
  expect(put?.body).toEqual({ decision: 'keep', reason: 'Break-glass account for incidents' });
});

test('a blank reason doesn’t count', async () => {
  const flaggedItem = item({ hints: ['dormant'], hintDetails: { dormant: { days: 120 } } });
  const api = reviewsApi([flaggedItem]);
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Add a reason' }));
  await user.type(screen.getByLabelText('Reason (needed to keep this)'), '   ');
  await user.click(screen.getByRole('button', { name: 'Keep with this reason' }));

  expect(screen.getByText('Write why this access should stay. It’s privileged or has a risk hint.')).toBeInTheDocument();
  expect(putsTo(api.calls, flaggedItem.id)).toHaveLength(0);
});

test('revoke needs no reason, and the item leaves the list of things to decide', async () => {
  const first = item({ accountLogin: 'sam', hints: ['leaver'] });
  reviewsApi([first, item({ accountLogin: 'kim' })]);
  const { user } = renderApp('/reviews');

  const card = await screen.findByRole('article', { name: 'sam, Read only on AWS' });
  await user.click(within(card).getByRole('button', { name: 'Revoke' }));

  expect(await screen.findByRole('status')).toHaveTextContent('Revoked sam, Read only on AWS.');
  await waitFor(() => expect(screen.queryByRole('article', { name: 'sam, Read only on AWS' })).not.toBeInTheDocument());
  expect(screen.getByRole('article', { name: 'kim, Read only on AWS' })).toBeInTheDocument();
});

test('a decision made in another tab first is shown, and this one isn’t saved', async () => {
  const stale = item({ accountLogin: 'sam' });
  const api = reviewsApi([stale]);
  const { user } = renderApp('/reviews');
  await screen.findByRole('article', { name: 'sam, Read only on AWS' });
  // The other tab: decided after this page loaded.
  Object.assign(stale, { decision: 'revoke', reason: 'Left the team', etag: '"2"' });

  await user.click(screen.getByRole('button', { name: 'Keep' }));

  expect(await screen.findByRole('alert')).toHaveTextContent(
    'Someone changed sam, Read only on AWS since you loaded it. It’s now revoke (“Left the team”). Your choice wasn’t saved; check it and decide again.',
  );
  expect(putsTo(api.calls, stale.id)[0]?.headers['if-match']).toBe('"1"');
  expect(stale.decision).toBe('revoke');
});

test('an item moved to another reviewer says so', async () => {
  const moved = item({ accountLogin: 'sam' });
  reviewsApi([moved], { [`PUT /reviews/items/${moved.id}/decision`]: () => ({ status: 404, body: { title: 'No such item' } }) });
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Revoke' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('sam, Read only on AWS isn’t assigned to you any more.');
});

test('my own access is refused with the server’s reason', async () => {
  const own = item({ accountLogin: 'lead' });
  reviewsApi([own], {
    [`PUT /reviews/items/${own.id}/decision`]: () => ({ status: 409, body: { title: 'This item is about your own access; ask an Admin to reassign it' } }),
  });
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Keep' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('This item is about your own access; ask an Admin to reassign it');
});

test('the keyboard moves between items and decides', async () => {
  const first = item({ accountLogin: 'sam' });
  const second = item({ accountLogin: 'kim', personName: 'Kim Park' });
  const third = item({ accountLogin: 'ash', personName: 'Ash Moe' });
  const api = reviewsApi([first, second, third]);
  const { user } = renderApp('/reviews');
  await screen.findByRole('article', { name: 'sam, Read only on AWS' });

  // One tab stop for the whole list: the item with the focus.
  const sam = screen.getByRole('article', { name: 'sam, Read only on AWS' });
  expect(sam).toHaveAttribute('tabindex', '0');
  expect(screen.getByRole('article', { name: 'kim, Read only on AWS' })).toHaveAttribute('tabindex', '-1');
  sam.focus();

  await user.keyboard('j');
  expect(screen.getByRole('article', { name: 'kim, Read only on AWS' })).toHaveFocus();
  await user.keyboard('{ArrowDown}k');
  expect(screen.getByRole('article', { name: 'kim, Read only on AWS' })).toHaveFocus();

  await user.keyboard('n');
  await screen.findByText('Revoked kim, Read only on AWS.');
  expect(putsTo(api.calls, second.id)[0]?.body).toEqual({ decision: 'revoke', reason: null });
  // The next item takes the decided one's place, and the focus with it.
  await waitFor(() => expect(screen.getByRole('article', { name: 'ash, Read only on AWS' })).toHaveFocus());

  await user.keyboard('y');
  await screen.findByText('Kept ash, Read only on AWS.');
  expect(putsTo(api.calls, third.id)[0]?.body).toEqual({ decision: 'keep', reason: null });
});

test('typing a reason never triggers a shortcut', async () => {
  const flaggedItem = item({ hints: ['unlinked'], personName: null, personEmail: null });
  const api = reviewsApi([flaggedItem]);
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Add a reason' }));
  await user.type(screen.getByLabelText('Reason (needed to keep this)'), 'Deploy bot, owned by the platform team. jkynx');

  expect(putsTo(api.calls, flaggedItem.id)).toHaveLength(0);
  expect(screen.getByLabelText('Reason (needed to keep this)')).toHaveValue('Deploy bot, owned by the platform team. jkynx');

  await user.keyboard('{Control>}{Enter}{/Control}');
  await screen.findByText(/^Kept /);
  expect(putsTo(api.calls, flaggedItem.id)[0]?.body).toEqual({ decision: 'keep', reason: 'Deploy bot, owned by the platform team. jkynx' });
});

test('bulk keep takes only items without risk hints', async () => {
  const a = item({ accountLogin: 'sam' });
  const b = item({ accountLogin: 'kim' });
  const flaggedItem = item({ accountLogin: 'root', privileged: true, hints: ['privileged'] });
  const api = reviewsApi([a, b, flaggedItem]);
  const { user } = renderApp('/reviews');

  const root = await screen.findByRole('article', { name: 'root, Read only on AWS' });
  expect(within(root).queryByRole('checkbox')).not.toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Select all without risk hints (2)' }));
  await user.click(screen.getByRole('button', { name: 'Keep selected (2)' }));

  expect(await screen.findByRole('status')).toHaveTextContent('Kept 2 items.');
  expect(api.calls.find((c) => c.path === '/reviews/items/bulk-keep')?.body).toEqual({ itemIds: [a.id, b.id] });
  await waitFor(() => expect(screen.queryByRole('article', { name: 'sam, Read only on AWS' })).not.toBeInTheDocument());
  expect(screen.getByRole('article', { name: 'root, Read only on AWS' })).toBeInTheDocument();
});

test('a bulk keep refused because another tab decided one keeps nothing and says why', async () => {
  const a = item({ accountLogin: 'sam' });
  const b = item({ accountLogin: 'kim' });
  reviewsApi([a, b]);
  const { user } = renderApp('/reviews');
  await user.click(await screen.findByRole('button', { name: 'Select all without risk hints (2)' }));
  Object.assign(b, { decision: 'revoke' });

  await user.click(screen.getByRole('button', { name: 'Keep selected (2)' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('Nothing was kept: 1 of the selected items were already decided');
  expect(a.decision).toBeNull();
});

test('x selects the focused item for bulk keep', async () => {
  reviewsApi([item({ accountLogin: 'sam' }), item({ accountLogin: 'kim' })]);
  const { user } = renderApp('/reviews');
  const card = await screen.findByRole('article', { name: 'sam, Read only on AWS' });

  card.focus();
  await user.keyboard('x');

  expect(within(card).getByRole('checkbox', { name: 'Select for bulk keep' })).toBeChecked();
  expect(screen.getByRole('button', { name: 'Keep selected (1)' })).toBeEnabled();
});

test('decided items show the decision and reason, and closed campaigns can’t change', async () => {
  reviewsApi([
    item({ accountLogin: 'sam', decision: 'keep', reason: 'On call until March' }),
    item({ accountLogin: 'kim', decision: 'not_reviewed', campaignStatus: 'closed' }),
  ]);
  const { user } = renderApp('/reviews');

  await user.click(await screen.findByRole('button', { name: 'Decided' }));

  const sam = await screen.findByRole('article', { name: 'sam, Read only on AWS' });
  expect(within(sam).getByText('Kept')).toBeInTheDocument();
  expect(within(sam).getByText('Reason: On call until March')).toBeInTheDocument();
  expect(within(sam).getByRole('button', { name: 'Revoke' })).toBeInTheDocument();
  const kim = screen.getByRole('article', { name: 'kim, Read only on AWS' });
  expect(within(kim).getByText('Not reviewed')).toBeInTheDocument();
  expect(within(kim).queryByRole('button')).not.toBeInTheDocument();
  expect(within(kim).getByText('The campaign is closed, so this can’t change.')).toBeInTheDocument();
});

test('with nothing to decide, the page says so', async () => {
  reviewsApi([]);
  renderApp('/reviews');

  expect(await screen.findByText('Nothing left to decide. When a campaign gives you access to review, it shows up here.')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /Keep selected/ })).not.toBeInTheDocument();
});

test('a failed load is an error, not an empty list', async () => {
  reviewsApi([], { 'GET /reviews/items?page=1&pageSize=100&state=open': () => ({ status: 500, body: { title: 'Server error' } }) });
  renderApp('/reviews');

  expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load your items.');
  expect(screen.queryByText(/Nothing left to decide/)).not.toBeInTheDocument();
});

test('overdue items are marked', async () => {
  reviewsApi([item({ accountLogin: 'sam', overdue: true })]);
  renderApp('/reviews');

  const card = await screen.findByRole('article', { name: 'sam, Read only on AWS' });
  expect(within(card).getByText('Overdue')).toBeInTheDocument();
});

test('hostile text from imports is shown as text', async () => {
  reviewsApi([item({ accountLogin: '<img src=x onerror=alert(1)>', personName: '=HYPERLINK("x")' })]);
  renderApp('/reviews');

  expect(await screen.findByRole('heading', { name: '<img src=x onerror=alert(1)>, Read only on AWS' })).toBeInTheDocument();
  expect(document.querySelector('img')).toBeNull();
});
