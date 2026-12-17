import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent, type ReactNode } from 'react';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { changeUser, fetchUsers, inviteUser, roleLabel, usersKey, type InvitationLink, type User } from './api';

const roles = Object.keys(roleLabel) as User['role'][];

type Notice = { kind: 'done' | 'failed'; text: string };

export function UsersPage() {
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const { data: users, isPending, isError } = useQuery({ queryKey: usersKey, queryFn: fetchUsers });
  const [notice, setNotice] = useState<Notice | null>(null);

  const change = useMutation({
    mutationFn: ({ user, ...edit }: { user: User; role?: User['role']; disabled?: boolean }) => changeUser(user.id, edit),
    onMutate: () => setNotice(null),
    onSuccess: async (updated, { user, role, disabled }) => {
      setNotice({
        kind: 'done',
        text:
          role !== undefined
            ? `${user.email} is now ${roleLabel[updated.role]}.`
            : `${user.email} is ${disabled === true ? 'disabled. Their session ends within a minute' : 'enabled again'}.`,
      });
      await queryClient.invalidateQueries({ queryKey: usersKey });
    },
    onError: (error, { user }) => setNotice({ kind: 'failed', text: `${user.email}: ${problemText(error)}` }),
  });

  return (
    <>
      <h1 className="text-xl font-semibold">Users</h1>
      <p className="mt-1 text-sm text-slate-700">
        Who can sign in, and as what. A change reaches someone who is already signed in within a minute.
      </p>

      {isPending && (
        <p role="status" className="mt-4">
          Loading users…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load the users. Reload the page to try again.
        </p>
      )}
      {notice?.kind === 'done' && (
        <p role="status" className="mt-4">
          {notice.text}
        </p>
      )}
      {notice?.kind === 'failed' && (
        <p role="alert" className="mt-4 rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {notice.text}
        </p>
      )}
      {users && (
        <ul aria-label="Users" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {users.map((user) => (
            <UserRow
              key={user.id}
              user={user}
              isMe={user.id === me?.id}
              busy={change.isPending && change.variables.user.id === user.id}
              onChange={(edit) => change.mutate({ user, ...edit })}
            />
          ))}
        </ul>
      )}

      <InviteForm />
    </>
  );
}

function UserRow({
  user,
  isMe,
  busy,
  onChange,
}: {
  user: User;
  isMe: boolean;
  busy: boolean;
  onChange: (edit: { role?: User['role']; disabled?: boolean }) => void;
}) {
  const roleId = useId();
  const disabled = user.disabledAt !== null;
  return (
    <li className="flex flex-wrap items-center gap-x-4 gap-y-2 p-3">
      <div className="min-w-0 flex-1 basis-56">
        <p className="font-medium break-words">
          {user.email}
          {isMe && <span className="font-normal text-slate-700"> (you)</span>}
        </p>
        <p className="text-sm text-slate-700">
          {user.totpEnabled ? 'Authenticator app on' : 'No authenticator app'}
          {disabled && ` · Disabled ${formatTime(user.disabledAt)}`}
        </p>
      </div>
      <div className="flex items-center gap-2">
        <label htmlFor={roleId} className="text-sm">
          Role
        </label>
        <select
          id={roleId}
          value={user.role}
          // Your own role and account are changed by another admin, so one always stays able to sign in.
          disabled={isMe || busy}
          onChange={(e) => onChange({ role: e.target.value as User['role'] })}
          className="min-h-11 rounded border border-slate-500 p-2"
        >
          {roles.map((role) => (
            <option key={role} value={role}>
              {roleLabel[role]}
            </option>
          ))}
        </select>
      </div>
      <button
        type="button"
        disabled={isMe || busy}
        onClick={() => onChange({ disabled: !disabled })}
        aria-label={`${disabled ? 'Enable' : 'Disable'} ${user.email}`}
        className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
      >
        {disabled ? 'Enable' : 'Disable'}
      </button>
    </li>
  );
}

