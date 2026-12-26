import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect, useId, useState, type FormEvent } from 'react';
import { Link, useParams } from 'react-router';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { countsText, formatTime } from '../format';
import { CsvImport } from '../imports/CsvImport';
import { isFinished, useJob } from '../jobs/api';
import { canChange } from '../shell/RequireRole';
import { fetchUsers, usersKey } from '../users/api';
import { AccountLinks } from './AccountLinks';
import { changeOwner, fetchSyncRuns, fetchSystems, kindLabel, startSync, systemsKey, type ConnectedSystem } from './api';

export function SystemPage() {
  const { id = '' } = useParams();
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const systems = useQuery({ queryKey: systemsKey, queryFn: fetchSystems });
  const system = systems.data?.find((s) => s.id === id);

  if (systems.isPending) {
    return <p role="status">Loading…</p>;
  }
  if (systems.isError) {
    return <p role="alert">Couldn’t load the system. Reload the page to try again.</p>;
  }
  if (!system) {
    return (
      <>
        <h1 className="text-xl font-semibold">System not found</h1>
        <p className="mt-2">
          It may have been removed.{' '}
          <Link to="/systems" className="text-blue-800 underline">
            Back to systems
          </Link>
        </p>
      </>
    );
  }

  return (
    <>
      <p className="text-sm">
        <Link to="/systems" className="text-blue-800 underline">
          Systems
        </Link>
      </p>
      <h1 className="mt-1 text-xl font-semibold break-words">{system.name}</h1>
      <p className="mt-1 text-sm text-slate-700">
        {kindLabel[system.kind]} · added {formatTime(system.createdAt)}
      </p>
      {canChange(me) && <OwnerForm system={system} />}
      {system.kind === 'github' && canChange(me) && <SyncNow system={system} />}
      {system.kind === 'csv' && canChange(me) && (
        <CsvImport
          path={`/systems/${system.id}/import`}
          title="Upload grants"
          hint="Columns: account_id, login, email, entitlement, privileged, last_login. One row per grant; the file replaces what this system had."
          onApplied={() => {
            void queryClient.invalidateQueries({ queryKey: ['accounts', system.id] });
            void queryClient.invalidateQueries({ queryKey: ['sync-runs', system.id] });
            void queryClient.invalidateQueries({ queryKey: systemsKey });
          }}
        />
      )}
      {canChange(me) && <AccountLinks systemId={system.id} />}
      <SyncRuns systemId={system.id} />
    </>
  );
}

function OwnerForm({ system }: { system: ConnectedSystem }) {
  const queryClient = useQueryClient();
  const ids = { owner: useId(), hint: useId() };
  const [owner, setOwner] = useState(system.ownerUserId ?? '');
  const [done, setDone] = useState(false);
  const { data: users } = useQuery({ queryKey: usersKey, queryFn: fetchUsers });
  const current = users?.find((u) => u.id === system.ownerUserId);
  // An owner set before they became an Auditor or were disabled still shows, so it's clear why to change it.
  const choices = (users ?? []).filter((u) => (u.disabledAt === null && u.role !== 'auditor') || u.id === current?.id);

  const save = useMutation({
    mutationFn: () => changeOwner(system.id, owner || null),
    onMutate: () => setDone(false),
    onSuccess: async () => {
      setDone(true);
      await queryClient.invalidateQueries({ queryKey: systemsKey });
    },
  });

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    save.mutate();
  }

  return (
    <form onSubmit={onSubmit} aria-label="Owner" className="mt-4 flex flex-wrap items-end gap-2">
      <div>
        <label htmlFor={ids.owner} className="block font-medium">
          Owner
        </label>
        <select
          id={ids.owner}
          value={owner}
          onChange={(e) => {
            setOwner(e.target.value);
            setDone(false);
          }}
          aria-describedby={ids.hint}
          className="mt-1 block min-h-11 rounded border border-slate-500 p-2"
        >
          <option value="">No owner</option>
          {choices.map((u) => (
            <option key={u.id} value={u.id}>
              {u.email}
              {u.disabledAt !== null ? ' (disabled, can’t own)' : u.role === 'auditor' ? ' (Auditor, can’t own)' : ''}
            </option>
          ))}
        </select>
      </div>
      <button
        type="submit"
        disabled={save.isPending || owner === (system.ownerUserId ?? '')}
        className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
      >
        Change owner
      </button>
      <p id={ids.hint} className="w-full text-sm text-slate-700">
        The owner removes revoked access after a campaign closes. Remediations already open keep their owner.
      </p>
      <div aria-live="polite" className="w-full">
        {done && <p role="status">Owner changed.</p>}
        {save.isError && (
          <p role="alert" className="text-red-800">
            {problemText(save.error)}
          </p>
        )}
      </div>
    </form>
  );
}

