import { ApiError } from './client';

/** One sentence for a failed request: the server's field message, its title, or "couldn't reach". */
export function problemText(error: unknown): string {
  if (!(error instanceof ApiError)) {
    return 'Couldn’t reach the server. Nothing was changed.';
  }
  const fieldErrors = Object.values(error.problem.errors ?? {}).flat();
  if (fieldErrors.length > 0) {
    return fieldErrors.join(' ');
  }
  if (error.status === 403) {
    return 'You don’t have permission to do that.';
  }
  if (error.status === 429) {
    return 'Too many requests. Wait a minute and try again.';
  }
  const { title, detail } = error.problem;
  return [title, detail].filter(Boolean).join('. ') || `The request failed (${String(error.status)}).`;
}
