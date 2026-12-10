import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { Link, useNavigate } from 'react-router';
import { ApiError } from '../api/client';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { canChange } from '../shell/RequireRole';
import { fetchSystems, systemsKey, type ConnectedSystem } from '../systems/api';
import { campaignsKey, createCampaign, fetchCampaigns, progressText, statusLabel } from './api';

export function CampaignsPage() {
  const { data: me } = useMe();
  const { data: campaigns, isPending, isError } = useQuery({ queryKey: campaignsKey, queryFn: fetchCampaigns });

  return (
    <>
      <h1 className="text-xl font-semibold">Campaigns</h1>
      {isPending && (
        <p role="status" className="mt-4">
          Loading campaigns…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load the campaigns. Reload the page to try again.
        </p>
      )}
      {campaigns?.length === 0 && <p className="mt-4">No campaigns yet.</p>}
      {campaigns && campaigns.length > 0 && (
        <ul aria-label="Campaigns" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {campaigns.map((c) => (
            <li key={c.id} className="flex flex-wrap items-baseline gap-x-4 gap-y-1 p-3">
              <Link to={`/campaigns/${c.id}`} className="min-w-0 font-medium break-words text-blue-800 underline">
                {c.name}
              </Link>
              <span className="rounded bg-slate-200 px-2 text-sm">{statusLabel[c.status]}</span>
              <span className="text-sm whitespace-nowrap text-slate-700">due {c.dueOn}</span>
              <span className="text-sm text-slate-700 sm:ml-auto">{progressText(c)}</span>
            </li>
          ))}
        </ul>
      )}
      {canChange(me) && <NewCampaignForm />}
    </>
  );
}

/** Today in the browser's time zone as YYYY-MM-DD, for the date input's lower bound. */
function today(): string {
  const now = new Date();
  return `${String(now.getFullYear())}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
}

function StaleSystems({ names, systems }: { names: string[]; systems: ConnectedSystem[] }) {
  return (
    <div role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
      <p>These systems have no successful sync in the last 7 days. Sync them, then create the campaign:</p>
      <ul className="mt-1 list-disc pl-5">
        {names.map((name) => {
          const system = systems.find((s) => s.name === name);
          return (
            <li key={name}>
              {system ? (
                <Link to={`/systems/${system.id}`} className="underline">
                  {name}
                </Link>
              ) : (
                name
              )}
            </li>
          );
        })}
      </ul>
    </div>
  );
}

function NewCampaignForm() {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const ids = { heading: useId(), name: useId(), due: useId(), error: useId() };
  const { data: systems = [] } = useQuery({ queryKey: systemsKey, queryFn: fetchSystems });
  const [name, setName] = useState('');
  const [dueOn, setDueOn] = useState('');
  const [chosen, setChosen] = useState<Set<string>>(new Set());
  const [problem, setProblem] = useState<string | null>(null);
  const [stale, setStale] = useState<string[]>([]);

  const create = useMutation({
    mutationFn: createCampaign,
    onSuccess: async ({ campaignId }) => {
      await queryClient.invalidateQueries({ queryKey: campaignsKey });
      await navigate(`/campaigns/${campaignId}`);
    },
    onError: (error) => {
      const names = error instanceof ApiError && Array.isArray(error.problem.staleSystems) ? (error.problem.staleSystems as string[]) : [];
      setStale(names);
      setProblem(names.length > 0 ? null : problemText(error));
    },
  });

  function toggle(id: string) {
    setChosen((s) => {
      const next = new Set(s);
      if (!next.delete(id)) {
        next.add(id);
      }
      return next;
    });
  }

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    setStale([]);
    const trimmed = name.trim();
    if (trimmed.length === 0 || trimmed.length > 200) {
      setProblem('Give the campaign a name of up to 200 characters.');
      return;
    }
    if (chosen.size === 0) {
      setProblem('Choose at least one system.');
      return;
    }
    if (!/^\d{4}-\d{2}-\d{2}$/.test(dueOn) || dueOn <= today()) {
      setProblem('Choose a due date after today.');
      return;
    }
    setProblem(null);
    create.mutate({ name: trimmed, systemIds: [...chosen], dueOn });
  }

  return (
    <form onSubmit={onSubmit} noValidate aria-labelledby={ids.heading} className="mt-8 max-w-lg space-y-4 rounded border border-slate-300 bg-white p-4">
      <h2 id={ids.heading} className="text-lg font-semibold">
        New campaign
      </h2>
      <p className="text-sm text-slate-700">
        It starts as a draft while the grants are copied into it. Check the items, then activate it so reviewers can decide.
      </p>
      <div>
        <label htmlFor={ids.name} className="block font-medium">
          Name
        </label>
        <input
          id={ids.name}
          value={name}
          maxLength={200}
          onChange={(e) => setName(e.target.value)}
          className="mt-1 block w-full rounded border border-slate-500 p-2"
        />
      </div>
      <fieldset>
        <legend className="font-medium">Systems</legend>
        {systems.length === 0 && <p className="text-sm">Add a system first.</p>}
        {systems.map((s) => (
          <label key={s.id} className="flex min-h-11 items-center gap-2">
            <input type="checkbox" checked={chosen.has(s.id)} onChange={() => toggle(s.id)} className="size-5" />
            <span className="break-words">{s.name}</span>
          </label>
        ))}
      </fieldset>
      <div>
        <label htmlFor={ids.due} className="block font-medium">
          Due on
        </label>
        <input
          id={ids.due}
          type="date"
          value={dueOn}
          min={today()}
          onChange={(e) => setDueOn(e.target.value)}
          className="mt-1 block rounded border border-slate-500 p-2"
        />
      </div>
      {problem && (
        <p id={ids.error} role="alert" className="text-red-800">
          {problem}
        </p>
      )}
      {stale.length > 0 && <StaleSystems names={stale} systems={systems} />}
      <button type="submit" disabled={create.isPending} className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60">
        Create draft
      </button>
    </form>
  );
}