function SyncNow({ system }: { system: ConnectedSystem }) {
  const queryClient = useQueryClient();
  const [jobId, setJobId] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const job = useJob(jobId);
  const finished = isFinished(job.data);

  useEffect(() => {
    if (finished) {
      void queryClient.invalidateQueries({ queryKey: ['accounts', system.id] });
      void queryClient.invalidateQueries({ queryKey: ['sync-runs', system.id] });
      void queryClient.invalidateQueries({ queryKey: systemsKey });
    }
  }, [finished, queryClient, system.id]);

  async function onSync() {
    setProblem(null);
    setStarting(true);
    try {
      const { jobId: started } = await startSync(system.id);
      setJobId(started);
    } catch (error) {
      setProblem(problemText(error));
    } finally {
      setStarting(false);
    }
  }

  const running = jobId !== null && !finished && !job.isError;
  return (
    <div className="mt-4">
      <button
        type="button"
        onClick={() => void onSync()}
        disabled={starting || running}
        className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60"
      >
        Sync from GitHub now
      </button>
      <div aria-live="polite" className="mt-2">
        {running && <p role="status">Syncing… this page updates when it’s done.</p>}
        {job.data?.status === 'succeeded' && <p role="status">Sync finished. The run is listed below.</p>}
        {job.data?.status === 'failed' && (
          <p role="alert" className="text-red-800">
            The sync failed{job.data.lastError ? `: ${job.data.lastError}` : '.'}
          </p>
        )}
        {job.isError && (
          <p role="alert" className="text-red-800">
            Couldn’t check on the sync. Reload the page to see whether it finished.
          </p>
        )}
        {problem && (
          <p role="alert" className="text-red-800">
            {problem}
          </p>
        )}
      </div>
    </div>
  );
}

const statusLabel = { running: 'Running', succeeded: 'Succeeded', failed: 'Failed' } as const;

function SyncRuns({ systemId }: { systemId: string }) {
  const { data: runs, isPending, isError } = useQuery({ queryKey: ['sync-runs', systemId], queryFn: () => fetchSyncRuns(systemId) });
  return (
    <section className="mt-8" aria-labelledby="sync-runs">
      <h2 id="sync-runs" className="text-lg font-semibold">
        Sync runs
      </h2>
      <p className="text-sm text-slate-700">The last 50, newest first.</p>
      {isPending && <p role="status">Loading…</p>}
      {isError && <p role="alert">Couldn’t load the sync runs.</p>}
      {runs?.length === 0 && <p className="mt-2">No syncs yet. A campaign needs a successful sync from the last 7 days.</p>}
      {runs && runs.length > 0 && (
        <ul className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {runs.map((run) => (
            <li key={run.id} className="p-3">
              <p>
                <span className={run.status === 'failed' ? 'font-medium text-red-800' : 'font-medium'}>{statusLabel[run.status]}</span>
                {' · '}
                {formatTime(run.startedAt)}
                {' · '}
                {run.source === 'csv_upload' ? 'CSV upload' : run.source === 'github_fetch' ? 'GitHub' : run.source}
              </p>
              {countsText(run.counts) && <p className="text-sm text-slate-700">{countsText(run.counts)}</p>}
              {run.error && <p className="text-sm break-words text-red-800">{run.error}</p>}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
