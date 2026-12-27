import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { useSearchParams } from 'react-router';
import { ApiError } from '../api/client';
import { bulkKeep, decide, fetchReviews, needsReason, pageSize, reviewsKey, type ReviewItem, type StateFilter } from './api';
import { ItemCard, type Decision } from './ItemCard';

interface Notice {
  kind: 'done' | 'problem';
  text: string;
}

const filters: { value: StateFilter; label: string }[] = [
  { value: 'open', label: 'To decide' },
  { value: 'decided', label: 'Decided' },
  { value: 'all', label: 'All' },
];

const decisionWords = { keep: 'keep', revoke: 'revoke', not_reviewed: 'not reviewed' } as const;

function groupByPerson(items: ReviewItem[]) {
  const groups = new Map<string, { label: string; items: ReviewItem[] }>();
  for (const item of items) {
    const key = item.personName ?? item.personEmail ?? '';
    const label = item.personName ?? item.personEmail ?? 'No person linked';
    const group = groups.get(key) ?? { label, items: [] };
    group.items.push(item);
    groups.set(key, group);
  }
  return [...groups.values()];
}

function ids(problem: Record<string, unknown>, name: string): string[] {
  const value = problem[name];
  return Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];
}

function decisionProblem(error: unknown, item: ReviewItem): string {
  if (!(error instanceof ApiError)) {
    return 'Couldn’t reach the server. Your choice wasn’t saved.';
  }
  const what = `${item.accountLogin}, ${item.entitlementName} on ${item.systemName}`;
  const current = error.problem.current as Partial<ReviewItem> | undefined;
  if (error.status === 409 && current) {
    const now = current.decision ? decisionWords[current.decision] : 'undecided';
    const reason = current.reason ? ` (“${current.reason}”)` : '';
    return `Someone changed ${what} since you loaded it. It’s now ${now}${reason}. Your choice wasn’t saved; check it and decide again.`;
  }
  if (error.status === 404) {
    return `${what} isn’t assigned to you any more. It may have been moved to another reviewer.`;
  }
  return `${what}: ${error.problem.title ?? error.message}`;
}

function bulkProblem(error: unknown): string {
  if (!(error instanceof ApiError)) {
    return 'Couldn’t reach the server. Nothing was kept.';
  }
  const flagged = ids(error.problem, 'flaggedItems').length;
  const decided = ids(error.problem, 'decidedItems').length;
  const own = ids(error.problem, 'ownItems').length;
  if (flagged > 0) {
    return `Nothing was kept: ${flagged} of the selected items need a reason. Keep those one at a time.`;
  }
  if (decided > 0) {
    return `Nothing was kept: ${decided} of the selected items were already decided, maybe in another tab. The list is up to date now.`;
  }
  if (own > 0) {
    return `Nothing was kept: ${own} of the selected items are about your own access. Ask an Admin to reassign them.`;
  }
  if (error.status === 404) {
    return 'Nothing was kept: some selected items aren’t assigned to you any more. The list is up to date now.';
  }
  return `Nothing was kept: ${error.problem.title ?? error.message}`;
}

