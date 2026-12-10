import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { Link } from 'react-router';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { canChange } from '../shell/RequireRole';
import { fetchUsers, usersKey } from '../users/api';
import { createSystem, fetchSystems, kindLabel, systemsKey, type NewSystem } from './api';

export function SystemsPage() {
  const { data: me } = useMe();
  const { data: systems, isPending, isError } = useQuery({ queryKey: systemsKey, queryFn: fetchSystems });

  return (
    <>
      <h1 className="text-xl font-semibold">Systems</h1>
      <p className="mt-1 text-sm text-slate-700">The places access is granted. A campaign reviews the grants of the systems it includes.</p>

      {isPending && (
        <p role="status" className="mt-4">
          Loading systems…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load the systems. Reload the page to try again.
        </p>
      )}
      {systems?.length === 0 && <p className="mt-4">No systems yet.{canChange(me) && ' Add the first one below.'}</p>}
      {systems && systems.length > 0 && (
        <ul aria-label="Systems" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {systems.map((system) => (
            <li key={system.id} className="flex flex-wrap items-baseline gap-x-4 gap-y-1 p-3">
              <Link to={`/systems/${system.id}`} className="min-w-0 font-medium break-words text-blue-800 underline">
                {system.name}
              </Link>
              <span className="text-sm text-slate-700">{kindLabel[system.kind]}</span>
              <span className="text-sm text-slate-700 sm:ml-auto">
                {system.lastSyncAt ? `Last synced ${formatTime(system.lastSyncAt)}` : 'Never synced'}
              </span>
            </li>
          ))}
        </ul>
      )}

      {canChange(me) && <AddSystemForm />}
    </>
  );
}

function AddSystemForm() {
  const queryClient = useQueryClient();
  const ids = { name: useId(), installation: useId(), owner: useId(), error: useId() };
  const [name, setName] = useState('');
  const [kind, setKind] = useState<'csv' | 'github'>('csv');
  const [installation, setInstallation] = useState('');
  const [owner, setOwner] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [badField, setBadField] = useState<'name' | 'installation' | null>(null);
  const [added, setAdded] = useState<string | null>(null);
  const { data: users } = useQuery({ queryKey: usersKey, queryFn: fetchUsers });
  const owners = (users ?? []).filter((u) => u.disabledAt === null && u.role !== 'auditor');

  const create = useMutation({
    mutationFn: createSystem,
    onSuccess: async (system) => {
      setAdded(system.name);
      setName('');
      setInstallation('');
      await queryClient.invalidateQueries({ queryKey: systemsKey });
    },
    onError: (error) => setProblem(problemText(error)),
  });

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    setAdded(null);
    const trimmed = name.trim();
    if (trimmed.length === 0 || trimmed.length > 100) {
      setBadField('name');
      setProblem('Give the system a name of up to 100 characters.');
      return;
    }
    let system: NewSystem = { name: trimmed, kind: 'csv', ownerUserId: owner || null };
    if (kind === 'github') {
      // Digits only: Number("1e3") and Number("0x1f") would pass otherwise.
      const id = /^\d{1,15}$/.test(installation.trim()) ? Number(installation.trim()) : 0;
      if (id <= 0) {
        setBadField('installation');
        setProblem('The installation ID is the number at the end of the GitHub App’s installation page address.');
        return;
      }
      system = { ...system, kind: 'github', installationId: id };
    }
    setBadField(null);
    setProblem(null);
    create.mutate(system);
  }

  return (
    <form onSubmit={onSubmit} noValidate className="mt-8 max-w-lg space-y-4 rounded border border-slate-300 bg-white p-4" aria-labelledby={`${ids.name}-heading`}>
      <h2 id={`${ids.name}-heading`} className="text-lg font-semibold">
        Add a system
      </h2>
      <div>
        <label htmlFor={ids.name} className="block font-medium">
          Name
        </label>
        <input
          id={ids.name}
          value={name}
          maxLength={100}
          onChange={(e) => setName(e.target.value)}
          aria-invalid={badField === 'name'}
          aria-describedby={badField === 'name' ? ids.error : undefined}
          className="mt-1 block w-full rounded border border-slate-500 p-2"
        />
      </div>
      <fieldset>
        <legend className="font-medium">How grants come in</legend>
        <label className="mt-1 flex min-h-11 items-center gap-2">
          <input type="radio" name="kind" checked={kind === 'csv'} onChange={() => setKind('csv')} className="size-5" />
          CSV upload
        </label>
        <label className="flex min-h-11 items-center gap-2">
          <input type="radio" name="kind" checked={kind === 'github'} onChange={() => setKind('github')} className="size-5" />
          GitHub organisation, through the GitHub App
        </label>
      </fieldset>
      {kind === 'github' && (
        <div>
          <label htmlFor={ids.installation} className="block font-medium">
            Installation ID
          </label>
          <input
            id={ids.installation}
            inputMode="numeric"
            value={installation}
            onChange={(e) => setInstallation(e.target.value)}
            aria-invalid={badField === 'installation'}
            aria-describedby={badField === 'installation' ? ids.error : undefined}
            className="mt-1 block w-full rounded border border-slate-500 p-2"
          />
        </div>
      )}
      <div>
        <label htmlFor={ids.owner} className="block font-medium">
          Owner
        </label>
        <select id={ids.owner} value={owner} onChange={(e) => setOwner(e.target.value)} className="mt-1 block w-full rounded border border-slate-500 p-2">
          <option value="">No owner yet</option>
          {owners.map((u) => (
            <option key={u.id} value={u.id}>
              {u.email}
            </option>
          ))}
        </select>
        <p className="mt-1 text-sm text-slate-700">The owner removes revoked access after a campaign closes.</p>
      </div>
      {problem && (
        <p id={ids.error} role="alert" className="text-red-800">
          {problem}
        </p>
      )}
      {added && <p role="status">Added {added}.</p>}
      <button type="submit" disabled={create.isPending} className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60">
        Add system
      </button>
    </form>
  );
}
