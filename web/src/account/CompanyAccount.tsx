import { useMutation } from '@tanstack/react-query';
import { useId, type FormEvent } from 'react';
import { problemText } from '../api/problem';
import { leaveFor } from '../auth/leave';
import type { CurrentUser } from '../auth/session';
import { startSsoLink, useCompanySignIn } from '../auth/sso';

const inputClass = 'mt-1 block w-full rounded border border-slate-500 px-3 py-2 text-base';

/** Linking the company account, or saying that it is linked. Nothing at all where company sign-in is off. */
export function CompanyAccount({ me }: { me: CurrentUser }) {
  const errorId = useId();
  const name = useCompanySignIn();
  const link = useMutation({ mutationFn: startSsoLink, gcTime: 0, onSuccess: (url) => leaveFor(url) });
  if (name === null) {
    return null;
  }

  function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const password = String(form.get('password'));
    link.mutate(me.totpEnabled ? { password, code: String(form.get('code')) } : { password });
  }

  return (
    <>
      <h2 className="mb-2 mt-8 text-xl font-semibold">Company account</h2>
      {me.ssoLinked ? (
        <p>You sign in with {name}. If your company account changes, ask an Admin to unlink this one.</p>
      ) : (
        <form onSubmit={onSubmit} className="max-w-md space-y-3">
          <p>
            Link your {name} account to sign in with it. Your password then stops working for signing in
            {me.totpEnabled && ', and you’ll still be asked for a code from your authenticator app'}.
          </p>
          <label className="block font-medium">
            Your current password
            <input name="password" type="password" autoComplete="current-password" required aria-describedby={link.isError ? errorId : undefined} className={inputClass} />
          </label>
          {me.totpEnabled && (
            <label className="block font-medium">
              Code from your authenticator app
              <input name="code" inputMode="numeric" autoComplete="one-time-code" required aria-describedby={link.isError ? errorId : undefined} className={inputClass} />
            </label>
          )}
          {link.isError && (
            <p id={errorId} role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
              {problemText(link.error)}
            </p>
          )}
          <button
            type="submit"
            disabled={link.isPending || link.isSuccess}
            className="min-h-11 rounded bg-blue-800 px-4 py-2 font-medium text-white hover:bg-blue-900 disabled:opacity-60"
          >
            Link {name}
          </button>
        </form>
      )}
    </>
  );
}
