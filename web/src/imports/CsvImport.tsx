import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { problemText } from '../api/problem';
import { countsText } from '../format';
import { isFinished, useJob } from '../jobs/api';

interface CsvProblem {
  row: number;
  column: string | null;
  reason: string;
}

export interface ImportOutcome {
  status: 'applied' | 'rejected' | 'needs_confirm';
  problems: CsvProblem[];
  warnings: CsvProblem[];
  counts: Record<string, number>;
  moreProblems: boolean;
  message: string | null;
}

/** The server's limit (SR8). Checked here too, so a big file isn't sent only to be refused. */
export const maxBytes = 5 * 1024 * 1024;

function where(p: CsvProblem): string {
  // Row 0 is the file as a whole: a missing column, an empty file.
  const row = p.row > 0 ? `Row ${String(p.row)}` : 'File';
  return p.column ? `${row}, ${p.column}` : row;
}

function ProblemList({ label, problems }: { label: string; problems: CsvProblem[] }) {
  return (
    <ul aria-label={label} className="mt-2 list-disc space-y-1 pl-5 text-sm">
      {problems.map((p, i) => (
        // The same row can have the same problem twice in different columns; the index keeps keys unique.
        <li key={`${String(p.row)}-${p.column ?? ''}-${String(i)}`} className="break-words">
          {where(p)}: {p.reason}
        </li>
      ))}
    </ul>
  );
}

interface Props {
  /** For example /people/import or /systems/{id}/import. */
  path: string;
  title: string;
  hint: string;
  onApplied: () => void;
}

export function CsvImport({ path, title, hint, onApplied }: Props) {
  const ids = { file: useId(), heading: useId() };
  const [file, setFile] = useState<File | null>(null);
  const [inputKey, setInputKey] = useState(0);
  const [jobId, setJobId] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const job = useJob(jobId);
  const finished = isFinished(job.data);
  const outcome = job.data?.status === 'succeeded' ? (job.data.outcome as ImportOutcome | null) : null;
  const applied = outcome?.status === 'applied';

  const [appliedJob, setAppliedJob] = useState<string | null>(null);
  if (applied && jobId !== appliedJob) {
    setAppliedJob(jobId);
    setFile(null);
    setInputKey((k) => k + 1);
  }

  // Once per job: the parent's callback may be a new function on every render.
  const announcedJob = useRef<string | null>(null);
  useEffect(() => {
    if (applied && jobId !== announcedJob.current) {
      announcedJob.current = jobId;
      onApplied();
    }
  }, [applied, jobId, onApplied]);

  async function send(confirm: boolean) {
    setProblem(null);
    if (!file) {
      setProblem('Choose a CSV file first.');
      return;
    }
    if (file.size === 0) {
      setProblem('That file is empty.');
      return;
    }
    if (file.size > maxBytes) {
      setProblem('That file is over 5 MB. Split it and upload the parts.');
      return;
    }
    const form = new FormData();
    form.append('file', file);
    if (confirm) {
      form.append('confirm', 'true');
    }
    setSending(true);
    setJobId(null);
    try {
      const { jobId: started } = await api.upload<{ jobId: string }>(path, form);
      setJobId(started);
    } catch (error) {
      setProblem(problemText(error));
    } finally {
      setSending(false);
    }
  }

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    void send(false);
  }

  const working = sending || (jobId !== null && !finished && !job.isError);
  return (
    <section aria-labelledby={ids.heading} className="mt-6 max-w-2xl rounded border border-slate-300 bg-white p-4">
      <h2 id={ids.heading} className="text-lg font-semibold">
        {title}
      </h2>
      <p className="mt-1 text-sm text-slate-700">{hint}</p>
      <form onSubmit={onSubmit} className="mt-3 flex flex-wrap items-end gap-3">
        <div>
          <label htmlFor={ids.file} className="block font-medium">
            CSV file, up to 5 MB
          </label>
          <input
            key={inputKey}
            id={ids.file}
            type="file"
            accept=".csv,text/csv"
            onChange={(e) => {
              setFile(e.target.files?.[0] ?? null);
              setJobId(null);
              setProblem(null);
            }}
            className="mt-1 block max-w-full text-sm"
          />
        </div>
        <button type="submit" disabled={working} className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60">
          Upload
        </button>
      </form>

      <div aria-live="polite" className="mt-3">
        {working && <p role="status">Importing… this updates when it’s done.</p>}
        {problem && (
          <p role="alert" className="text-red-800">
            {problem}
          </p>
        )}
        {job.isError && (
          <p role="alert" className="text-red-800">
            Couldn’t check on the import. Reload the page to see whether it finished.
          </p>
        )}
        {job.data?.status === 'failed' && (
          <p role="alert" className="text-red-800">
            The import failed{job.data.lastError ? `: ${job.data.lastError}` : ''}. Nothing was changed.
          </p>
        )}
        {outcome?.status === 'applied' && (
          <div role="status">
            <p className="font-medium text-green-900">Imported. {countsText(outcome.counts)}.</p>
            {outcome.warnings.length > 0 && <ProblemList label="Warnings" problems={outcome.warnings} />}
          </div>
        )}
        {outcome?.status === 'rejected' && (
          <div role="alert">
            <p className="font-medium text-red-800">Nothing was imported. Fix these and upload the file again:</p>
            <ProblemList label="Problems" problems={outcome.problems} />
            {outcome.moreProblems && <p className="mt-1 text-sm">There are more problems than shown here.</p>}
          </div>
        )}
        {outcome?.status === 'needs_confirm' && (
          <div role="alert" className="rounded border border-amber-300 bg-amber-50 p-3">
            <p>{outcome.message ?? 'This file would remove a lot at once.'} Nothing was changed yet.</p>
            <div className="mt-2 flex flex-wrap gap-2">
              <button
                type="button"
                disabled={working}
                onClick={() => void send(true)}
                className="min-h-11 rounded border border-amber-800 px-3 font-medium text-amber-950"
              >
                Import anyway
              </button>
              <button
                type="button"
                onClick={() => {
                  setJobId(null);
                  setFile(null);
                  setInputKey((k) => k + 1);
                }}
                className="min-h-11 px-3 text-blue-800 underline"
              >
                Cancel
              </button>
            </div>
          </div>
        )}
      </div>
    </section>
  );
}
