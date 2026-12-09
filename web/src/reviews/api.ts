import { api } from '../api/client';

export interface ReviewItem {
  id: string;
  campaignId: string;
  campaignName: string;
  campaignStatus: 'active' | 'closed';
  dueOn: string;
  overdue: boolean;
  systemName: string;
  accountLogin: string;
  personName: string | null;
  personEmail: string | null;
  personDepartment: string | null;
  personStatus: 'active' | 'left' | null;
  entitlement: string;
  entitlementName: string;
  privileged: boolean;
  hints: string[];
  hintDetails: Record<string, Record<string, unknown>>;
  decision: 'keep' | 'revoke' | 'not_reviewed' | null;
  reason: string | null;
  decidedAt: string | null;
  etag: string;
}

export interface ReviewPage {
  items: ReviewItem[];
  total: number;
  page: number;
  pageSize: number;
}

export type StateFilter = 'open' | 'decided' | 'all';

export const pageSize = 100;

export function reviewsKey(state: StateFilter, page: number) {
  return ['reviews', state, page] as const;
}

export function fetchReviews(state: StateFilter, page: number): Promise<ReviewPage> {
  const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
  if (state !== 'all') {
    query.set('state', state);
  }
  return api.get<ReviewPage>(`/reviews/items?${query.toString()}`);
}

export function decide(item: ReviewItem, decision: 'keep' | 'revoke', reason: string): Promise<unknown> {
  return api.put(`/reviews/items/${item.id}/decision`, { decision, reason: reason.trim() === '' ? null : reason }, { 'If-Match': item.etag });
}

export function bulkKeep(itemIds: string[]): Promise<unknown> {
  return api.post('/reviews/items/bulk-keep', { itemIds });
}

/** Keeping this needs a written reason (C2): the server refuses it without one. */
export function needsReason(item: ReviewItem): boolean {
  return item.privileged || item.hints.length > 0;
}

/** Each hint in words, with the numbers behind it, so the reviewer can act on it. */
export function hintText(hint: string, details: Record<string, unknown> | undefined): string {
  switch (hint) {
    case 'leaver':
      return typeof details?.endedOn === 'string' ? `Left the company on ${details.endedOn}` : 'Left the company';
    case 'unlinked':
      return 'No person is linked to this account';
    case 'dormant':
      return typeof details?.days === 'number' ? `No sign-in for ${details.days} days` : 'No recent sign-in';
    case 'privileged':
      return 'Privileged access';
    case 'outside_collaborator':
      return 'Outside collaborator, not an organisation member';
    case 'rare_for_team':
      return typeof details?.holders === 'number' && typeof details.size === 'number' && typeof details.department === 'string'
        ? `${details.holders} of ${details.size} in ${details.department} have this`
        : 'Rare in this person’s team';
    default:
      return hint;
  }
}
