import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { fetchUsers, usersKey } from '../users/api';
import { fetchRemediations, handOver, markDone, pageSize, type Remediation, type StatusFilter } from './api';

const filters: { value: StatusFilter; label: string }[] = [
  { value: 'open', label: 'Open' },
  { value: 'marked_done', label: 'Marked done' },
  { value: 'verified', label: 'Verified' },
  { value: 'all', label: 'All' },
];

const statusText: Record<Remediation['status'], string> = {
  open: 'Open',
  marked_done: 'Marked done, waiting for a sync to confirm',
  verified: 'Verified by a sync',
};

type Notice = { kind: 'done' | 'failed'; text: string };

const what = (r: Remediation) => `${r.accountLogin}, ${r.entitlement} on ${r.systemName}`;

export function RemediationsPage() {
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const filterId = useId();
  const [status, setStatus] = useState<StatusFilter>('open');
  const [page, setPage] = useState(1);
  const [notice, setNotice] = useState<Notice | null>(null);
  const { data, isPending, isError } = useQuery({
    queryKey: ['remediations', status, page],
    queryFn: () => fetchRemediations(status, page),
  });
  const seesAll = me?.role === 'admin' || me?.role === 'auditor';

  const done = useMutation({
    mutationFn: (r: Remediation) => markDone(r.id),
    onMutate: () => setNotice(null),
    onSuccess: (_, r) => setNotice({ kind: 'done', text: `${what(r)} is marked done. The next sync of ${r.systemName} confirms it’s gone.` }),
    onError: (error, r) => setNotice({ kind: 'failed', text: `${what(r)}: ${problemText(error)}` }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['remediations'] }),
  });

  const pages = data ? Math.max(1, Math.ceil(data.total / pageSize)) : 1;

  return (
    <>
      <h1 className="text-xl font-semibold">Remediations</h1>
      <p className="mt-1 text-sm text-slate-700">
        {seesAll
          ? 'Every access a review said to revoke. The system’s owner removes it and marks it done; only a later sync can verify it’s gone.'
          : 'Access a review said to revoke, on systems you own. Remove it, then mark it done; the next sync verifies it’s gone.'}
      </p>

      <div className="mt-4 flex items-center gap-2">
        <label htmlFor={filterId} className="font-medium">
          Show
        </label>
        <select
          id={filterId}
          value={status}
          onChange={(e) => {
            setStatus(e.target.value as StatusFilter);
            setPage(1);
          }}
          className="min-h-11 rounded border border-slate-500 p-2"
        >
          {filters.map((f) => (
            <option key={f.value} value={f.value}>
              {f.label}
            </option>
          ))}
        </select>
        {data && <span className="text-sm text-slate-700">{data.total === 1 ? '1 remediation' : `${String(data.total)} remediations`}</span>}
      </div>

      {isPending && (
        <p role="status" className="mt-4">
          Loading remediations…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load the remediations. Reload the page to try again.
        </p>
      )}
      {notice?.kind === 'done' && (
        <p role="status" className="mt-4">
          {notice.text}
        </p>
      )}
      {notice?.kind === 'failed' && (
        <p role="alert" className="mt-4 rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {notice.text}
        </p>
      )}
      {data?.items.length === 0 && <p className="mt-4">{seesAll ? 'Nothing here.' : 'Nothing for you to remove.'}</p>}
      {data && data.items.length > 0 && (
        <ul aria-label="Remediations" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {data.items.map((r) => (
            <RemediationRow
              key={r.id}
              remediation={r}
              mine={r.ownerUserId === me?.id}
              canHandOver={me?.role === 'admin'}
              showOwner={seesAll}
              busy={done.isPending && done.variables.id === r.id}
              onDone={() => done.mutate(r)}
              onHandedOver={(updated) => {
                setNotice({ kind: 'done', text: `${what(updated)} now belongs to ${updated.ownerEmail ?? 'the new owner'}.` });
                void queryClient.invalidateQueries({ queryKey: ['remediations'] });
              }}
            />
          ))}
        </ul>
      )}
      {pages > 1 && (
        <nav aria-label="Pages" className="mt-4 flex items-center gap-3">
          <button type="button" disabled={page <= 1} onClick={() => setPage(page - 1)} className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-60">
            Previous
          </button>
          <span>
            Page {page} of {pages}
          </span>
          <button type="button" disabled={page >= pages} onClick={() => setPage(page + 1)} className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-60">
            Next
          </button>
        </nav>
      )}
    </>
  );
}

