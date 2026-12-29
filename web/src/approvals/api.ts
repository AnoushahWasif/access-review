import { api } from '../api/client';
import type { InvitationLink, User } from '../users/api';

/** What a sensitive action answers when a second Admin has to agree first. */
export interface Held {
  approvalId: string;
  expiresAt: string;
}

export function isHeld(result: object): result is Held {
  return 'approvalId' in result;
}

export interface Approval {
  id: string;
  kind: 'campaign_close' | 'item_reassign' | 'reviewer_reassign' | 'user_invite' | 'user_change';
  status: 'pending' | 'approved' | 'rejected' | 'withdrawn' | 'expired';
  requestedBy: string;
  requestedByEmail: string | null;
  requestedAt: string;
  expiresAt: string;
  decidedByEmail: string | null;
  decidedAt: string | null;
  reason: string | null;
  campaignId: string | null;
  campaignName: string | null;
  item: { systemName: string; accountLogin: string; entitlementName: string; personName: string | null } | null;
  items: number | null;
  fromEmail: string | null;
  toEmail: string | null;
  /** Who would be invited or changed. */
  email: string | null;
  role: User['role'] | null;
  fromRole: User['role'] | null;
  disabled: boolean | null;
}

export interface ApprovalList {
  /** Whether the server asks for a second Admin at all. */
  required: boolean;
  requests: Approval[];
}

export const approvalsKey = ['approvals'] as const;

export const fetchApprovals = () => api.get<ApprovalList>('/approvals');

export const approve = (id: string) => api.post<{ status: 'approved'; invitation: InvitationLink | null }>(`/approvals/${id}/approve`);

/** Rejects someone else’s request, or withdraws your own. */
export const reject = (id: string) => api.post<{ status: 'rejected' | 'withdrawn' }>(`/approvals/${id}/reject`);
