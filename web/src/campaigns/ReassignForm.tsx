import { useQuery } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { problemText } from '../api/problem';
import { fetchUsers, usersKey } from '../users/api';

/** Asks who takes over from a reviewer, and why. What moves is up to the caller. */
export function ReassignForm({
  from,
  action,
  label,
  onSubmit: move,
  onCancel,
}: {
  from: string;
  action: string;
  label?: string;
  onSubmit: (to: string, reason: string) => Promise<void>;
  onCancel: () => void;
}) {
  const ids = { to: useId(), reason: useId() };
  const [to, setTo] = useState('');
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const { data: users } = useQuery({ queryKey: usersKey, queryFn: fetchUsers });
  // Auditors can't decide anything, and disabled users can't sign in.
  const candidates = (users ?? []).filter((u) => u.disabledAt === null && u.role !== 'auditor' && u.id !== from);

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
      await move(to, reason.trim());
    } catch (error) {
      setProblem(problemText(error));
    } finally {
      setBusy(false);
    }
  }

  return (
    <form aria-label={label} onSubmit={(e) => void onSubmit(e)} className="mt-2 space-y-2 border-t border-slate-200 pt-2">
      <div>
        <label htmlFor={ids.to} className="block text-sm font-medium">
          New reviewer
        </label>
        <select id={ids.to} value={to} onChange={(e) => setTo(e.target.value)} className="mt-1 block w-full min-h-11 rounded border border-slate-500 p-2">
          <option value="">Choose…</option>
          {candidates.map((u) => (
            // The server refuses them: nothing could tell which access is their own.
            <option key={u.id} value={u.id} disabled={!u.noPerson && u.person === null}>
              {u.email}
              {!u.noPerson && u.person === null && ' (no HR record set)'}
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
          {action}
        </button>
        <button type="button" onClick={onCancel} className="min-h-11 px-3 text-blue-800 underline">
          Cancel
        </button>
      </div>
    </form>
  );
}
