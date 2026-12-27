import { screen, waitFor, within } from '@testing-library/react';
import { fakeApi, me, type Call } from '../test/fakeApi';
import { renderApp } from '../test/render';
import { maxBytes, type ImportOutcome } from './CsvImport';

const emptyPeople = { status: 200, body: { items: [], total: 0, page: 1, pageSize: 50 } };

function csv(name = 'people.csv', content = 'employee_id,email\n1,a@example.test\n') {
  return new File([content], name, { type: 'text/csv' });
}

function outcome(overrides: Partial<ImportOutcome>): ImportOutcome {
  return { status: 'applied', problems: [], warnings: [], counts: {}, moreProblems: false, message: null, ...overrides };
}

/** An admin on the People page, where each upload becomes job jN with the outcome given for it. */
function peopleApi(outcomes: ImportOutcome[], extra: Record<string, unknown> = {}) {
  let uploads = 0;
  return fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /people?page=1&pageSize=50': emptyPeople,
    'POST /people/import': () => {
      uploads += 1;
      return { status: 202, body: { jobId: `j${String(uploads)}`, uploadId: `u${String(uploads)}` } };
    },
    ...Object.fromEntries(
      outcomes.map((o, i) => [`GET /jobs/j${String(i + 1)}`, { status: 200, body: { id: `j${String(i + 1)}`, status: 'succeeded', lastError: null, outcome: o } }]),
    ),
    ...extra,
  } as Parameters<typeof fakeApi>[0]);
}

const uploadsIn = (calls: Call[]) => calls.filter((c) => c.method === 'POST' && c.path === '/people/import');

async function upload(user: ReturnType<typeof renderApp>['user'], file: File) {
  await user.upload(await screen.findByLabelText('CSV file, up to 5 MB'), file);
  await user.click(screen.getByRole('button', { name: 'Upload' }));
}

test('an applied import shows its counts and reloads the list', async () => {
  const api = peopleApi([outcome({ counts: { added: 3, markedLeft: 1 }, warnings: [{ row: 2, column: 'department', reason: 'Empty; left blank.' }] })]);
  const { user } = renderApp('/people');

  await upload(user, csv());

  expect(await screen.findByText('Imported. added 3, marked left 1.')).toBeInTheDocument();
  expect(within(screen.getByRole('list', { name: 'Warnings' })).getByText('Row 2, department: Empty; left blank.')).toBeInTheDocument();
  const form = uploadsIn(api.calls)[0]?.body as FormData;
  expect((form.get('file') as File).name).toBe('people.csv');
  expect(form.get('confirm')).toBeNull();
  await waitFor(() => expect(api.calls.filter((c) => c.path.startsWith('/people?'))).toHaveLength(2));
});

test('after an applied import the file box is empty, and a second import works and reloads again', async () => {
  const api = peopleApi([outcome({ counts: { added: 3 } }), outcome({ counts: { added: 5 } })]);
  const { user } = renderApp('/people');

  await upload(user, csv());
  await screen.findByText('Imported. added 3.');
  expect(screen.getByLabelText<HTMLInputElement>('CSV file, up to 5 MB').files).toHaveLength(0);
  await user.click(screen.getByRole('button', { name: 'Upload' }));
  expect(await screen.findByText('Choose a CSV file first.')).toBeInTheDocument();
  expect(uploadsIn(api.calls)).toHaveLength(1);

  await upload(user, csv('people-2.csv'));
  await screen.findByText('Imported. added 5.');
  await waitFor(() => expect(api.calls.filter((c) => c.path.startsWith('/people?'))).toHaveLength(3));
});

test('a rejected file lists every problem by row and column, and says when there are more', async () => {
  peopleApi([
    outcome({
      status: 'rejected',
      problems: [
        { row: 0, column: 'email', reason: 'Missing column.' },
        { row: 4, column: 'status', reason: 'Use active or left.' },
      ],
      moreProblems: true,
    }),
  ]);
  const { user } = renderApp('/people');

  await upload(user, csv());

  const problems = await screen.findByRole('list', { name: 'Problems' });
  expect(within(problems).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
    'File, email: Missing column.',
    'Row 4, status: Use active or left.',
  ]);
  expect(screen.getByText('Nothing was imported. Fix these and upload the file again:')).toBeInTheDocument();
  expect(screen.getByText('There are more problems than shown here.')).toBeInTheDocument();
});

test('a file that would remove a lot waits for “Import anyway”, which sends it again with confirm', async () => {
  const api = peopleApi([
    outcome({ status: 'needs_confirm', message: 'This file would mark 40 of 120 people as left.', counts: { markedLeft: 40 } }),
    outcome({ counts: { markedLeft: 40 } }),
  ]);
  const { user } = renderApp('/people');

  await upload(user, csv());
  expect(await screen.findByText(/This file would mark 40 of 120 people as left\. Nothing was changed yet\./)).toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Import anyway' }));

  expect(await screen.findByText('Imported. marked left 40.')).toBeInTheDocument();
  const [first, second] = uploadsIn(api.calls).map((c) => c.body as FormData);
  expect(first?.get('confirm')).toBeNull();
  expect(second?.get('confirm')).toBe('true');
  expect((second?.get('file') as File).name).toBe('people.csv');
});

