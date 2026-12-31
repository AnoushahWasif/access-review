import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useId, useState } from 'react';
import { Link, useParams } from 'react-router';
import { ApiError } from '../api/client';
import { problemText } from '../api/problem';
import { approvalsKey, isHeld, type Held } from '../approvals/api';
import { HeldNote } from '../approvals/HeldNote';
import { useMe } from '../auth/session';
import { formatTime } from '../format';
import { canChange } from '../shell/RequireRole';
import {
  activateCampaign,
  campaignKey,
  campaignsKey,
  closeCampaign,
  evidenceUrl,
  fetchCampaign,
  progressText,
  reassignAll,
  statusLabel,
  type CampaignDetail,
  type ReviewerProgress,
} from './api';
import { CampaignItems } from './CampaignItems';
import { ReassignForm } from './ReassignForm';

export const snapshotPollMs = 2000;

export function CampaignPage() {
  const { id = '' } = useParams();
  const { data: me } = useMe();
  // Kept here: once closed, the page reloads and the close panel is gone.
  const [closedNote, setClosedNote] = useState<string | null>(null);
  const [closeHeld, setCloseHeld] = useState<Held | null>(null);
  const { data, isPending, error } = useQuery({
    queryKey: campaignKey(id),
    queryFn: () => fetchCampaign(id),
    // The snapshot runs in the worker; check again until it's done.
    refetchInterval: (query) => (query.state.data?.campaign.snapshotStatus === 'pending' ? snapshotPollMs : false),
  });

  if (isPending) {
    return <p role="status">Loading…</p>;
  }
  if (error instanceof ApiError && error.status === 404) {
    return (
      <>
        <h1 className="text-xl font-semibold">Campaign not found</h1>
        <p className="mt-2">
          <Link to="/campaigns" className="text-blue-800 underline">
            Back to campaigns
          </Link>
        </p>
      </>
    );
  }
  if (!data) {
    return <p role="alert">Couldn’t load the campaign. Reload the page to try again.</p>;
  }

  const { campaign } = data;
  return (
    <>
      <p className="text-sm">
        <Link to="/campaigns" className="text-blue-800 underline">
          Campaigns
        </Link>
      </p>
      <h1 className="mt-1 text-xl font-semibold break-words">{campaign.name}</h1>
      <p className="mt-1 text-sm text-slate-700">
        <span className="rounded bg-slate-200 px-2 text-slate-900">{statusLabel[campaign.status]}</span> · due <span className="whitespace-nowrap">{campaign.dueOn}</span> · {progressText(campaign)}
      </p>
      <Snapshot detail={data} />
      {campaign.status !== 'closed' && <UnknownReviewers detail={data} myEmail={me?.email} canFix={canChange(me)} />}
      {canChange(me) && campaign.status === 'draft' && <Activate detail={data} />}
      {canChange(me) && campaign.status === 'active' && <Close detail={data} onClosed={setClosedNote} onHeld={setCloseHeld} />}
      {closeHeld && campaign.status === 'active' && <HeldNote held={closeHeld} />}
      {closedNote && (
        <p role="status" className="mt-4">
          {closedNote}
        </p>
      )}
      {campaign.status === 'closed' && (
        <p className="mt-4">
          Closed {formatTime(campaign.closedAt)}.{' '}
          <a href={evidenceUrl(campaign.id)} download className="text-blue-800 underline">
            Download the evidence (ZIP)
          </a>
          <span className="block text-sm text-slate-700">Each download is recorded in the audit log.</span>
        </p>
      )}
      <p className="mt-4 text-sm">
        <Link to={`/audit?targetType=campaign&targetId=${campaign.id}`} className="text-blue-800 underline">
          Audit events for this campaign
        </Link>
      </p>
      <Progress detail={data} canMove={canChange(me) && campaign.status !== 'closed'} />
      {campaign.snapshotStatus === 'ready' && <CampaignItems detail={data} />}
    </>
  );
}