export function ReviewsPage() {
  const [params, setParams] = useSearchParams();
  const state = (filters.find((f) => f.value === params.get('state'))?.value ?? 'open') satisfies StateFilter;
  const page = Math.max(1, Number.parseInt(params.get('page') ?? '1', 10) || 1);
  const queryClient = useQueryClient();
  const { data, isPending, isError } = useQuery({ queryKey: reviewsKey(state, page), queryFn: () => fetchReviews(state, page) });

  const [notice, setNotice] = useState<Notice | null>(null);
  const [busy, setBusy] = useState<Set<string>>(new Set());
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [focusIndex, setFocusIndex] = useState(0);
  const [refocusRequests, setRefocusRequests] = useState(0);
  const refocusesDone = useRef(0);
  const cards = useRef(new Map<string, HTMLElement>());

  const groups = useMemo(() => groupByPerson(data?.items ?? []), [data]);
  const flat = useMemo(() => groups.flatMap((g) => g.items), [groups]);
  const selectable = (item: ReviewItem) => item.campaignStatus === 'active' && item.decision === null && !needsReason(item);
  const selectableItems = flat.filter(selectable);
  const chosen = selectableItems.filter((i) => selected.has(i.id));

  // Items leave the list as they're decided; keep the focus on the one that took its place.
  const safeIndex = Math.min(focusIndex, Math.max(flat.length - 1, 0));
  if (safeIndex !== focusIndex) {
    setFocusIndex(safeIndex);
  }

  // After a decision the list reloads and the decided item may be gone: focus whatever is in its place.
  useEffect(() => {
    if (refocusRequests !== refocusesDone.current && !isPending) {
      refocusesDone.current = refocusRequests;
      const item = flat[safeIndex];
      if (item) {
        cards.current.get(item.id)?.focus();
      }
    }
  }, [refocusRequests, isPending, flat, safeIndex]);

  function refresh() {
    return queryClient.invalidateQueries({ queryKey: ['reviews'] });
  }

  function moveFocus(to: number) {
    const index = Math.min(Math.max(to, 0), flat.length - 1);
    const item = flat[index];
    if (item) {
      setFocusIndex(index);
      cards.current.get(item.id)?.focus();
    }
  }

  function onListKey(event: KeyboardEvent<HTMLElement>) {
    const target = event.target as HTMLElement;
    if (target.closest('textarea, input, select') || event.ctrlKey || event.metaKey || event.altKey) {
      return;
    }
    if (event.key === 'j' || event.key === 'ArrowDown') {
      event.preventDefault();
      moveFocus(safeIndex + 1);
    } else if (event.key === 'k' || event.key === 'ArrowUp') {
      event.preventDefault();
      moveFocus(safeIndex - 1);
    }
  }

  async function onDecide(item: ReviewItem, decision: Decision, reason: string): Promise<boolean> {
    setBusy((b) => new Set(b).add(item.id));
    try {
      await decide(item, decision, reason);
      setNotice({ kind: 'done', text: `${decision === 'keep' ? 'Kept' : 'Revoked'} ${item.accountLogin}, ${item.entitlementName} on ${item.systemName}.` });
      setSelected((s) => {
        const next = new Set(s);
        next.delete(item.id);
        return next;
      });
      return true;
    } catch (error) {
      setNotice({ kind: 'problem', text: decisionProblem(error, item) });
      return false;
    } finally {
      setBusy((b) => {
        const next = new Set(b);
        next.delete(item.id);
        return next;
      });
      // Decided, changed elsewhere or moved away: either way the list and its ETags are stale.
      await refresh();
      setRefocusRequests((n) => n + 1);
    }
  }

  async function onBulkKeep() {
    const itemIds = chosen.map((i) => i.id);
    setBusy(new Set(itemIds));
    try {
      await bulkKeep(itemIds);
      setNotice({ kind: 'done', text: `Kept ${itemIds.length} ${itemIds.length === 1 ? 'item' : 'items'}.` });
      setSelected(new Set());
    } catch (error) {
      setNotice({ kind: 'problem', text: bulkProblem(error) });
    } finally {
      setBusy(new Set());
      await refresh();
    }
  }

  function toggle(id: string) {
    setSelected((s) => {
      const next = new Set(s);
      if (!next.delete(id)) {
        next.add(id);
      }
      return next;
    });
  }

  function setFilter(value: StateFilter) {
    setParams(value === 'open' ? {} : { state: value });
    setFocusIndex(0);
    setSelected(new Set());
  }

  const total = data?.total ?? 0;
  const pages = Math.max(1, Math.ceil(total / pageSize));

  return (
    <>
      <h1 className="text-xl font-semibold">My reviews</h1>
      <p className="mt-1 text-sm text-slate-700">
        Keyboard: <kbd>j</kbd>/<kbd>k</kbd> or <kbd>↓</kbd>/<kbd>↑</kbd> move, <kbd>y</kbd> keep, <kbd>n</kbd> revoke,{' '}
        <kbd>x</kbd> select for bulk keep, <kbd>Ctrl</kbd>+<kbd>Enter</kbd> keeps with the reason you typed.
      </p>

      <div className="mt-4 flex flex-wrap gap-2" role="group" aria-label="Show">
        {filters.map((f) => (
          <button
            key={f.value}
            type="button"
            aria-pressed={state === f.value}
            onClick={() => setFilter(f.value)}
            className={`min-h-11 rounded border px-3 ${state === f.value ? 'border-blue-800 bg-blue-800 text-white' : 'border-slate-500'}`}
          >
            {f.label}
          </button>
        ))}
      </div>

      <div aria-live="polite" className="mt-4">
        {notice && (
          <p
            role={notice.kind === 'problem' ? 'alert' : 'status'}
            className={`rounded border p-3 ${notice.kind === 'problem' ? 'border-red-300 bg-red-50 text-red-900' : 'border-green-300 bg-green-50 text-green-900'}`}
          >
            {notice.text}
          </p>
        )}
      </div>

      {isPending && (
        <p role="status" className="mt-4">
          Loading your items…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load your items. Reload the page to try again.
        </p>
      )}
      {data && flat.length === 0 && (
        <p className="mt-6">
          {state === 'decided'
            ? 'You haven’t decided anything yet.'
            : state === 'open'
              ? 'Nothing left to decide. When a campaign gives you access to review, it shows up here.'
              : 'Nothing to review. When a campaign gives you access to review, it shows up here.'}
        </p>
      )}

      {selectableItems.length > 0 && (
        <div className="sticky top-0 z-10 mt-4 flex flex-wrap items-center gap-2 border-b border-slate-300 bg-white py-2">
          <button
            type="button"
            disabled={chosen.length === 0 || busy.size > 0}
            onClick={() => void onBulkKeep()}
            className="min-h-11 rounded bg-green-800 px-3 font-medium text-white disabled:opacity-50"
          >
            Keep selected ({chosen.length})
          </button>
          <button
            type="button"
            onClick={() => setSelected(new Set(selectableItems.map((i) => i.id)))}
            className="min-h-11 px-2 text-blue-800 underline"
          >
            Select all without risk hints ({selectableItems.length})
          </button>
        </div>
      )}

      {/* Key handling for moving between items; each item is focusable itself. */}
      {/* eslint-disable-next-line jsx-a11y/no-static-element-interactions */}
      <div onKeyDown={onListKey}>
        {groups.map((group) => (
          <section key={group.label} className="mt-6" aria-label={group.label}>
            <h2 className="text-lg font-semibold">{group.label}</h2>
            <ul className="mt-2 space-y-3">
              {group.items.map((item) => {
                const index = flat.indexOf(item);
                return (
                  <li key={item.id}>
                    <ItemCard
                      item={item}
                      cardRef={(el) => {
                        if (el) {
                          cards.current.set(item.id, el);
                        } else {
                          cards.current.delete(item.id);
                        }
                      }}
                      tabbable={index === safeIndex}
                      selectable={selectable(item)}
                      selected={selected.has(item.id)}
                      busy={busy.has(item.id)}
                      onFocus={() => setFocusIndex(index)}
                      onToggle={() => toggle(item.id)}
                      onDecide={(decision, reason) => onDecide(item, decision, reason)}
                    />
                  </li>
                );
              })}
            </ul>
          </section>
        ))}
      </div>

      {pages > 1 && (
        <nav aria-label="Pages" className="mt-6 flex items-center gap-3">
          <button
            type="button"
            disabled={page <= 1}
            onClick={() => setParams({ ...(state === 'open' ? {} : { state }), page: String(page - 1) })}
            className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
          >
            Previous
          </button>
          <span>
            Page {page} of {pages}
          </span>
          <button
            type="button"
            disabled={page >= pages}
            onClick={() => setParams({ ...(state === 'open' ? {} : { state }), page: String(page + 1) })}
            className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
          >
            Next
          </button>
        </nav>
      )}
    </>
  );
}