function RemediationRow({
  remediation: r,
  mine,
  canHandOver,
  showOwner,
  busy,
  onDone,
  onHandedOver,
}: {
  remediation: Remediation;
  mine: boolean;
  canHandOver: boolean;
  showOwner: boolean;
  busy: boolean;
  onDone: () => void;
  onHandedOver: (updated: Remediation) => void;
}) {
  return (
    <li className="p-3">
      <div className="flex flex-wrap items-start gap-x-4 gap-y-2">
        <div className="min-w-0 flex-1 basis-64">
          <p className="font-medium break-words">
            {r.accountLogin}
            {r.personName && <span className="font-normal text-slate-700"> ({r.personName})</span>}: {r.entitlement} on {r.systemName}
          </p>
          <p className="text-sm text-slate-700">
            {statusText[r.status]} · due {r.dueOn}
            {r.overdue && <span className="font-medium text-red-800"> · overdue</span>}
            {r.timesReopened > 0 && ` · reopened ${String(r.timesReopened)} ${r.timesReopened === 1 ? 'time' : 'times'}: a sync still saw the access`}
          </p>
          <p className="text-sm text-slate-700">
            From {r.campaignName}
            {showOwner && ` · owner ${r.ownerEmail ?? 'none'}`}
            {r.markedDoneAt && ` · marked done ${formatTime(r.markedDoneAt)}`}
            {r.verifiedAt && ` · verified ${formatTime(r.verifiedAt)}`}
          </p>
          {r.needsOwner && (
            <p className="mt-1 text-sm font-medium text-amber-900">
              {r.ownerUserId === null ? 'Nobody owns this, so nobody can mark it done.' : 'Its owner is disabled, so nobody can mark it done.'}
              {canHandOver ? ' Hand it to someone who can remove the access.' : ' An Admin can hand it to someone else.'}
            </p>
          )}
        </div>
        {mine && r.status === 'open' && (
          <button
            type="button"
            disabled={busy}
            onClick={onDone}
            aria-label={`Mark done: ${what(r)}`}
            className="min-h-11 rounded bg-blue-800 px-3 font-medium text-white disabled:opacity-60"
          >
            Mark done
          </button>
        )}
      </div>
      {canHandOver && r.status !== 'verified' && <HandOver remediation={r} onHandedOver={onHandedOver} />}
    </li>
  );
}

function HandOver({ remediation: r, onHandedOver }: { remediation: Remediation; onHandedOver: (updated: Remediation) => void }) {
  const ids = { to: useId(), reason: useId() };
  const [open, setOpen] = useState(false);
  const [to, setTo] = useState('');
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const { data: users } = useQuery({ queryKey: usersKey, queryFn: fetchUsers, enabled: open });
  // Auditors change nothing, and disabled users can't sign in to mark it done.
  const candidates = (users ?? []).filter((u) => u.disabledAt === null && u.role !== 'auditor' && u.id !== r.ownerUserId);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (!to) {
      setProblem('Choose the new owner.');
      return;
    }
    if (reason.trim() === '') {
      setProblem('Write why. Every hand-over is recorded with its reason.');
      return;
    }
    setBusy(true);
    setProblem(null);
    try {
      const updated = await handOver(r.id, to, reason.trim());
      setOpen(false);
      setTo('');
      setReason('');
      onHandedOver(updated);
    } catch (error) {
      setProblem(problemText(error));
    } finally {
      setBusy(false);
    }
  }

  if (!open) {
    return (
      <button type="button" onClick={() => setOpen(true)} aria-label={`Hand over: ${what(r)}`} className="mt-2 min-h-11 text-blue-800 underline">
        Hand over
      </button>
    );
  }
  return (
    <form onSubmit={(e) => void onSubmit(e)} aria-label={`Hand over ${what(r)}`} className="mt-2 max-w-lg space-y-2 border-t border-slate-200 pt-2">
      <div>
        <label htmlFor={ids.to} className="block text-sm font-medium">
          New owner
        </label>
        <select id={ids.to} value={to} onChange={(e) => setTo(e.target.value)} className="mt-1 block w-full min-h-11 rounded border border-slate-500 p-2">
          <option value="">Choose…</option>
          {candidates.map((u) => (
            <option key={u.id} value={u.id}>
              {u.email}
            </option>
          ))}
        </select>
      </div>
      <div>
        <label htmlFor={ids.reason} className="block text-sm font-medium">
          Reason
        </label>
        <textarea
          id={ids.reason}
          value={reason}
          maxLength={2000}
          rows={2}
          onChange={(e) => setReason(e.target.value)}
          className="mt-1 block w-full rounded border border-slate-500 p-2"
        />
      </div>
      {problem && (
        <p role="alert" className="text-red-800">
          {problem}
        </p>
      )}
      <div className="flex flex-wrap gap-2">
        <button type="submit" disabled={busy} className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60">
          Hand over
        </button>
        <button type="button" onClick={() => setOpen(false)} className="min-h-11 px-3 text-blue-800 underline">
          Cancel
        </button>
      </div>
    </form>
  );
}
