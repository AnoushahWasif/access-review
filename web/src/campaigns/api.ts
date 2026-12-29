import { api } from '../api/client';
import type { Held } from '../approvals/api';

export interface CampaignSummary {
  id: string;
  name: string;
  status: 'draft' | 'active' | 'closed';
  dueOn: string;
  snapshotStatus: 'pending' | 'ready' | 'failed';
  snapshotAt: string | null;
  createdAt: string;
  activatedAt: string | null;
  closedAt: string | null;
  items: number;
  decided: number;
}

export interface ReviewerProgress {
  userId: string;
  email: string | null;
  disabled: boolean;
  decided: number;
  open: number;
  overdue: number;
  /** False if nobody has said who this login is, so their own access can’t be told apart. */
  personKnown: boolean;
  /** The last reminder email they were sent, if any. */
  lastReminder: { kind: 'started' | 'due_soon' | 'overdue'; sentAt: string } | null;
  reminderFailing: boolean;
}

export interface CampaignDetail {
  campaign: CampaignSummary;
  systemIds: string[];
  snapshotProblems: string[];
  reviewers: ReviewerProgress[];
  systems: { name: string; decided: number; open: number }[];
}

export interface CampaignItem {
  id: string;
  systemName: string;
  accountLogin: string;
  personId: string | null;
  personName: string | null;
  personDepartment: string | null;
  personStatus: string | null;
  entitlement: string;
  entitlementName: string;
  privileged: boolean;
  hints: string[];
  hintDetails: Record<string, Record<string, unknown>>;
  reviewerUserId: string;
  decision: 'keep' | 'revoke' | 'not_reviewed' | null;
  reason: string | null;
  decidedAt: string | null;
}

export interface ItemPage {
  items: CampaignItem[];
  total: number;
  page: number;
  pageSize: number;
}

export interface ItemFilter {
  reviewerUserId?: string;
  system?: string;
  state?: 'open' | 'decided';
  page: number;
}

export const itemPageSize = 50;

export const campaignsKey = ['campaigns'] as const;
export const campaignKey = (id: string) => ['campaign', id] as const;

export const fetchCampaigns = () => api.get<CampaignSummary[]>('/campaigns');

export const fetchCampaign = (id: string) => api.get<CampaignDetail>(`/campaigns/${id}`);

export function fetchItems(id: string, filter: ItemFilter) {
  const query = new URLSearchParams({ page: String(filter.page), pageSize: String(itemPageSize) });
  if (filter.reviewerUserId) {
    query.set('reviewerUserId', filter.reviewerUserId);
  }
  if (filter.system) {
    query.set('system', filter.system);
  }
  if (filter.state) {
    query.set('state', filter.state);
  }
  return api.get<ItemPage>(`/campaigns/${id}/items?${query.toString()}`);
}

export const createCampaign = (body: { name: string; systemIds: string[]; dueOn: string }) =>
  api.post<{ campaignId: string; jobId: string }>('/campaigns', body);

export const activateCampaign = (id: string) => api.post<CampaignSummary>(`/campaigns/${id}/activate`);

export const closeCampaign = (id: string, reason: string | null) =>
  api.post<{ campaign: CampaignSummary; notReviewed: number; remediations: number } | Held>(`/campaigns/${id}/close`, { reason });

export const reassignItem = (id: string, itemId: string, reviewerUserId: string, reason: string) =>
  api.put<CampaignItem | Held>(`/campaigns/${id}/items/${itemId}/reviewer`, { reviewerUserId, reason });

/** Moves all of one reviewer’s open items, or none of them. */
export const reassignAll = (id: string, fromUserId: string, reviewerUserId: string, reason: string) =>
  api.post<{ moved: number } | Held>(`/campaigns/${id}/reassign`, { fromUserId, reviewerUserId, reason });

export const evidenceUrl = (id: string) => `/api/v1/campaigns/${id}/evidence`;

export const statusLabel = { draft: 'Draft', active: 'Active', closed: 'Closed' } as const;

export function progressText(c: { items: number; decided: number }): string {
  if (c.items === 0) {
    return 'No items';
  }
  // Rounded down, so 199 of 200 never reads as 100%.
  return `${String(c.decided)} of ${String(c.items)} decided (${String(Math.floor((c.decided * 100) / c.items))}%)`;
}
