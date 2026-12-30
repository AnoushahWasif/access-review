import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState, type FormEvent } from 'react';
import { problemText } from '../api/problem';
import { approvalsKey, isHeld, type Held } from '../approvals/api';
import { HeldNote } from '../approvals/HeldNote';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { PersonForm, type PersonChoice } from '../people/PersonForm';
import {
  changeUser,
  fetchInvitations,
  fetchUsers,
  invitationsKey,
  inviteUser,
  resetAuthenticator,
  revokeInvitation,
  roleLabel,
  setPerson,
  unlinkCompanyAccount,
  usersKey,
  type InvitationLink,
  type PendingInvitation,
  type User,
} from './api';
import { OneTimeLink } from './OneTimeLink';

const roles = Object.keys(roleLabel) as User['role'][];

type Notice = { kind: 'done' | 'failed'; text: string };

export function UsersPage() {
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const { data: users, isPending, isError } = useQuery({ queryKey: usersKey, queryFn: fetchUsers });
  const [notice, setNotice] = useState<Notice | null>(null);
  const [held, setHeld] = useState<Held | null>(null);

  const change = useMutation({
    mutationFn: ({ user, ...edit }: { user: User; role?: User['role']; disabled?: boolean }) => changeUser(user.id, edit),
    onMutate: () => {
      setNotice(null);
      setHeld(null);
    },
    onSuccess: async (updated, { user, role, disabled }) => {
      if (isHeld(updated)) {
        setHeld(updated);
        await queryClient.invalidateQueries({ queryKey: approvalsKey });
        return;
      }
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

  const [resetIssued, setResetIssued] = useState<(InvitationLink & { user: User }) | null>(null);
  const reset = useMutation({
    mutationFn: (user: User) => resetAuthenticator(user.id),
    onMutate: () => {
      setNotice(null);
      setResetIssued(null);
    },
    onSuccess: async (link, user) => {
      setResetIssued({ ...link, user });
      await queryClient.invalidateQueries({ queryKey: usersKey });
      await queryClient.invalidateQueries({ queryKey: invitationsKey });
    },
    onError: (error, user) => setNotice({ kind: 'failed', text: `${user.email}: ${problemText(error)}` }),
  });

  const unlink = useMutation({
    mutationFn: (user: User) => unlinkCompanyAccount(user.id),
    onMutate: () => {
      setNotice(null);
      setResetIssued(null);
    },
    onSuccess: async ({ user, setupLink }) => {
      setNotice({
        kind: 'done',
        text: `${user.email}’s company account is unlinked. ${setupLink ? 'They have no password, so they can’t sign in until they set one.' : 'They sign in with their password again, and can link a new one.'}`,
      });
      if (setupLink) {
        setResetIssued({ ...setupLink, user });
        await queryClient.invalidateQueries({ queryKey: invitationsKey });
      }
      await queryClient.invalidateQueries({ queryKey: usersKey });
    },
    onError: (error, user) => setNotice({ kind: 'failed', text: `${user.email}: ${problemText(error)}` }),
  });

  const person = useMutation({
    mutationFn: ({ user, choice }: { user: User; choice: PersonChoice }) => setPerson(user.id, choice),
    onMutate: () => setNotice(null),
    onSuccess: async ({ user, ownItems }) => {
      const linked = user.person
        ? `${user.email} is now linked to ${user.person.name} (${user.person.employeeId}).`
        : `${user.email} is marked as having no HR record.`;
      const own = `${String(ownItems)} open ${ownItems === 1 ? 'review is' : 'reviews are'} about their own access: reassign ${ownItems === 1 ? 'it' : 'them'} on the campaign’s page.`;
      setNotice({ kind: 'done', text: ownItems > 0 ? `${linked} ${own}` : linked });
      await queryClient.invalidateQueries({ queryKey: usersKey });
      await queryClient.invalidateQueries({ queryKey: ['campaign'] });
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
      {held && <HeldNote held={held} />}
      {resetIssued && !resetIssued.user.hasPassword && (
        <div className="mt-4">
          <OneTimeLink key={resetIssued.link} label="Set-up link" issued={resetIssued}>
            Send {resetIssued.user.email} this link to set a password and an authenticator app. It works once, until{' '}
            {formatTime(resetIssued.expiresAt)}, and isn’t shown again. Whoever opens it can set the password, so send it to them only.
          </OneTimeLink>
        </div>
      )}
      {resetIssued?.user.hasPassword && (
        <div className="mt-4">
          <OneTimeLink key={resetIssued.link} label="Authenticator reset link" issued={resetIssued}>
            {resetIssued.user.email}’s authenticator app and recovery codes no longer work, and they’ve been signed out. Send them this link: it
            works once, until {formatTime(resetIssued.expiresAt)}, and isn’t shown again. They’ll need their current password to use it.{' '}
            {resetIssued.user.role === 'admin'
              ? 'Until then they can’t sign in.'
              : `Until then they can sign in with just their ${resetIssued.user.ssoLinked ? 'company account' : 'password'}.`}
          </OneTimeLink>
        </div>
      )}
      {users && (
        <ul aria-label="Users" className="mt-4 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {users.map((user) => (
            <UserRow
              key={user.id}
              user={user}
              isMe={user.id === me?.id}
              busy={(change.isPending && change.variables.user.id === user.id) || (reset.isPending && reset.variables.id === user.id) || (person.isPending && person.variables.user.id === user.id) || (unlink.isPending && unlink.variables.id === user.id)}
              onChange={(edit) => change.mutate({ user, ...edit })}
              onReset={() => reset.mutate(user)}
              onUnlink={() => unlink.mutate(user)}
              onPerson={(choice) => person.mutate({ user, choice })}
            />
          ))}
        </ul>
      )}

      <PendingInvitations />

      <InviteForm />
    </>
  );
}

function UserRow({
  user,
  isMe,
  busy,
  onChange,
  onReset,
  onUnlink,
  onPerson,
}: {
  user: User;
  isMe: boolean;
  busy: boolean;
  onChange: (edit: { role?: User['role']; disabled?: boolean }) => void;
  onReset: () => void;
  onUnlink: () => void;
  onPerson: (choice: PersonChoice) => void;
}) {
  const roleId = useId();
  const disabled = user.disabledAt !== null;
  const [confirming, setConfirming] = useState(false);
  const [settingPerson, setSettingPerson] = useState(false);
  // A disabled account can't use a reset link, and one with a password but no app has nothing to reset.
  const canReset = (user.totpEnabled || !user.hasPassword) && !disabled;
  return (
    <li className="flex flex-wrap items-center gap-x-4 gap-y-2 p-3">
      <div className="min-w-0 flex-1 basis-56">
        <p className="font-medium break-words">
          {user.email}
          {isMe && <span className="font-normal text-slate-700"> (you)</span>}
        </p>
        <p className="text-sm text-slate-700">
          {user.totpEnabled ? 'Authenticator app on' : 'No authenticator app'}
          {user.ssoLinked && ' · Signs in with a company account'}
          {!user.hasPassword && ' · No password'}
          {disabled && ` · Disabled ${formatTime(user.disabledAt)}`}
        </p>
        <p className="text-sm text-slate-700">
          {user.person
            ? `HR record: ${user.person.name} (${user.person.employeeId})`
            : user.noPerson
              ? 'No HR record (checked)'
              : 'Not linked to an HR record yet'}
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
      {user.ssoLinked && (
        <button
          type="button"
          disabled={isMe || busy}
          onClick={onUnlink}
          aria-label={`Unlink the company account of ${user.email}`}
          className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
        >
          Unlink company account
        </button>
      )}
      {!settingPerson && (
        <button
          type="button"
          // Another admin says who you are, so you can't hide which access is yours.
          disabled={isMe || busy}
          onClick={() => setSettingPerson(true)}
          aria-label={`Set the HR record for ${user.email}`}
          className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
        >
          HR record
        </button>
      )}
      {settingPerson && (
        <PersonForm
          label={`HR record for ${user.email}`}
          hint="As on the People page. This is how the app keeps someone from reviewing their own access."
          noneLabel="No HR record"
          onCancel={() => setSettingPerson(false)}
          onChoose={(choice) => {
            setSettingPerson(false);
            onPerson(choice);
          }}
        />
      )}
      {canReset && !confirming && (
        <button
          type="button"
          disabled={isMe || busy}
          onClick={() => setConfirming(true)}
          aria-label={user.hasPassword ? `Reset authenticator for ${user.email}` : `Set-up link for ${user.email}`}
          className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
        >
          {user.hasPassword ? 'Reset authenticator' : 'Set-up link'}
        </button>
      )}
      {canReset && confirming && (
        <div role="group" aria-label={user.hasPassword ? `Confirm authenticator reset for ${user.email}` : `Confirm a set-up link for ${user.email}`} className="basis-full rounded border border-amber-600 bg-amber-50 p-3">
          <p>
            {user.hasPassword
              ? 'Their app and recovery codes stop working now, and they’re signed out everywhere. You get a link to send them so they can set up a new app.'
              : 'They’re signed out everywhere now. You get a link to send them so they can set a password and an authenticator app, which an Admin needs.'}
          </p>
          <div className="mt-2 flex gap-2">
            <button
              type="button"
              disabled={busy}
              onClick={() => {
                setConfirming(false);
                onReset();
              }}
              className="min-h-11 rounded bg-blue-800 px-3 font-medium text-white disabled:opacity-60"
            >
              {user.hasPassword ? 'Reset now' : 'Make the link'}
            </button>
            <button type="button" onClick={() => setConfirming(false)} className="min-h-11 rounded border border-slate-500 px-3 hover:bg-white">
              Cancel
            </button>
          </div>
        </div>
      )}
    </li>
  );
}

function PendingInvitations() {
  const headingId = useId();
  const queryClient = useQueryClient();
  const { data: invitations, isPending, isError } = useQuery({ queryKey: invitationsKey, queryFn: fetchInvitations });
  const [notice, setNotice] = useState<Notice | null>(null);
  const [confirming, setConfirming] = useState<string | null>(null);

  const revoke = useMutation({
    mutationFn: (invitation: PendingInvitation) => revokeInvitation(invitation.id),
    onMutate: () => setNotice(null),
    onSuccess: (_, invitation) =>
      setNotice({ kind: 'done', text: `The ${invitation.reset ? 'authenticator reset link' : 'invitation'} for ${invitation.email} no longer works.` }),
    onError: (error, invitation) => setNotice({ kind: 'failed', text: `${invitation.email}: ${problemText(error)}` }),
    // Either way the list may be out of date: a 404 means the link was used or expired meanwhile.
    onSettled: () => queryClient.invalidateQueries({ queryKey: invitationsKey }),
  });

  return (
    <section aria-labelledby={headingId} className="mt-8">
      <h2 id={headingId} className="text-lg font-semibold">
        Pending invitations
      </h2>
      <p className="mt-1 text-sm text-slate-700">
        Links sent but not used yet. Revoke one sent to the wrong address or with the wrong role: it stops working at once.
      </p>
      {isPending && <p className="mt-2">Loading invitations…</p>}
      {isError && (
        <p role="alert" className="mt-2">
          Couldn’t load the pending invitations. Reload the page to try again.
        </p>
      )}
      {notice?.kind === 'done' && (
        <p role="status" className="mt-2">
          {notice.text}
        </p>
      )}
      {notice?.kind === 'failed' && (
        <p role="alert" className="mt-2 rounded border border-red-300 bg-red-50 p-3 text-red-900">
          {notice.text}
        </p>
      )}
      {invitations?.length === 0 && <p className="mt-2">No links are waiting to be used.</p>}
      {invitations && invitations.length > 0 && (
        <ul aria-label="Pending invitations" className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {invitations.map((invitation) => {
            const busy = revoke.isPending && revoke.variables.id === invitation.id;
            return (
              <li key={invitation.id} className="flex flex-wrap items-center gap-x-4 gap-y-2 p-3">
                <div className="min-w-0 flex-1 basis-56">
                  <p className="font-medium break-words">{invitation.email}</p>
                  <p className="text-sm text-slate-700">
                    {invitation.reset ? 'Authenticator reset' : `Invited as ${roleLabel[invitation.role]}`}
                    {invitation.createdByEmail && ` by ${invitation.createdByEmail}`} · works until {formatTime(invitation.expiresAt)}
                  </p>
                </div>
                {confirming !== invitation.id ? (
                  <button
                    type="button"
                    disabled={busy}
                    onClick={() => setConfirming(invitation.id)}
                    aria-label={`Revoke the link for ${invitation.email}`}
                    className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
                  >
                    Revoke
                  </button>
                ) : (
                  <div role="group" aria-label={`Confirm revoking the link for ${invitation.email}`} className="basis-full rounded border border-amber-600 bg-amber-50 p-3">
                    <p>The link stops working now. To let them in later, send a new invitation.</p>
                    <div className="mt-2 flex gap-2">
                      <button
                        type="button"
                        onClick={() => {
                          setConfirming(null);
                          revoke.mutate(invitation);
                        }}
                        className="min-h-11 rounded bg-blue-800 px-3 font-medium text-white"
                      >
                        Revoke now
                      </button>
                      <button type="button" onClick={() => setConfirming(null)} className="min-h-11 rounded border border-slate-500 px-3 hover:bg-white">
                        Cancel
                      </button>
                    </div>
                  </div>
                )}
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}

function InviteForm() {
  const ids = { heading: useId(), email: useId(), role: useId(), error: useId() };
  const [email, setEmail] = useState('');
  const [role, setRole] = useState<User['role']>('member');
  const [problem, setProblem] = useState<string | null>(null);
  const [issued, setIssued] = useState<(InvitationLink & { email: string }) | null>(null);
  const [held, setHeld] = useState<Held | null>(null);

  const queryClient = useQueryClient();
  const invite = useMutation({
    mutationFn: inviteUser,
    onMutate: () => {
      setProblem(null);
      setIssued(null);
      setHeld(null);
    },
    // The account only exists once the link is accepted; until then it's a pending invitation.
    onSuccess: async (link, sent) => {
      setEmail('');
      if (isHeld(link)) {
        setHeld(link);
        await queryClient.invalidateQueries({ queryKey: approvalsKey });
        return;
      }
      setIssued({ ...link, email: sent.email });
      await queryClient.invalidateQueries({ queryKey: invitationsKey });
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

      {held && <HeldNote held={held} />}
      {issued && (
        <OneTimeLink key={issued.link} label="Invitation link" issued={issued}>
          Send this link to {issued.email}. It works once, until {formatTime(issued.expiresAt)}, and isn’t shown again: only its hash is kept.
        </OneTimeLink>
      )}
    </form>
  );
}
