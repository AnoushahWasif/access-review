import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState } from 'react';
import { Link } from 'react-router';
import { problemText } from '../api/problem';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { canChange } from '../shell/RequireRole';
import { roleLabel, type InvitationLink } from '../users/api';
import { OneTimeLink } from '../users/OneTimeLink';
import { approvalsKey, approve, fetchApprovals, reject, type Approval } from './api';

const statusLabel = { pending: 'Waiting', approved: 'Approved', rejected: 'Rejected', withdrawn: 'Withdrawn', expired: 'Expired' } as const;

/** What would happen, as a sentence the approver can agree or disagree with. */
export function requestText(r: Approval): string {
  const items = `${String(r.items ?? 0)} open ${r.items === 1 ? 'item' : 'items'}`;
  const who = r.email ?? 'an unknown user';
  switch (r.kind) {
    case 'campaign_close':
      return `Close “${r.campaignName ?? ''}” with ${items}`;
    case 'item_reassign':
      return `Move ${r.item ? `${r.item.personName ?? r.item.accountLogin}’s ${r.item.entitlementName} on ${r.item.systemName}` : 'an item'} from ${r.fromEmail ?? 'an unknown user'} to ${r.toEmail ?? 'an unknown user'}`;
    case 'reviewer_reassign':
      return `Move all open items from ${r.fromEmail ?? 'an unknown user'} to ${r.toEmail ?? 'an unknown user'} (${items} when asked)`;
    case 'user_invite':
      return `Invite ${who} as ${r.role ? roleLabel[r.role] : 'a user'}`;
    case 'user_change': {
      const role = r.role ?? r.fromRole;
      const as = role ? roleLabel[role] : 'a user';
      return r.disabled === false ? `Enable ${who} as ${as}` : `Change ${who} from ${r.fromRole ? roleLabel[r.fromRole] : 'their role'} to ${as}`;
    }
  }
}

export function ApprovalsPage() {
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const { data, isPending, isError } = useQuery({ queryKey: approvalsKey, queryFn: fetchApprovals });
  const [notice, setNotice] = useState<{ failed: boolean; text: string } | null>(null);
  const [issued, setIssued] = useState<(InvitationLink & { email: string }) | null>(null);

  const settle = useMutation({
    mutationFn: async ({ request, yes }: { request: Approval; yes: boolean }) => (yes ? approve(request.id) : reject(request.id)),
    onMutate: () => {
      setNotice(null);
      setIssued(null);
    },
    onSuccess: (result, { request }) => {
      setNotice({ failed: false, text: `${statusLabel[result.status]}: ${requestText(request)}.` });
      if ('invitation' in result && result.invitation) {
        setIssued({ ...result.invitation, email: request.email ?? '' });
      }
    },
    onError: (error, { request }) => setNotice({ failed: true, text: `${requestText(request)}: ${problemText(error)}` }),
    // An approval can change campaigns, items, users and invitations, and a refusal means something already did.
    onSettled: () => queryClient.invalidateQueries({ predicate: (query) => query.queryKey[0] !== 'me' }),
  });

  const waiting = data?.requests.filter((r) => r.status === 'pending') ?? [];
  const settled = data?.requests.filter((r) => r.status !== 'pending') ?? [];

  return (
    <>
      <h1 className="text-xl font-semibold">Approvals</h1>
      <p className="mt-1 max-w-3xl text-sm text-slate-700">
        {data?.required === false
          ? 'This server doesn’t ask for a second Admin. Whoever runs it can turn that on with App__RequireApproval.'
          : 'Closing a campaign early, moving items to another reviewer, and making someone an Admin or Auditor need a second Admin. A request runs out after 7 days.'}
      </p>
      {isPending && (
        <p role="status" className="mt-4">
          Loading approvals…
        </p>
      )}
      {isError && (
        <p role="alert" className="mt-4">
          Couldn’t load the approvals. Reload the page to try again.
        </p>
      )}
      {notice && (
        <p role={notice.failed ? 'alert' : 'status'} className={`mt-4 break-words ${notice.failed ? 'rounded border border-red-300 bg-red-50 p-3 text-red-900' : ''}`}>
          {notice.text}
        </p>
      )}
      {issued && (
        <div className="mt-4">
          <OneTimeLink key={issued.link} label="Invitation link" issued={issued}>
            Send this link to {issued.email} yourself, not through whoever asked for it. It works once, until {formatTime(issued.expiresAt)}, and isn’t shown again.
          </OneTimeLink>
        </div>
      )}
      {data && (
        <section aria-labelledby="waiting" className="mt-6">
          <h2 id="waiting" className="text-lg font-semibold">
            Waiting
          </h2>
          {waiting.length === 0 && <p className="mt-2">Nothing is waiting.</p>}
          {waiting.length > 0 && (
            <ul aria-label="Waiting" className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
              {waiting.map((r) => (
                <li key={r.id} className="p-3">
                  <Request request={r} />
                  <p className="text-sm text-slate-700">Runs out {formatTime(r.expiresAt)}</p>
                  {canChange(me) && (
                    <Buttons mine={r.requestedBy === me?.id} about={requestText(r)} busy={settle.isPending} onSettle={(yes) => settle.mutate({ request: r, yes })} />
                  )}
                </li>
              ))}
            </ul>
          )}
        </section>
      )}
      {settled.length > 0 && (
        <section aria-labelledby="settled" className="mt-8">
          <h2 id="settled" className="text-lg font-semibold">
            Settled
          </h2>
          <ul aria-label="Settled" className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
            {settled.map((r) => (
              <li key={r.id} className="p-3">
                <Request request={r} />
                <p className="text-sm break-words text-slate-700">
                  {statusLabel[r.status]}
                  {r.decidedAt ? ` by ${r.decidedByEmail ?? 'an unknown user'}, ${formatTime(r.decidedAt)}` : ` ${formatTime(r.expiresAt)}`}
                </p>
              </li>
            ))}
          </ul>
        </section>
      )}
    </>
  );
}

function Request({ request: r }: { request: Approval }) {
  return (
    <>
      <p className="font-medium break-words">{requestText(r)}</p>
      {r.reason && <p className="break-words whitespace-pre-wrap">Reason: {r.reason}</p>}
      <p className="text-sm break-words text-slate-700">
        Asked by {r.requestedByEmail ?? 'an unknown user'}, {formatTime(r.requestedAt)}
        {r.campaignId && (
          <>
            {' '}
            ·{' '}
            <Link to={`/campaigns/${r.campaignId}`} className="text-blue-800 underline">
              {r.campaignName ?? 'Campaign'}
            </Link>
          </>
        )}
      </p>
    </>
  );
}

function Buttons({ mine, about, busy, onSettle }: { mine: boolean; about: string; busy: boolean; onSettle: (yes: boolean) => void }) {
  return (
    <div className="mt-2 flex flex-wrap items-center gap-2">
      {!mine && (
        <button
          type="button"
          disabled={busy}
          onClick={() => onSettle(true)}
          aria-label={`Approve: ${about}`}
          className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60"
        >
          Approve
        </button>
      )}
      <button
        type="button"
        disabled={busy}
        onClick={() => onSettle(false)}
        aria-label={`${mine ? 'Withdraw' : 'Reject'}: ${about}`}
        className="min-h-11 rounded border border-slate-500 px-3 hover:bg-slate-50 disabled:opacity-60"
      >
        {mine ? 'Withdraw' : 'Reject'}
      </button>
      {mine && <span className="text-sm text-slate-700">Another Admin has to approve what you asked for.</span>}
    </div>
  );
}
