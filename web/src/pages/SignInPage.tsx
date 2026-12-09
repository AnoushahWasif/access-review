import { useQueryClient } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import { useNavigate, useSearchParams } from 'react-router';
import { ApiError, setCsrfToken } from '../api/client';
import { fetchMe, meKey, safeNext, signIn, submitTotp } from '../auth/session';

function messageFor(error: unknown): string {
  if (error instanceof ApiError) {
    if (error.status === 429) {
      return 'Too many attempts from here. Wait a minute and try again.';
    }
    const fieldErrors = Object.values(error.problem.errors ?? {}).flat();
    return fieldErrors[0] ?? error.message;
  }
  return "Couldn't reach the server. Check your connection and try again.";
}

const inputClass = 'mt-1 block w-full rounded border border-slate-500 px-3 py-2 text-base';
const buttonClass = 'w-full rounded bg-blue-800 px-4 py-2 font-medium text-white hover:bg-blue-900 disabled:opacity-60';

export function SignInPage() {
  const [step, setStep] = useState<'password' | 'totp'>('password');
  const [useRecovery, setUseRecovery] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const queryClient = useQueryClient();

  async function finish() {
    // A new session: the token fetched before signing in no longer validates.
    setCsrfToken(null);
    // Fetched before moving on: the cached answer still says "signed out", and the next page
    // would act on it and send us straight back here.
    await queryClient.fetchQuery({ queryKey: meKey, queryFn: fetchMe, staleTime: 0 });
    await navigate(safeNext(params.get('next')), { replace: true });
  }

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setError(null);
    try {
      await action();
    } catch (e) {
      setError(messageFor(e));
    } finally {
      setBusy(false);
    }
  }

  function onPassword(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    void run(async () => {
      const status = await signIn(String(form.get('email')), String(form.get('password')));
      if (status === 'totp_required') {
        setStep('totp');
      } else {
        await finish();
      }
    });
  }

  function onTotp(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const value = String(new FormData(event.currentTarget).get('code'));
    void run(async () => {
      await submitTotp(useRecovery ? { recoveryCode: value } : { code: value });
      await finish();
    });
  }

  return (
    <main id="main" className="mx-auto mt-16 max-w-sm px-4">
      <h1 className="mb-6 text-2xl font-semibold">Sign in to Access review</h1>
      {error && (
        <p role="alert" className="mb-4 rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {error}
        </p>
      )}
      {step === 'password' ? (
        <form onSubmit={onPassword} className="space-y-4">
          <label className="block">
            Email
            <input name="email" type="email" autoComplete="username" required className={inputClass} />
          </label>
          <label className="block">
            Password
            <input name="password" type="password" autoComplete="current-password" required className={inputClass} />
          </label>
          <button type="submit" disabled={busy} className={buttonClass}>
            {busy ? 'Signing in…' : 'Sign in'}
          </button>
        </form>
      ) : (
        <form onSubmit={onTotp} className="space-y-4">
          <label className="block">
            {useRecovery ? 'Recovery code' : '6-digit code from your authenticator app'}
            <input
              key={useRecovery ? 'recovery' : 'code'}
              name="code"
              autoComplete="one-time-code"
              inputMode={useRecovery ? 'text' : 'numeric'}
              required
              // eslint-disable-next-line jsx-a11y/no-autofocus -- the only field on this step, reached by submitting the one before
              autoFocus
              className={inputClass}
            />
          </label>
          <button type="submit" disabled={busy} className={buttonClass}>
            {busy ? 'Checking…' : 'Continue'}
          </button>
          <button type="button" className="text-blue-800 underline" onClick={() => setUseRecovery(!useRecovery)}>
            {useRecovery ? 'Use the authenticator code instead' : 'Use a recovery code instead'}
          </button>
        </form>
      )}
    </main>
  );
}
