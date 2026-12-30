import { useMutation, useQuery } from '@tanstack/react-query';
import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { Link, useLocation, useNavigate } from 'react-router';
import { RecoveryCodeList } from '../account/RecoveryCodeList';
import { ApiError } from '../api/client';
import { problemText } from '../api/problem';
import { leaveFor } from '../auth/leave';
import { joinOutcome, startSsoJoin, useCompanySignIn } from '../auth/sso';
import { QrCode } from './QrCode';
import { acceptInvitation, groupedSecret, previewInvitation, tokenFromHash, type InvitationPreview } from './api';

const inputClass = 'mt-1 block w-full rounded border border-slate-500 px-3 py-2 text-base';
const buttonClass = 'min-h-11 w-full rounded bg-blue-800 px-4 py-2 font-medium text-white hover:bg-blue-900 disabled:opacity-60';
const minLength = 12;
const maxLength = 128;

const roleText = { admin: 'an Admin', auditor: 'an Auditor', member: 'a Member' } as const;

export function AcceptPage() {
  const location = useLocation();
  const navigate = useNavigate();
  // Read from the fragment, then dropped from the address bar so it isn't kept in history or bookmarks.
  const outcome = joinOutcome[new URLSearchParams(location.search).get('sso') ?? ''];
  const [link, setLink] = useState(() => ({ token: tokenFromHash(location.hash), visit: 0 }));
  // Opening a link again in this tab changes only the fragment, so the page doesn't reload, and React
  // Router may or may not see it. Each one starts a fresh check, even of the same token. Location keys
  // can't tell them apart (a fragment-only navigation reports the same "default" key), so compare
  // with the fragment the page opened with, until that has been cleared from the address bar.
  const openedWith = useRef<string | null>(location.hash);
  const takenFromEvent = useRef<string | null>(null);
  useEffect(() => {
    if (location.hash === '') {
      openedWith.current = null;
      return;
    }
    const token = tokenFromHash(location.hash);
    if (token !== null && location.hash !== openedWith.current && location.hash !== takenFromEvent.current) {
      setLink((current) => ({ token, visit: current.visit + 1 }));
    }
    takenFromEvent.current = null;
    void navigate({ pathname: location.pathname, search: location.search }, { replace: true });
  }, [location, navigate]);
  useEffect(() => {
    function onHashChange() {
      const token = tokenFromHash(window.location.hash);
      if (token !== null) {
        takenFromEvent.current = window.location.hash;
        setLink((current) => ({ token, visit: current.visit + 1 }));
        window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search);
      }
    }
    window.addEventListener('hashchange', onHashChange);
    return () => window.removeEventListener('hashchange', onHashChange);
  }, []);

  return (
    <main id="main" className="mx-auto mt-16 max-w-md px-4 pb-16">
      <h1 className="mb-6 text-2xl font-semibold">Set up your account</h1>
      {link.token === null && outcome !== undefined ? (
        <p role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {outcome}
        </p>
      ) : link.token === null ? (
        <p>This page needs the link from your invitation. Open the link you were sent, or ask an admin for a new one.</p>
      ) : (
        <AcceptFlow key={link.visit} token={link.token} visit={link.visit} />
      )}
    </main>
  );
}