function Snapshot({ detail }: { detail: CampaignDetail }) {
  const { campaign, snapshotProblems } = detail;
  return (
    <div aria-live="polite" className="mt-4">
      {campaign.snapshotStatus === 'pending' && <p role="status">Copying the grants into this campaign… this page updates when it’s done.</p>}
      {campaign.snapshotStatus === 'failed' && (
        <p role="alert" className="text-red-800">
          The snapshot failed, so this campaign can’t be used. Create a new one.
        </p>
      )}
      {campaign.snapshotStatus === 'ready' && campaign.snapshotAt && (
        <p className="text-sm text-slate-700">Grants as of {formatTime(campaign.snapshotAt)}.</p>
      )}
      {snapshotProblems.length > 0 && (
        <div className="mt-2 rounded border border-amber-300 bg-amber-50 p-3">
          <p className="font-medium">Snapshot problems</p>
          <ul className="mt-1 list-disc pl-5 text-sm">
            {snapshotProblems.map((p) => (
              <li key={p} className="break-words">
                {p}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

const unknownReviewers = (detail: CampaignDetail) => detail.reviewers.filter((r) => !r.personKnown);

function UnknownReviewers({ detail, myEmail, canFix }: { detail: CampaignDetail; myEmail?: string; canFix: boolean }) {
  const unknown = unknownReviewers(detail);
  if (unknown.length === 0) {
    return null;
  }
  const includesMe = canFix && unknown.some((r) => r.email === myEmail);
  return (
    <div className="mt-4 rounded border border-amber-300 bg-amber-50 p-3">
      <p className="font-medium">These reviewers aren’t linked to an HR record</p>
      <p className="mt-1 text-sm">
        If one of them has access in this campaign, the app can’t tell it’s their own.{' '}
        {detail.campaign.status === 'draft' && 'The campaign can’t start until each one has a record or is marked as having none. '}
        {canFix ? (
          <>
            Set their HR record on the{' '}
            <Link to="/users" className="text-blue-800 underline">
              Users page
            </Link>
            , or move their items to someone else below.
            {includesMe && ' You can’t set your own record: ask another Admin, or move your items.'}
          </>
        ) : (
          'An Admin can set their HR record.'
        )}
      </p>
      <ul className="mt-1 list-disc pl-5 text-sm">
        {unknown.map((r) => (
          <li key={r.userId} className="break-all">
            {r.email ?? 'Unknown user'}
          </li>
        ))}
      </ul>
    </div>
  );
}

function useRefresh(id: string) {
  const queryClient = useQueryClient();
  return async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: campaignKey(id) }),
      queryClient.invalidateQueries({ queryKey: campaignsKey }),
      queryClient.invalidateQueries({ queryKey: ['campaign-items', id] }),
      queryClient.invalidateQueries({ queryKey: approvalsKey }),
    ]);
  };
}

function Activate({ detail }: { detail: CampaignDetail }) {
  const { campaign } = detail;
  const refresh = useRefresh(campaign.id);
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function onActivate() {
    setBusy(true);
    setProblem(null);
    try {
      await activateCampaign(campaign.id);
    } catch (error) {
      const stranded = error instanceof ApiError && typeof error.problem.items === 'number' ? error.problem.items : 0;
      setProblem(
        stranded > 0
          ? `${String(stranded)} ${stranded === 1 ? 'item is' : 'items are'} assigned to a disabled user. Reassign ${stranded === 1 ? 'it' : 'them'} below, then activate.`
          : problemText(error),
      );
    } finally {
      setBusy(false);
      await refresh();
    }
  }

  return (
    <div className="mt-4">
      <button
        type="button"
        disabled={busy || campaign.snapshotStatus !== 'ready' || unknownReviewers(detail).length > 0}
        onClick={() => void onActivate()}
        className="min-h-11 rounded bg-blue-800 px-4 font-medium text-white disabled:opacity-60"
      >
        Activate
      </button>
      <p className="mt-1 text-sm text-slate-700">Reviewers see their items once it’s active.</p>
      {problem && (
        <p role="alert" className="mt-2 text-red-800">
          {problem}
        </p>
      )}
    </div>
  );
}

function Close({ detail, onClosed, onHeld }: { detail: CampaignDetail; onClosed: (note: string) => void; onHeld: (held: Held | null) => void }) {
  const { campaign } = detail;
  const refresh = useRefresh(campaign.id);
  const ids = { reason: useId(), heading: useId() };
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const openItems = campaign.items - campaign.decided;

  async function onClose() {
    if (openItems > 0 && reason.trim() === '') {
      setProblem('Write why the campaign is closing with items still open.');
      return;
    }
    setBusy(true);
    setProblem(null);
    onHeld(null);
    try {
      const result = await closeCampaign(campaign.id, reason.trim() === '' ? null : reason.trim());
      if (isHeld(result)) {
        setOpen(false);
        onHeld(result);
        await refresh();
        return;
      }
      onClosed(
        `Closed. ${String(result.notReviewed)} marked not reviewed, ${String(result.remediations)} ${result.remediations === 1 ? 'remediation' : 'remediations'} for system owners.`,
      );
      await refresh();
    } catch (error) {
      setProblem(problemText(error));
      await refresh();
    } finally {
      setBusy(false);
    }
  }

  if (!open) {
    return (
      <div className="mt-4">
        <button type="button" onClick={() => setOpen(true)} className="min-h-11 rounded border border-red-800 px-4 font-medium text-red-900">
          Close the campaign…
        </button>
      </div>
    );
  }
  return (
    <section aria-labelledby={ids.heading} className="mt-4 max-w-lg rounded border border-red-300 bg-red-50 p-4">
      <h2 id={ids.heading} className="font-semibold">
        Close the campaign
      </h2>
      <ul className="mt-2 list-disc space-y-1 pl-5 text-sm">
        {openItems > 0 && (
          <li>
            {openItems} {openItems === 1 ? 'item is' : 'items are'} still open. {openItems === 1 ? 'It' : 'They'} will be marked “not reviewed”, not kept.
          </li>
        )}
        <li>Each revoke becomes a remediation for the system’s owner, due in 14 days.</li>
        <li>Nothing in the campaign can change afterwards.</li>
      </ul>
      <label htmlFor={ids.reason} className="mt-3 block font-medium">
        Reason{openItems > 0 ? ' (needed while items are open)' : ' (optional)'}
      </label>
      <textarea
        id={ids.reason}
        value={reason}
        maxLength={2000}
        rows={2}
        onChange={(e) => setReason(e.target.value)}
        className="mt-1 block w-full rounded border border-slate-500 bg-white p-2"
      />
      {problem && (
        <p role="alert" className="mt-2 text-red-800">
          {problem}
        </p>
      )}
      <div className="mt-3 flex flex-wrap gap-2">
        <button type="button" disabled={busy} onClick={() => void onClose()} className="min-h-11 rounded bg-red-800 px-4 font-medium text-white disabled:opacity-60">
          Close now
        </button>
        <button type="button" onClick={() => setOpen(false)} className="min-h-11 px-3 text-blue-800 underline">
          Keep it open
        </button>
      </div>
    </section>
  );
}

function MoveOpenItems({ campaignId, reviewer, onMoved }: { campaignId: string; reviewer: ReviewerProgress; onMoved: (note: string | Held | null) => void }) {
  const refresh = useRefresh(campaignId);
  const [open, setOpen] = useState(false);
  const email = reviewer.email ?? 'Unknown user';

  if (!open) {
    return (
      <button
        type="button"
        onClick={() => {
          setOpen(true);
          onMoved(null);
        }}
        aria-label={`Move open items from ${email}`}
        className="min-h-11 text-blue-800 underline"
      >
        Move open items
      </button>
    );
  }
  return (
    <ReassignForm
      from={reviewer.userId}
      action={`Move ${String(reviewer.open)} open ${reviewer.open === 1 ? 'item' : 'items'}`}
      label={`Move open items from ${email}`}
      onCancel={() => setOpen(false)}
      onSubmit={async (to, reason) => {
        const result = await reassignAll(campaignId, reviewer.userId, to, reason);
        setOpen(false);
        if (isHeld(result)) {
          onMoved(result);
          await refresh();
          return;
        }
        const { moved } = result;
        // The page can be behind: the count is what the server moved, not what the button said.
        onMoved(moved === 0 ? `${email} had no open items left to move.` : `Moved ${String(moved)} open ${moved === 1 ? 'item' : 'items'} from ${email}.`);
        await refresh();
      }}
    />
  );
}

const reminderAbout = { started: 'the review starting', due_soon: 'the due date coming up', overdue: 'being overdue' };

function Progress({ detail, canMove }: { detail: CampaignDetail; canMove: boolean }) {
  // Kept here: a reviewer with nothing left drops off the list.
  const [movedNote, setMovedNote] = useState<string | Held | null>(null);
  if (detail.reviewers.length === 0 && detail.systems.length === 0) {
    return null;
  }
  return (
    <div className="mt-8 grid gap-6 md:grid-cols-2">
      <section aria-labelledby="by-reviewer">
        <h2 id="by-reviewer" className="text-lg font-semibold">
          By reviewer
        </h2>
        {typeof movedNote === 'string' && (
          <p role="status" className="mt-2">
            {movedNote}
          </p>
        )}
        {movedNote !== null && typeof movedNote === 'object' && <HeldNote held={movedNote} />}
        <ul className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {detail.reviewers.map((r) => (
            <li key={r.userId} className="p-3">
              <p className="break-all">
                {r.email ?? 'Unknown user'}
                {r.disabled && <span className="ml-2 rounded bg-red-200 px-2 text-sm">Disabled</span>}
              </p>
              <p className="text-sm text-slate-700">
                {r.decided} decided, {r.open} open
                {r.overdue > 0 && <span className="font-medium text-amber-900">, {r.overdue} overdue</span>}
              </p>
              {r.lastReminder && (
                <p className="text-sm text-slate-700">
                  Last emailed {formatTime(r.lastReminder.sentAt)} about {reminderAbout[r.lastReminder.kind]}
                </p>
              )}
              {r.reminderFailing && <p className="text-sm font-medium text-amber-900">A reminder email couldn’t be sent. The worker’s log says why.</p>}
              {canMove && r.open > 0 && <MoveOpenItems campaignId={detail.campaign.id} reviewer={r} onMoved={setMovedNote} />}
            </li>
          ))}
        </ul>
      </section>
      <section aria-labelledby="by-system">
        <h2 id="by-system" className="text-lg font-semibold">
          By system
        </h2>
        <ul className="mt-2 divide-y divide-slate-200 rounded border border-slate-300 bg-white">
          {detail.systems.map((s) => (
            <li key={s.name} className="p-3">
              <p className="break-words">{s.name}</p>
              <p className="text-sm text-slate-700">
                {s.decided} decided, {s.open} open
              </p>
            </li>
          ))}
        </ul>
      </section>
    </div>
  );
}
