import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { hintText } from '../reviews/api';
import { canChange } from '../shell/RequireRole';
import { fetchUsers, usersKey } from '../users/api';
import { campaignKey, fetchItems, itemPageSize, reassignItem, type CampaignDetail, type CampaignItem, type ItemFilter } from './api';

const decisionLabel = { keep: 'Kept', revoke: 'Revoked', not_reviewed: 'Not reviewed' } as const;

export function CampaignItems({ detail }: { detail: CampaignDetail }) {
  const { data: me } = useMe();
  const id = detail.campaign.id;
  const ids = { reviewer: useId(), system: useId(), state: useId() };
  const [filter, setFilter] = useState<ItemFilter>({ page: 1 });
  const { data, isPending, isError } = useQuery({
    queryKey: ['campaign-items', id, filter],
    queryFn: () => fetchItems(id, filter),
  });
  const canReassign = canChange(me) && detail.campaign.status !== 'closed';
  const emails = new Map(detail.reviewers.map((r) => [r.userId, r.email ?? 'Unknown user']));
  const pages = Math.max(1, Math.ceil((data?.total ?? 0) / itemPageSize));

  function change(next: Partial<ItemFilter>) {
    setFilter((f) => ({ ...f, ...next, page: next.page ?? 1 }));
  }

  return (
    <section aria-labelledby="items" className="mt-8">
      <h2 id="items" className="text-lg font-semibold">
        Items
      </h2>
      <div className="mt-2 flex flex-wrap gap-3">
        <div>
          <label htmlFor={ids.reviewer} className="block text-sm font-medium">
            Reviewer
          </label>
          <select
            id={ids.reviewer}
            value={filter.reviewerUserId ?? ''}
            onChange={(e) => change({ reviewerUserId: e.target.value || undefined })}
            className="mt-1 min-h-11 rounded border border-slate-500 p-2"
          >
            <option value="">Anyone</option>
            {detail.reviewers.map((r) => (
              <option key={r.userId} value={r.userId}>
                {r.email ?? 'Unknown user'}
              </option>
            ))}
          </select>
        </div>
        <div>
          <label htmlFor={ids.system} className="block text-sm font-medium">
            System
          </label>
          <select
            id={ids.system}
            value={filter.system ?? ''}
            onChange={(e) => change({ system: e.target.value || undefined })}
            className="mt-1 min-h-11 rounded border border-slate-500 p-2"
          >
            <option value="">Any</option>
            {detail.systems.map((s) => (
              <option key={s.name} value={s.name}>
                {s.name}
              </option>
            ))}
          </select>
        </div>
        <div>
          <label htmlFor={ids.state} className="block text-sm font-medium">
            State
          </label>
          <select
            id={ids.state}
            value={filter.state ?? ''}
            onChange={(e) => change({ state: (e.target.value || undefined) as ItemFilter['state'] })}
            className="mt-1 min-h-11 rounded border border-slate-500 p-2"
          >
            <option value="">All</option>
            <option value="open">Open</option>
            <option value="decided">Decided</option>
          </select>
        </div>
      </div>

      {isPending && (
        <p role="status" className="mt-3">
          Loading items…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-3">
          Couldn’t load the items.
        </p>
      )}
      {data?.items.length === 0 && <p className="mt-3">No items match.</p>}
      {data && data.items.length > 0 && (
        <>
          <p className="mt-3 text-sm text-slate-700">{data.total} matching.</p>
          <ul aria-label="Items" className="mt-2 space-y-3">
            {data.items.map((item) => (
              <li key={item.id} className="rounded border border-slate-300 bg-white p-3">
                <ItemRow item={item} reviewer={emails.get(item.reviewerUserId) ?? 'Unknown user'} />
                {canReassign && item.decision === null && <Reassign campaignId={id} item={item} />}
              </li>
            ))}
          </ul>
        </>
      )}

      {pages > 1 && (
        <nav aria-label="Item pages" className="mt-4 flex items-center gap-3">
          <button
            type="button"
            disabled={filter.page <= 1}
            onClick={() => change({ page: filter.page - 1 })}
            className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
          >
            Previous
          </button>
          <span>
            Page {filter.page} of {pages}
          </span>
          <button
            type="button"
            disabled={filter.page >= pages}
            onClick={() => change({ page: filter.page + 1 })}
            className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
          >
            Next
          </button>
        </nav>
      )}
    </section>
  );
}

function ItemRow({ item, reviewer }: { item: CampaignItem; reviewer: string }) {
  return (
    <>
      <p className="font-medium break-words">
        {item.personName ?? 'No person linked'} · {item.accountLogin}, {item.entitlementName} on {item.systemName}
      </p>
      <p className="text-sm break-all text-slate-700">Reviewer: {reviewer}</p>
      {item.hints.length > 0 && (
        <ul className="mt-1 flex flex-wrap gap-1 text-sm" aria-label="Risk hints">
          {item.hints.map((hint) => (
            <li key={hint} className="rounded bg-amber-50 px-2 text-amber-950">
              {hintText(hint, item.hintDetails[hint])}
            </li>
          ))}
        </ul>
      )}
      <p className="mt-1 text-sm">
        {item.decision ? decisionLabel[item.decision] : 'Open'}
        {item.reason && <span className="break-words"> · “{item.reason}”</span>}
      </p>
    </>
  );
}

function Reassign({ campaignId, item }: { campaignId: string; item: CampaignItem }) {
  const queryClient = useQueryClient();
  const ids = { to: useId(), reason: useId() };
  const [open, setOpen] = useState(false);
  const [to, setTo] = useState('');
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const { data: users } = useQuery({ queryKey: usersKey, queryFn: fetchUsers, enabled: open });
  // Auditors can't decide anything, and disabled users can't sign in.
  const candidates = (users ?? []).filter((u) => u.disabledAt === null && u.role !== 'auditor' && u.id !== item.reviewerUserId);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (!to) {
      setProblem('Choose the new reviewer.');
      return;
    }
    if (reason.trim() === '') {
      setProblem('Write why. Every reassignment is recorded with its reason.');
      return;
    }
    setBusy(true);
    setProblem(null);
    try {
      await reassignItem(campaignId, item.id, to, reason.trim());
      setOpen(false);
      setReason('');
      setTo('');
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['campaign-items', campaignId] }),
        queryClient.invalidateQueries({ queryKey: campaignKey(campaignId) }),
      ]);
    } catch (error) {
      setProblem(problemText(error));
    } finally {
      setBusy(false);
    }
  }

  if (!open) {
    return (
      <button type="button" onClick={() => setOpen(true)} className="mt-2 min-h-11 text-blue-800 underline">
        Reassign
      </button>
    );
  }
  return (
    <form onSubmit={(e) => void onSubmit(e)} className="mt-2 space-y-2 border-t border-slate-200 pt-2">
      <div>
        <label htmlFor={ids.to} className="block text-sm font-medium">
          New reviewer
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
          Reassign
        </button>
        <button type="button" onClick={() => setOpen(false)} className="min-h-11 px-3 text-blue-800 underline">
          Cancel
        </button>
      </div>
    </form>
  );
}
