import { useId, useState, type FormEvent } from 'react';

export type PersonChoice = { employeeId: string } | { noPerson: true };

/** Says who a login or an account belongs to, by employee ID, or that it's nobody in the HR data. */
export function PersonForm({
  label,
  hint,
  noneLabel,
  onChoose,
  onCancel,
}: {
  label: string;
  hint: string;
  noneLabel: string;
  onChoose: (choice: PersonChoice) => void;
  onCancel: () => void;
}) {
  const ids = { employee: useId(), hint: useId(), error: useId() };
  const [employeeId, setEmployeeId] = useState('');
  const [missing, setMissing] = useState(false);

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    const trimmed = employeeId.trim();
    if (trimmed === '') {
      setMissing(true);
      return;
    }
    onChoose({ employeeId: trimmed });
  }

  return (
    <form onSubmit={onSubmit} aria-label={label} className="basis-full rounded border border-slate-300 bg-slate-50 p-3">
      <label htmlFor={ids.employee} className="block font-medium">
        Employee ID
      </label>
      <p id={ids.hint} className="text-sm text-slate-700">
        {hint}
      </p>
      <input
        id={ids.employee}
        value={employeeId}
        autoComplete="off"
        onChange={(e) => setEmployeeId(e.target.value)}
        aria-invalid={missing}
        aria-describedby={missing ? `${ids.hint} ${ids.error}` : ids.hint}
        className="mt-1 block w-full max-w-xs rounded border border-slate-500 bg-white p-2"
      />
      {missing && (
        <p id={ids.error} role="alert" className="mt-1 text-red-800">
          Enter their employee ID, or choose “{noneLabel}”.
        </p>
      )}
      <div className="mt-2 flex flex-wrap gap-2">
        <button type="submit" className="min-h-11 rounded bg-blue-800 px-3 font-medium text-white">
          Link
        </button>
        <button type="button" onClick={() => onChoose({ noPerson: true })} className="min-h-11 rounded border border-slate-500 px-3 hover:bg-white">
          {noneLabel}
        </button>
        <button type="button" onClick={onCancel} className="min-h-11 px-3 text-blue-800 underline">
          Cancel
        </button>
      </div>
    </form>
  );
}