function InviteForm() {
  const ids = { heading: useId(), email: useId(), role: useId(), error: useId() };
  const [email, setEmail] = useState('');
  const [role, setRole] = useState<User['role']>('member');
  const [problem, setProblem] = useState<string | null>(null);
  const [issued, setIssued] = useState<(InvitationLink & { email: string }) | null>(null);

  const invite = useMutation({
    mutationFn: inviteUser,
    onMutate: () => {
      setProblem(null);
      setIssued(null);
    },
    // Nothing to refresh: the account only exists once the link is accepted.
    onSuccess: (link, sent) => {
      setIssued({ ...link, email: sent.email });
      setEmail('');
    },
    onError: (error) => setProblem(problemText(error)),
  });

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    const trimmed = email.trim();
    if (!/^[^\s@]+@[^\s@]+$/.test(trimmed) || trimmed.length > 320) {
      setProblem('Enter the email address they’ll sign in with.');
      return;
    }
    invite.mutate({ email: trimmed, role });
  }

  return (
    <form onSubmit={onSubmit} noValidate aria-labelledby={ids.heading} className="mt-8 max-w-lg space-y-4 rounded border border-slate-300 bg-white p-4">
      <h2 id={ids.heading} className="text-lg font-semibold">
        Invite someone
      </h2>
      <div>
        <label htmlFor={ids.email} className="block font-medium">
          Email
        </label>
        <input
          id={ids.email}
          type="email"
          autoComplete="off"
          value={email}
          onChange={(e) => setEmail(e.target.value)}
          aria-invalid={problem !== null}
          aria-describedby={problem !== null ? ids.error : undefined}
          className="mt-1 block w-full rounded border border-slate-500 p-2"
        />
      </div>
      <div>
        <label htmlFor={ids.role} className="block font-medium">
          Role
        </label>
        <select id={ids.role} value={role} onChange={(e) => setRole(e.target.value as User['role'])} className="mt-1 block w-full rounded border border-slate-500 p-2">
          {roles.map((r) => (
            <option key={r} value={r}>
              {roleLabel[r]}
            </option>
          ))}
        </select>
        <p className="mt-1 text-sm text-slate-700">Admins change everything, Auditors read everything and change nothing, Members review their team’s access.</p>
      </div>
      {problem && (
        <p id={ids.error} role="alert" className="text-red-800">
          {problem}
        </p>
      )}
      <button type="submit" disabled={invite.isPending} className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60">
        {invite.isPending ? 'Making the link…' : 'Make an invitation link'}
      </button>

      {issued && (
        <OneTimeLink key={issued.link} label="Invitation link" issued={issued}>
          Send this link to {issued.email}. It works once, until {formatTime(issued.expiresAt)}, and isn’t shown again: only its hash is kept.
        </OneTimeLink>
      )}
    </form>
  );
}

function OneTimeLink({ label, issued, children }: { label: string; issued: InvitationLink; children: ReactNode }) {
  const linkId = useId();
  const [copied, setCopied] = useState(false);

  async function copy() {
    try {
      await navigator.clipboard.writeText(issued.link);
      setCopied(true);
    } catch {
      // No clipboard permission: the link is in a field they can select and copy by hand.
      setCopied(false);
    }
  }

  return (
    <div role="status" className="space-y-2 rounded border border-green-700 bg-green-50 p-3">
      <p>{children}</p>
      <label htmlFor={linkId} className="block text-sm font-medium">
        {label}
      </label>
      <input id={linkId} readOnly value={issued.link} onFocus={(e) => e.target.select()} className="block w-full rounded border border-slate-500 p-2 font-mono text-sm" />
      <button type="button" onClick={() => void copy()} className="min-h-11 rounded border border-slate-500 px-3 hover:bg-white">
        {copied ? 'Copied' : 'Copy link'}
      </button>
    </div>
  );
}
