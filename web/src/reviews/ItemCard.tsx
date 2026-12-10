import { useId, useRef, useState, type KeyboardEvent, type Ref } from 'react';
import { hintText, needsReason, type ReviewItem } from './api';

export type Decision = 'keep' | 'revoke';

interface Props {
  item: ReviewItem;
  cardRef: Ref<HTMLElement>;
  tabbable: boolean;
  selectable: boolean;
  selected: boolean;
  busy: boolean;
  onFocus: () => void;
  onToggle: () => void;
  onDecide: (decision: Decision, reason: string) => Promise<boolean>;
}

const decisionLabel = { keep: 'Kept', revoke: 'Revoked', not_reviewed: 'Not reviewed' } as const;

export function ItemCard({ item, cardRef, tabbable, selectable, selected, busy, onFocus, onToggle, onDecide }: Props) {
  const headingId = useId();
  const reasonId = useId();
  const [reasonOpen, setReasonOpen] = useState(false);
  const [reason, setReason] = useState(item.reason ?? '');
  const [reasonError, setReasonError] = useState<string | null>(null);
  const reasonRef = useRef<HTMLTextAreaElement>(null);
  const open = item.campaignStatus === 'active';
  const title = `${item.accountLogin}, ${item.entitlementName} on ${item.systemName}`;

  function askForReason() {
    setReasonOpen(true);
    setReasonError('Write why this access should stay. It’s privileged or has a risk hint.');
    // After the textarea renders.
    setTimeout(() => reasonRef.current?.focus(), 0);
  }

  async function decide(decision: Decision) {
    if (busy) {
      return;
    }
    if (decision === 'keep' && needsReason(item) && reason.trim() === '') {
      askForReason();
      return;
    }
    setReasonError(null);
    await onDecide(decision, reason);
  }

  function onCardKey(event: KeyboardEvent<HTMLElement>) {
    // Only when the card itself has focus, so typing a reason never triggers a decision.
    if (event.target !== event.currentTarget || event.ctrlKey || event.metaKey || event.altKey || !open) {
      return;
    }
    if (event.key === 'y') {
      event.preventDefault();
      void decide('keep');
    } else if (event.key === 'n') {
      event.preventDefault();
      void decide('revoke');
    } else if (event.key === 'x' && selectable) {
      event.preventDefault();
      onToggle();
    }
  }

  function onReasonKey(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      void decide('keep');
    }
  }

  return (
    // Each item takes focus so the keyboard can move between them, as in the ARIA feed pattern.
    // Every shortcut is also a real button inside the card.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
    <article
      ref={cardRef}
      // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex
      tabIndex={tabbable ? 0 : -1}
      aria-labelledby={headingId}
      onFocus={(event) => event.target === event.currentTarget && onFocus()}
      onKeyDown={onCardKey}
      className="rounded border border-slate-300 bg-white p-3 focus:outline-3 focus:outline-blue-700"
    >
      <div className="flex flex-wrap items-start gap-x-3 gap-y-1">
        <h3 id={headingId} className="min-w-0 font-medium break-words">
          {title}
        </h3>
        {item.decision !== null && (
          <span className="rounded bg-slate-200 px-2 text-sm">{decisionLabel[item.decision]}</span>
        )}
        {item.overdue && <span className="rounded bg-amber-200 px-2 text-sm">Overdue</span>}
      </div>
      <p className="text-sm text-slate-700">
        {item.campaignName}, due <span className="whitespace-nowrap">{item.dueOn}</span>
        {item.entitlementName !== item.entitlement && <> · key {item.entitlement}</>}
      </p>
      {item.hints.length > 0 && (
        <ul className="mt-2 space-y-1 text-sm" aria-label="Risk hints">
          {item.hints.map((hint) => (
            <li key={hint} className="rounded bg-amber-50 px-2 py-1 text-amber-950">
              {hintText(hint, item.hintDetails[hint])}
            </li>
          ))}
        </ul>
      )}
      {item.decision !== null && item.reason && !reasonOpen && <p className="mt-2 text-sm">Reason: {item.reason}</p>}

      {open && (
        <>
          {reasonOpen && (
            <div className="mt-3">
              <label htmlFor={reasonId} className="block text-sm font-medium">
                Reason{needsReason(item) ? ' (needed to keep this)' : ''}
              </label>
              <textarea
                id={reasonId}
                ref={reasonRef}
                value={reason}
                maxLength={2000}
                rows={2}
                onChange={(event) => setReason(event.target.value)}
                onKeyDown={onReasonKey}
                aria-invalid={reasonError !== null}
                aria-describedby={reasonError ? `${reasonId}-error` : undefined}
                className="mt-1 block w-full rounded border border-slate-500 p-2"
              />
              {reasonError && (
                <p id={`${reasonId}-error`} className="mt-1 text-sm text-red-800">
                  {reasonError}
                </p>
              )}
            </div>
          )}
          <div className="mt-3 flex flex-wrap gap-2">
            <button
              type="button"
              disabled={busy}
              onClick={() => void decide('keep')}
              className="min-h-11 flex-1 rounded border border-green-800 px-3 font-medium text-green-900 hover:bg-green-50 disabled:opacity-60 sm:flex-none"
            >
              {reasonOpen && needsReason(item) ? 'Keep with this reason' : 'Keep'}
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => void decide('revoke')}
              className="min-h-11 flex-1 rounded border border-red-800 px-3 font-medium text-red-900 hover:bg-red-50 disabled:opacity-60 sm:flex-none"
            >
              Revoke
            </button>
            {!reasonOpen && (
              <button type="button" onClick={() => setReasonOpen(true)} className="min-h-11 px-2 text-blue-800 underline">
                {item.reason ? 'Edit the reason' : 'Add a reason'}
              </button>
            )}
            {selectable && (
              <label className="flex min-h-11 items-center gap-2 px-2">
                <input type="checkbox" checked={selected} onChange={onToggle} className="size-5" />
                Select for bulk keep
              </label>
            )}
          </div>
        </>
      )}
      {!open && <p className="mt-2 text-sm text-slate-700">The campaign is closed, so this can’t change.</p>}
    </article>
  );
}
