/** "2026-12-10 14:03 UTC": the same on every machine, which matters for evidence and screenshots. */
export function formatTime(iso: string | null | undefined): string {
  if (!iso) {
    return '';
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return iso;
  }
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`;
}

/** "grantsAdded" → "grants added", for count keys the server sends. */
export function words(key: string): string {
  return key.replace(/([a-z0-9])([A-Z])/g, '$1 $2').toLowerCase();
}

/** "grants added 3, grants removed 1", skipping nothing: a zero is information too. */
export function countsText(counts: Record<string, unknown> | null | undefined): string {
  return Object.entries(counts ?? {})
    .filter(([, value]) => typeof value === 'number')
    .map(([key, value]) => `${words(key)} ${String(value)}`)
    .join(', ');
}
