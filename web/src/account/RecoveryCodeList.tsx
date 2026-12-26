import { useState } from 'react';

/** New codes, shown this once. The server keeps only hashes, so there's no way to see them again. */
export function RecoveryCodeList({ codes }: { codes: string[] }) {
  const [copied, setCopied] = useState(false);

  async function copy() {
    try {
      await navigator.clipboard.writeText(codes.join('\n'));
      setCopied(true);
    } catch {
      // No clipboard permission: the codes are on the page to select and copy by hand.
      setCopied(false);
    }
  }

  return (
    <section aria-label="Recovery codes" className="space-y-3 rounded border border-green-700 bg-green-50 p-4">
      <p>
        <strong>Save these recovery codes now. They won’t be shown again.</strong> If you lose your phone, a code signs you in instead of the
        app. Each one works once. Keep them somewhere other than that phone.
      </p>
      <ul aria-label="Your recovery codes" className="grid grid-cols-2 gap-x-4 gap-y-1 font-mono">
        {codes.map((code) => (
          <li key={code}>{code}</li>
        ))}
      </ul>
      <button type="button" onClick={() => void copy()} className="min-h-11 rounded border border-slate-500 px-3 hover:bg-white">
        {copied ? 'Copied' : 'Copy codes'}
      </button>
    </section>
  );
}
