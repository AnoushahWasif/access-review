import { useId, useState, type ReactNode } from 'react';
import type { InvitationLink } from './api';

export function OneTimeLink({ label, issued, children }: { label: string; issued: InvitationLink; children: ReactNode }) {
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