function AcceptFlow({ token, visit }: { token: string; visit: number }) {
  const preview = useQuery({
    queryKey: ['invitation-preview', token, visit],
    queryFn: () => previewInvitation(token),
    // Every preview makes a new authenticator secret; refetching would swap the QR code mid-scan.
    staleTime: Infinity,
    gcTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const [done, setDone] = useState<{ recoveryCodes: string[] } | null>(null);

  if (done !== null) {
    const reset = preview.data?.reset === true;
    return (
      <div role="status">
        <p>{reset ? preview.data?.setsPassword ? 'Your password and authenticator app are set up.' : 'Your new authenticator app is set up.' : 'Your account is ready.'}</p>
        {done.recoveryCodes.length > 0 && (
          <div className="mt-4">
            <RecoveryCodeList codes={done.recoveryCodes} />
          </div>
        )}
        <Link to="/sign-in" className="mt-4 inline-block font-medium text-blue-800 underline">
          {reset && preview.data?.setsPassword !== true ? 'Sign in with your new code' : 'Sign in'}
        </Link>
      </div>
    );
  }
  if (preview.isPending) {
    return <p role="status">Checking your link…</p>;
  }
  if (preview.isError) {
    return (
      <p role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
        {problemText(preview.error)}
      </p>
    );
  }
  return (
    <AcceptForm
      token={token}
      preview={preview.data}
      onNewCode={() => void preview.refetch()}
      refreshing={preview.isFetching}
      onDone={(recoveryCodes) => setDone({ recoveryCodes })}
    />
  );
}

interface FormProps {
  token: string;
  preview: InvitationPreview;
  onNewCode: () => void;
  refreshing: boolean;
  onDone: (recoveryCodes: string[]) => void;
}

function AcceptForm({ token, preview, onNewCode, refreshing, onDone }: FormProps) {
  const ids = { password: useId(), confirm: useId(), code: useId(), error: useId(), hint: useId() };
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [wantsTotp, setWantsTotp] = useState(false);
  const [code, setCode] = useState('');
  const [problem, setProblem] = useState<{ text: string; field: 'password' | 'confirm' | 'code' | null } | null>(null);
  const [unusable, setUnusable] = useState<string | null>(null);
  const { reset, setsPassword } = preview;
  const company = useCompanySignIn();
  const join = useMutation({ mutationFn: startSsoJoin, gcTime: 0, onSuccess: (url) => leaveFor(url) });
  const totp = reset || preview.totpRequired || wantsTotp;

  const accept = useMutation({
    mutationFn: acceptInvitation,
    onSuccess: (accepted) => onDone(accepted.recoveryCodes ?? []),
    onError: (error) => {
      if (error instanceof ApiError && error.status === 404) {
        setUnusable(problemText(error));
        return;
      }
      const fields = error instanceof ApiError ? Object.keys(error.problem.errors ?? {}) : [];
      setProblem({
        text: problemText(error),
        field: fields.includes('code') ? 'code' : fields.some((f) => f.toLowerCase().startsWith('password')) ? 'password' : null,
      });
    },
  });

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    // The current password is whatever it is; its length rules only apply when choosing one.
    if (!setsPassword && (password === '' || password.length > maxLength)) {
      setProblem({ text: 'Enter your current password.', field: 'password' });
      return;
    }
    if (setsPassword && (password.length < minLength || password.length > maxLength)) {
      setProblem({ text: `Choose a password of ${String(minLength)} to ${String(maxLength)} characters.`, field: 'password' });
      return;
    }
    if (setsPassword && password !== confirm) {
      setProblem({ text: 'The two passwords don’t match.', field: 'confirm' });
      return;
    }
    const digits = code.replace(/\s/g, '');
    if (totp && !/^\d{6}$/.test(digits)) {
      setProblem({ text: 'Enter the 6 digits your authenticator app shows.', field: 'code' });
      return;
    }
    setProblem(null);
    accept.mutate(totp ? { token, password, enrolment: preview.enrolment, code: digits } : { token, password });
  }

  function newCode() {
    setCode('');
    setProblem(null);
    onNewCode();
  }

  if (unusable !== null) {
    return (
      <p role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
        {unusable}
      </p>
    );
  }

  const describedBy = (field: 'password' | 'confirm' | 'code', extra?: string) =>
    [problem?.field === field ? ids.error : null, extra].filter(Boolean).join(' ') || undefined;

  return (
    <form onSubmit={onSubmit} noValidate className="space-y-5">
      {!setsPassword ? (
        <p>
          An admin reset the authenticator app for <strong className="break-all">{preview.email}</strong>. Your old app and recovery codes no
          longer work. Enter your current password and set up a new app.
        </p>
      ) : reset ? (
        <p>
          An admin sent you this link to set a password and an authenticator app for <strong className="break-all">{preview.email}</strong>.
          While your company account is linked, you still sign in with that.
        </p>
      ) : (
        <p>
          You’ve been invited as {roleText[preview.role]}. Your sign-in is <strong className="break-all">{preview.email}</strong>.
        </p>
      )}
      {company !== null && !reset && !preview.totpRequired && (
        <div className="space-y-3 border-b border-slate-300 pb-5">
          <button type="button" onClick={() => join.mutate(token)} disabled={join.isPending || join.isSuccess || accept.isPending} className={buttonClass}>
            Join with {company}
          </button>
          {join.isError && (
            <p role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
              {problemText(join.error)}
            </p>
          )}
          <p>Then you don’t need a password here. Or choose one below.</p>
        </div>
      )}
      {/* For password managers, so they save or fill the password under the right email. */}
      <input type="email" name="username" autoComplete="username" value={preview.email} readOnly hidden />
      <div>
        <label htmlFor={ids.password} className="block font-medium">
          {!setsPassword ? 'Current password' : 'Password'}
        </label>
        <input
          id={ids.password}
          type="password"
          autoComplete={!setsPassword ? 'current-password' : 'new-password'}
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          aria-invalid={problem?.field === 'password'}
          aria-describedby={describedBy('password', !setsPassword ? undefined : ids.hint)}
          className={inputClass}
        />
        {setsPassword && (
          <p id={ids.hint} className="mt-1 text-sm text-slate-700">
            At least {minLength} characters. A few unrelated words work well.
          </p>
        )}
      </div>
      {setsPassword && (
        <div>
          <label htmlFor={ids.confirm} className="block font-medium">
            Password again
          </label>
          <input
            id={ids.confirm}
            type="password"
            autoComplete="new-password"
            value={confirm}
            onChange={(e) => setConfirm(e.target.value)}
            aria-invalid={problem?.field === 'confirm'}
            aria-describedby={describedBy('confirm')}
            className={inputClass}
          />
        </div>
      )}

      {reset ? null : preview.totpRequired ? (
        <p>Admins sign in with a code from an authenticator app as well as a password. Set it up now: the account isn’t created without it.</p>
      ) : (
        <label className="flex min-h-11 items-center gap-2">
          <input type="checkbox" checked={wantsTotp} onChange={(e) => setWantsTotp(e.target.checked)} className="size-5" />
          Also use an authenticator app to sign in (optional)
        </label>
      )}

      {totp && (
        <fieldset className="space-y-3 rounded border border-slate-300 p-4">
          <legend className="px-1 font-medium">Authenticator app</legend>
          <p>Scan this code with your authenticator app.</p>
          <QrCode text={preview.totpUri} label="QR code to add this account to an authenticator app" />
          <p className="text-sm">
            Can’t scan it? Enter this key instead: <code className="break-all font-mono">{groupedSecret(preview.totpSecret)}</code>
          </p>
          <div>
            <label htmlFor={ids.code} className="block font-medium">
              6-digit code from the app
            </label>
            <input
              id={ids.code}
              inputMode="numeric"
              autoComplete="one-time-code"
              value={code}
              onChange={(e) => setCode(e.target.value)}
              aria-invalid={problem?.field === 'code'}
              aria-describedby={describedBy('code')}
              className={inputClass}
            />
          </div>
          {problem?.field === 'code' && (
            <button type="button" onClick={newCode} disabled={refreshing} className="text-blue-800 underline">
              {refreshing ? 'Getting a new code…' : 'Show a new QR code'}
            </button>
          )}
        </fieldset>
      )}

      {problem && (
        <p id={ids.error} role="alert" className="rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {problem.text}
        </p>
      )}
      <button type="submit" disabled={accept.isPending || refreshing} className={buttonClass}>
        {reset ? (accept.isPending ? 'Saving…' : setsPassword ? 'Save' : 'Save the new app') : accept.isPending ? 'Creating your account…' : 'Create account'}
      </button>
    </form>
  );
}
