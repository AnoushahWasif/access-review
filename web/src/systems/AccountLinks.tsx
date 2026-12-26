import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState } from 'react';
import { problemText } from '../api/problem';
import { PersonForm, type PersonChoice } from '../people/PersonForm';
import { accountPageSize, fetchAccounts, linkAccount, type Account } from './api';

export function AccountLinks({ systemId }: { systemId: string }) {
  const queryClient = useQueryClient();
  const showId = useId();
  const [undecided, setUndecided] = useState(true);
  const [page, setPage] = useState(1);
  const [notice, setNotice] = useState<{ failed: boolean; text: string } | null>(null);
  const { data, isPending, isError } = useQuery({
    queryKey: ['accounts', systemId, undecided, page],
    queryFn: () => fetchAccounts(systemId, undecided, page),
  });
  const pages = Math.max(1, Math.ceil((data?.total ?? 0) / accountPageSize));

  const link = useMutation({
    mutationFn: ({ account, choice }: { account: Account; choice: PersonChoice }) => linkAccount(account.id, choice),
    onMutate: () => setNotice(null),
    onSuccess: async (account) => {
      setNotice({
        failed: false,
        text: account.person
          ? `${account.login} is now linked to ${account.person.name} (${account.person.employeeId}).`
          : `${account.login} is marked as nobody’s own account.`,
      });
      // The last one on a later page leaves that page empty.
      if (undecided && page > 1 && data?.items.length === 1) {
        setPage(page - 1);
      }
      await queryClient.invalidateQueries({ queryKey: ['accounts', systemId] });
    },
    onError: (error, { account }) => setNotice({ failed: true, text: `${account.login}: ${problemText(error)}` }),
  });

  return (
    <section className="mt-8" aria-labelledby="accounts">
      <h2 id="accounts" className="text-lg font-semibold">
        Accounts and people
      </h2>
      <p className="text-sm text-slate-700">
        A linked account goes to that person’s manager to review. Changes apply to campaigns you create from now on.
      </p>
      <label htmlFor={showId} className="mt-2 block text-sm font-medium">
        Show
      </label>
      <select
        id={showId}
        value={undecided ? 'undecided' : 'all'}
        onChange={(e) => {
          setUndecided(e.target.value === 'undecided');
          setPage(1);
        }}
        className="mt-1 min-h-11 rounded border border-slate-500 p-2"
      >
        <option value="undecided">Not linked yet</option>
        <option value="all">All accounts</option>
      </select>

      <div aria-live="polite">
        {notice && (
          <p role={notice.failed ? 'alert' : 'status'} className={notice.failed ? 'mt-2 text-red-800' : 'mt-2'}>
            {notice.text}
          </p>
        )}
      </div>
      {isPending && <p className="mt-2">Loading accounts…</p>}
      {isError && (
        <p role="alert" className="mt-2">
          Couldn’t load the accounts.
        </p>
      )}
      {data?.total === 0 && <p className="mt-2">{undecided ? 'Nothing left to link.' : 'No accounts yet.'}</p>}
      {data && data.items.length > 0 && (
        <>
          {data.items.some((a) => a.suggestion) && (
            <p className="mt-2 text-sm text-slate-700">Suggestions only compare names. People choose their own logins, so check before you link.</p>
          )}
          <ul aria-label="Accounts" className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
            {data.items.map((account) => (
              <AccountRow
                key={account.id}
                account={account}
                busy={link.isPending && link.variables.account.id === account.id}
                onChoose={(choice) => link.mutate({ account, choice })}
              />
            ))}
          </ul>
        </>
      )}
      {pages > 1 && (
        <nav aria-label="Account pages" className="mt-4 flex items-center gap-3">
          <button type="button" disabled={page <= 1} onClick={() => setPage(page - 1)} className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50">
            Previous
          </button>
          <span>
            Page {page} of {pages}
          </span>
          <button type="button" disabled={page >= pages} onClick={() => setPage(page + 1)} className="min-h-11 rounded border border-slate-500 px-3 disabled:opacity-50">
            Next
          </button>
        </nav>
      )}
    </section>
  );
}

function AccountRow({ account, busy, onChoose }: { account: Account; busy: boolean; onChoose: (choice: PersonChoice) => void }) {
  const [choosing, setChoosing] = useState(false);
  const { person, suggestion } = account;
  return (
    <li className="flex flex-wrap items-center gap-2 p-3">
      <div className="min-w-0 flex-1 basis-60">
        <p className="font-medium break-all">{account.login}</p>
        {account.email && <p className="text-sm break-all text-slate-700">{account.email}</p>}
        <p className="text-sm break-words text-slate-700">
          {person
            ? `${person.name} (${person.employeeId})${left(person.status)}, ${account.linkSource === 'manual' ? 'linked by an Admin' : 'matched by email'}`
            : account.linkSource === 'manual'
              ? 'Nobody’s own account (checked)'
              : suggestion
                ? `Could be ${suggestion.name} (${suggestion.employeeId}), ${suggestion.email}${left(suggestion.status)}`
                : 'No match in the HR data'}
        </p>
      </div>
      {suggestion && !choosing && (
        <button
          type="button"
          disabled={busy}
          onClick={() => onChoose({ employeeId: suggestion.employeeId })}
          aria-label={`Link ${account.login} to ${suggestion.name}`}
          className="min-h-11 rounded bg-blue-800 px-3 font-medium text-white disabled:opacity-60"
        >
          Link
        </button>
      )}
      {!choosing && (
        <button
          type="button"
          disabled={busy}
          onClick={() => setChoosing(true)}
          aria-label={`Choose the person for ${account.login}`}
          className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
        >
          Choose
        </button>
      )}
      {choosing && (
        <PersonForm
          label={`Person for ${account.login}`}
          hint="As on the People page. For a bot or a shared account, choose “No person”."
          noneLabel="No person"
          onCancel={() => setChoosing(false)}
          onChoose={(choice) => {
            setChoosing(false);
            onChoose(choice);
          }}
        />
      )}
    </li>
  );
}

const left = (status: string) => (status === 'left' ? ', has left' : '');
