import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router';
import { api } from '../api/client';
import { useMe } from '../auth/session';
import { CsvImport } from '../imports/CsvImport';
import { canChange } from '../shell/RequireRole';

interface Person {
  id: string;
  employeeId: string;
  email: string;
  name: string;
  department: string | null;
  managerId: string | null;
  status: 'active' | 'left';
  endedOn: string | null;
}

interface PersonPage {
  items: Person[];
  total: number;
  page: number;
  pageSize: number;
}

const pageSize = 50;
const filters = [
  { value: '', label: 'Everyone' },
  { value: 'active', label: 'Active' },
  { value: 'left', label: 'Left' },
] as const;

export function PeoplePage() {
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const [params, setParams] = useSearchParams();
  const status = filters.find((f) => f.value === params.get('status'))?.value ?? '';
  const page = Math.max(1, Number.parseInt(params.get('page') ?? '1', 10) || 1);
  const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
  if (status) {
    query.set('status', status);
  }
  const { data, isPending, isError } = useQuery({
    queryKey: ['people', status, page],
    queryFn: () => api.get<PersonPage>(`/people?${query.toString()}`),
  });
  const pages = Math.max(1, Math.ceil((data?.total ?? 0) / pageSize));

  function go(next: { status?: string; page?: number }) {
    const s = next.status ?? status;
    const p = next.page ?? 1;
    setParams({ ...(s ? { status: s } : {}), ...(p > 1 ? { page: String(p) } : {}) });
  }

  return (
    <>
      <h1 className="text-xl font-semibold">People</h1>
      <p className="mt-1 text-sm text-slate-700">From the HR export. Accounts are linked to people by email; people who left are flagged in reviews.</p>

      {canChange(me) && (
        <CsvImport
          path="/people/import"
          title="Upload people"
          hint="Columns: employee_id, email, name, department, manager_employee_id, status, end_date. The file is the whole list: anyone missing from it is marked as left."
          onApplied={() => void queryClient.invalidateQueries({ queryKey: ['people'] })}
        />
      )}

      <div className="mt-6 flex flex-wrap gap-2" role="group" aria-label="Show">
        {filters.map((f) => (
          <button
            key={f.value}
            type="button"
            aria-pressed={status === f.value}
            onClick={() => go({ status: f.value })}
            className={`min-h-11 rounded border px-3 ${status === f.value ? 'border-blue-800 bg-blue-800 text-white' : 'border-slate-500'}`}
          >
            {f.label}
          </button>
        ))}
      </div>

      {isPending && (
        <p role="status" className="mt-4">
          Loading people…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load people. Reload the page to try again.
        </p>
      )}
      {data?.items.length === 0 && <p className="mt-4">No one here yet.</p>}
      {data && data.items.length > 0 && (
        <>
          <p className="mt-4 text-sm text-slate-700">{data.total} in total.</p>
          <ul aria-label="People" className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
            {data.items.map((person) => (
              <li key={person.id} className="flex flex-wrap gap-x-4 gap-y-1 p-3">
                <span className="min-w-0 font-medium break-words">{person.name}</span>
                <span className="min-w-0 text-sm break-all text-slate-700">{person.email}</span>
                <span className="text-sm text-slate-700">{person.department ?? 'No department'}</span>
                <span className="text-sm text-slate-700">#{person.employeeId}</span>
                {person.status === 'left' && (
                  <span className="rounded bg-amber-200 px-2 text-sm">Left{person.endedOn ? ` ${person.endedOn}` : ''}</span>
                )}
              </li>
            ))}
          </ul>
        </>
      )}

      {pages > 1 && (
        <nav aria-label="Pages" className="mt-6 flex items-center gap-3">
          <button type="button" disabled={page <= 1} onClick={() => go({ page: page - 1 })} className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50">
            Previous
          </button>
          <span>
            Page {page} of {pages}
          </span>
          <button
            type="button"
            disabled={page >= pages}
            onClick={() => go({ page: page + 1 })}
            className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
          >
            Next
          </button>
        </nav>
      )}
    </>
  );
}
