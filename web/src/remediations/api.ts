import { api } from '../api/client';

export interface Remediation {
  id: string;
  campaignId: string;
  campaignName: string;
  systemName: string;
  accountLogin: string;
  personName: string | null;
  entitlement: string;
  status: 'open' | 'marked_done' | 'verified';
  ownerUserId: string | null;
  ownerEmail: string | null;
  /** Open, and nobody can mark it done: no owner, or the owner is disabled. */
  needsOwner: boolean;
  dueOn: string;
  overdue: boolean;
  markedDoneAt: string | null;
  verifiedAt: string | null;
  timesReopened: number;
}

export interface RemediationPage {
  items: Remediation[];
  total: number;
  page: number;
  pageSize: number;
}

export type StatusFilter = Remediation['status'] | 'all';

export const pageSize = 50;

export const remediationsKey = (status: StatusFilter, page: number) => ['remediations', status, page] as const;

export function fetchRemediations(status: StatusFilter, page: number) {
  const query = new URLSearchParams();
  if (status !== 'all') {
    query.set('status', status);
  }
  query.set('page', String(page));
  query.set('pageSize', String(pageSize));
  return api.get<RemediationPage>(`/remediations?${query.toString()}`);
}

export const markDone = (id: string) => api.post<Remediation>(`/remediations/${id}/done`);

export const handOver = (id: string, ownerUserId: string, reason: string) =>
  api.put<Remediation>(`/remediations/${id}/owner`, { ownerUserId, reason });
