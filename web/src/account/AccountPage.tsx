import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { useSearchParams } from 'react-router';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { linkOutcome } from '../auth/sso';
import { CompanyAccount } from './CompanyAccount';
import { RecoveryCodeList } from './RecoveryCodeList';
import { fetchRecoveryCodesLeft, makeRecoveryCodes, recoveryCodesKey } from './api';

const roleName = { admin: 'Admin', auditor: 'Auditor', member: 'Member' } as const;
const fewLeft = 3;

export function AccountPage() {
  const me = useMe().data;
  const [params] = useSearchParams();
  if (!me) {
    return null;
  }
  const outcome = linkOutcome[params.get('sso') ?? ''];
  // The address can say anything, so “linked” is only shown if it’s so.
  const linking = outcome?.ok === true && !me.ssoLinked ? undefined : outcome;
  return (
    <>
      <h1 className="mb-4 text-2xl font-semibold">Your account</h1>
      {linking && (
        <p
          role={linking.ok ? 'status' : 'alert'}
          className={`mb-4 max-w-md rounded border p-3 ${linking.ok ? 'border-green-700 bg-green-50 text-green-950' : 'border-red-300 bg-red-50 text-red-900'}`}
        >
          {linking.text}
        </p>
      )}
      <p>
        Signed in as <strong className="break-all">{me.email}</strong>, {roleName[me.role]}.
      </p>
      <CompanyAccount me={me} />
      <h2 className="mb-2 mt-8 text-xl font-semibold">Recovery codes</h2>
      {me.totpEnabled ? (
        <RecoveryCodes />
      ) : (
        <p>
          You sign in without an authenticator app, so you don’t need any. To add an authenticator app, ask an Admin for an authenticator reset link.
        </p>
      )}
    </>
  );
}

function RecoveryCodes() {
  const ids = { code: useId(), error: useId() };
  const queryClient = useQueryClient();
  const left = useQuery({ queryKey: recoveryCodesKey, queryFn: fetchRecoveryCodesLeft });
  const [code, setCode] = useState('');
  const [invalid, setInvalid] = useState(false);
  const make = useMutation({
    mutationFn: makeRecoveryCodes,
    // Never cached: once this page is left, the codes are gone from the browser too.
    gcTime: 0,
    onSuccess: ({ recoveryCodes }) => {
      setCode('');
      queryClient.setQueryData(recoveryCodesKey, { left: recoveryCodes.length });
    },
  });

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    const digits = code.replace(/\s/g, '');
    if (!/^\d{6}$/.test(digits)) {
      make.reset();
      setInvalid(true);
      return;
    }
    setInvalid(false);
    make.mutate(digits);
  }

  const error = invalid ? 'Enter the 6 digits your authenticator app shows.' : make.isError ? problemText(make.error) : null;

  return (
    <div className="max-w-md space-y-4">
      {left.isPending && <p role="status">Loading…</p>}
      {left.isError && (
        <p role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {problemText(left.error)}
        </p>
      )}
      {left.isSuccess && <p>{leftText(left.data.left)}</p>}
      {make.isSuccess && (
        <div role="status">
          <RecoveryCodeList codes={make.data.recoveryCodes} />
        </div>
      )}
      <form onSubmit={onSubmit} noValidate className="space-y-3">
        <p>New codes replace the old ones. If your app still shows the code you signed in with, wait for the next one.</p>
        <div>
          <label htmlFor={ids.code} className="block font-medium">
            6-digit code from your authenticator app
          </label>
          <input
            id={ids.code}
            inputMode="numeric"
            autoComplete="one-time-code"
            value={code}
            onChange={(e) => setCode(e.target.value)}
            aria-invalid={error !== null}
            aria-describedby={error === null ? undefined : ids.error}
            className="mt-1 block w-full rounded border border-slate-500 px-3 py-2 text-base"
          />
        </div>
        {error !== null && (
          <p id={ids.error} role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
            {error}
          </p>
        )}
        <button
          type="submit"
          disabled={make.isPending}
          className="min-h-11 rounded bg-blue-800 px-4 py-2 font-medium text-white hover:bg-blue-900 disabled:opacity-60"
        >
          {make.isPending ? 'Making new codes…' : 'Make new codes'}
        </button>
      </form>
    </div>
  );
}

function leftText(left: number): string {
  if (left === 0) {
    return 'You have no recovery codes. If you lose your phone, you’ll need an Admin to reset your sign-in.';
  }
  const count = left === 1 ? 'You have 1 recovery code left.' : `You have ${String(left)} recovery codes left.`;
  return left <= fewLeft ? `${count} Make new ones soon.` : count;
}
