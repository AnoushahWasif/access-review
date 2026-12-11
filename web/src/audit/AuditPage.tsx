import { useInfiniteQuery, useMutation } from '@tanstack/react-query';
import { useId } from 'react';
import { Link, useSearchParams } from 'react-router';
import { problemText } from '../api/problem';
import { formatTime } from '../format';
import { actionText, auditPageSize, dataLines, fetchEvents, targetTypes, verifyChain, type AuditFilter } from './api';

export function AuditPage() {
  const [params, setParams] = useSearchParams();
  const typeId = useId();
  const filter: AuditFilter = {
    targetType: targetTypes.find((t) => t.value === params.get('targetType'))?.value,
    targetId: params.get('targetId') ?? undefined,
  };
  const events = useInfiniteQuery({
    queryKey: ['audit', filter.targetType ?? '', filter.targetId ?? ''],
    queryFn: ({ pageParam }) => fetchEvents(filter, pageParam),
    initialPageParam: undefined as number | undefined,
    // Seqs only go up, so "before the last one shown" is the next page even while new events arrive.
    getNextPageParam: (last) => (last.length === auditPageSize ? last[last.length - 1]?.seq : undefined),
  });
  const shown = events.data?.pages.flat() ?? [];

  return (
    <>
      <h1 className="text-xl font-semibold">Audit log</h1>
      <p className="mt-1 text-sm text-slate-700">
        Every change, newest first. Each event’s hash covers the one before it, so an edited or deleted event breaks the chain.
      </p>

      <ChainCheck />

      <div className="mt-6 flex flex-wrap items-end gap-3">
        <div>
          <label htmlFor={typeId} className="block text-sm font-medium">
            About
          </label>
          <select
            id={typeId}
            value={filter.targetType ?? ''}
            onChange={(e) => setParams(e.target.value ? { targetType: e.target.value } : {})}
            className="mt-1 min-h-11 rounded border border-slate-500 p-2"
          >
            <option value="">Everything</option>
            {targetTypes.map((t) => (
              <option key={t.value} value={t.value}>
                {t.label}
              </option>
            ))}
          </select>
        </div>
        {filter.targetId && (
          <p className="text-sm">
            Only <span className="font-mono break-all">{filter.targetId}</span>.{' '}
            <Link to={filter.targetType ? `/audit?targetType=${filter.targetType}` : '/audit'} className="text-blue-800 underline">
              Show all
            </Link>
          </p>
        )}
      </div>

      {events.isPending && (
        <p role="status" className="mt-4">
          Loading events…
        </p>
      )}
      {events.isError && !events.data && (
        <p role="alert" className="mt-4">
          Couldn’t load the audit log. Reload the page to try again.
        </p>
      )}
      {events.data && shown.length === 0 && <p className="mt-4">No events.</p>}
      {shown.length > 0 && (
        <ol aria-label="Events" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {shown.map((e) => (
            <li key={e.seq} className="p-3">
              <p className="flex flex-wrap gap-x-3">
                <span className="font-mono text-sm text-slate-700">#{e.seq}</span>
                <span className="font-medium">{actionText(e.action)}</span>
                <span className="text-sm text-slate-700">{formatTime(e.at)}</span>
              </p>
              <p className="text-sm break-all text-slate-700">
                {e.targetType}
                {(e.targetEmail ?? e.targetId) && <> {e.targetEmail ?? e.targetId}</>} · by {e.actorEmail ?? e.actorUserId ?? 'the system'}
              </p>
              {dataLines(e.data, e.dataEmails).length > 0 && (
                <ul className="mt-1 text-sm">
                  {dataLines(e.data, e.dataEmails).map((line, i) => (
                    // Lines can repeat; their order is the key.
                    <li key={i} className="break-words">
                      {line}
                    </li>
                  ))}
                </ul>
              )}
              <p className="mt-1 font-mono text-xs text-slate-600" title={e.hash}>
                hash {e.hash.slice(0, 16)}…
              </p>
            </li>
          ))}
        </ol>
      )}
      {events.hasNextPage && (
        <button
          type="button"
          disabled={events.isFetchingNextPage}
          onClick={() => void events.fetchNextPage()}
          className="mt-4 min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50"
        >
          Older events
        </button>
      )}
      {events.isFetchNextPageError && (
        <p role="alert" className="mt-2">
          Couldn’t load older events. Try again.
        </p>
      )}
    </>
  );
}

function ChainCheck() {
  const check = useMutation({ mutationFn: verifyChain });
  const report = check.data;
  return (
    <section aria-label="Chain check" className="mt-4 rounded border border-slate-300 bg-white p-3">
      <button
        type="button"
        disabled={check.isPending}
        onClick={() => check.mutate()}
        className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60"
      >
        Check the chain
      </button>
      <div aria-live="polite" className="mt-2">
        {check.isPending && <p role="status">Checking every event…</p>}
        {check.isError && (
          <p role="alert" className="text-red-800">
            {problemText(check.error)}
          </p>
        )}
        {report?.valid && (
          <p role="status" className="text-green-900">
            Intact. {report.checked} events checked
            {report.headSeq !== null && (
              <>
                ; the latest is #{report.headSeq} with hash <span className="font-mono break-all">{report.headHash}</span>
              </>
            )}
            .
          </p>
        )}
        {report && !report.valid && (
          <p role="alert" className="font-medium text-red-800">
            Broken{report.brokenAt ? ` at #${String(report.brokenAt.seq)}: ${report.brokenAt.reason}` : ''}. Events from there on can’t be trusted as
            recorded.
          </p>
        )}
      </div>
    </section>
  );
}