test('cancelling the confirmation sends nothing more and empties the file box', async () => {
  const api = peopleApi([outcome({ status: 'needs_confirm', message: 'This file would mark 40 of 120 people as left.' })]);
  const { user } = renderApp('/people');

  await upload(user, csv());
  await user.click(await screen.findByRole('button', { name: 'Cancel' }));

  expect(screen.queryByRole('button', { name: 'Import anyway' })).not.toBeInTheDocument();
  expect(screen.getByLabelText<HTMLInputElement>('CSV file, up to 5 MB').files).toHaveLength(0);
  expect(uploadsIn(api.calls)).toHaveLength(1);
});

test('a file over 5 MB is refused before it is sent', async () => {
  const api = peopleApi([]);
  const { user } = renderApp('/people');

  await upload(user, new File([new Uint8Array(maxBytes + 1)], 'huge.csv', { type: 'text/csv' }));

  expect(await screen.findByRole('alert')).toHaveTextContent('That file is over 5 MB.');
  expect(uploadsIn(api.calls)).toHaveLength(0);
});

test('an empty file, or no file, is refused before anything is sent', async () => {
  const api = peopleApi([]);
  const { user } = renderApp('/people');

  await user.click(await screen.findByRole('button', { name: 'Upload' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Choose a CSV file first.');

  await upload(user, csv('empty.csv', ''));
  expect(await screen.findByRole('alert')).toHaveTextContent('That file is empty.');
  expect(uploadsIn(api.calls)).toHaveLength(0);
});

test('the server’s refusals are said in words', async () => {
  peopleApi([], {
    'POST /people/import': { status: 413, body: { title: 'File too large', detail: 'Uploads can be at most 5 MB. Split the file.' } },
  });
  const { user } = renderApp('/people');

  await upload(user, csv());

  expect(await screen.findByRole('alert')).toHaveTextContent('File too large. Uploads can be at most 5 MB. Split the file.');
});

test('too many uploads get the rate-limit message', async () => {
  peopleApi([], { 'POST /people/import': { status: 429, body: {} } });
  const { user } = renderApp('/people');

  await upload(user, csv());

  expect(await screen.findByRole('alert')).toHaveTextContent('Too many requests. Wait a minute and try again.');
});

test('a job that crashed says nothing was changed', async () => {
  peopleApi([], { 'GET /jobs/j1': { status: 200, body: { id: 'j1', status: 'failed', lastError: 'worker stopped', outcome: null } } });
  const { user } = renderApp('/people');

  await upload(user, csv());

  expect(await screen.findByRole('alert')).toHaveTextContent('The import failed: worker stopped. Nothing was changed.');
});

test('an auditor sees people but gets no upload', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /people?page=1&pageSize=50': {
      status: 200,
      body: {
        items: [
          { id: 'p1', employeeId: '1001', email: 'sam@example.test', name: 'Sam Lee', department: 'Engineering', managerId: null, status: 'left', endedOn: '2026-11-30' },
        ],
        total: 1,
        page: 1,
        pageSize: 50,
      },
    },
  });
  renderApp('/people');

  const person = within(await screen.findByRole('list', { name: 'People' })).getByRole('listitem');
  expect(person).toHaveTextContent('Sam Lee');
  expect(person).toHaveTextContent('Left 2026-11-30');
  expect(screen.queryByLabelText('CSV file, up to 5 MB')).not.toBeInTheDocument();
  expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
});

test('the people filter and pages are in the address', async () => {
  const api = fakeApi({
    'GET /auth/me': me({ role: 'auditor' }),
    'GET /people?page=2&pageSize=50&status=left': { status: 200, body: { items: [], total: 60, page: 2, pageSize: 50 } },
  });
  renderApp('/people?status=left&page=2');

  await screen.findByText('No one here yet.');
  expect(screen.getByRole('button', { name: 'Left' })).toHaveAttribute('aria-pressed', 'true');
  expect(api.calls.some((c) => c.path === '/people?page=2&pageSize=50&status=left')).toBe(true);
});

test('a CSV system takes a grants file at its own address; a GitHub system has no upload', async () => {
  const system = { id: 's1', name: 'AWS', kind: 'csv', ownerUserId: null, createdAt: '2026-11-01T09:00:00Z', lastSyncAt: null };
  const api = fakeApi({
    'GET /auth/me': me({ role: 'admin' }),
    'GET /systems': { status: 200, body: [system, { ...system, id: 's2', name: 'GitHub acme', kind: 'github' }] },
    'GET /systems/s1/sync-runs': { status: 200, body: [] },
    'GET /systems/s2/sync-runs': { status: 200, body: [] },
    'POST /systems/s1/import': { status: 202, body: { jobId: 'j1' } },
    'GET /jobs/j1': { status: 200, body: { id: 'j1', status: 'succeeded', outcome: outcome({ counts: { grantsAdded: 2 } }) } },
  });
  const { user, unmount } = renderApp('/systems/s1');

  expect(await screen.findByRole('heading', { name: 'Upload grants' })).toBeInTheDocument();
  await upload(user, csv('aws.csv'));
  expect(await screen.findByText('Imported. grants added 2.')).toBeInTheDocument();
  await waitFor(() => expect(api.calls.filter((c) => c.path === '/systems/s1/sync-runs')).toHaveLength(2));
  unmount();

  renderApp('/systems/s2');
  await screen.findByRole('heading', { name: 'GitHub acme' });
  expect(screen.queryByRole('heading', { name: 'Upload grants' })).not.toBeInTheDocument();
});
