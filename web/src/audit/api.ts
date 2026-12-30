import { api } from '../api/client';

export interface AuditEvent {
  seq: number;
  id: string;
  at: string;
  actorUserId: string | null;
  actorEmail: string | null;
  action: string;
  targetType: string;
  targetId: string | null;
  targetEmail: string | null;
  data: unknown;
  /** Emails for the data fields that hold user ids, by field name. */
  dataEmails: Record<string, string>;
  hash: string;
}

export interface ChainReport {
  valid: boolean;
  checked: number;
  headSeq: number | null;
  headHash: string;
  brokenAt: { seq: number; reason: string } | null;
  /** The log against the hashes saved outside the database; null if none are kept. */
  anchors: {
    matching: number;
    latestSeq: number | null;
    latestAt: string | null;
    problems: { file: string; seq: number | null; reason: 'rewritten' | 'cut_short' | 'unreadable' }[];
  } | null;
}

const anchorWords = {
  rewritten: (seq: number) => `event #${String(seq)} has a different hash now, so the log was rewritten at or before it`,
  cut_short: (seq: number) => `event #${String(seq)} is gone from the end of the log`,
  unreadable: () => 'this copy can’t be read, so it was damaged or changed',
};

export function anchorProblemText({ file, seq, reason }: NonNullable<ChainReport['anchors']>['problems'][number]): string {
  return `${file}: ${anchorWords[reason](seq ?? 0)}.`;
}

/** Copies are daily, so an old latest one means newer ones were never made, or were removed. */
export function anchorsAreLate(latestAt: string, now = Date.now()): boolean {
  return now - new Date(latestAt).getTime() > 2 * 24 * 60 * 60 * 1000;
}

export const auditPageSize = 50;

export interface AuditFilter {
  targetType?: string;
  targetId?: string;
}

export function fetchEvents(filter: AuditFilter, before?: number) {
  const query = new URLSearchParams({ limit: String(auditPageSize) });
  if (before !== undefined) {
    query.set('before', String(before));
  }
  if (filter.targetType) {
    query.set('targetType', filter.targetType);
  }
  if (filter.targetId) {
    query.set('targetId', filter.targetId);
  }
  return api.get<AuditEvent[]>(`/audit-events?${query.toString()}`);
}

export const verifyChain = () => api.get<ChainReport>('/audit-events/verify');

export const targetTypes = [
  { value: 'campaign', label: 'Campaigns' },
  { value: 'campaign_item', label: 'Campaign items' },
  { value: 'remediation', label: 'Remediations' },
  { value: 'system', label: 'Systems' },
  { value: 'account', label: 'Accounts' },
  { value: 'upload', label: 'Uploads' },
  { value: 'user', label: 'Users' },
  { value: 'invitation', label: 'Invitations' },
  { value: 'approval', label: 'Approvals' },
] as const;

const actionWords: Record<string, string> = {
  'campaign.created': 'Campaign created',
  'campaign.snapshot_taken': 'Snapshot taken',
  'campaign.snapshot_failed': 'Snapshot failed',
  'campaign.activated': 'Campaign activated',
  'campaign.closed': 'Campaign closed',
  'campaign.evidence_exported': 'Evidence downloaded',
  'campaign_item.decided': 'Item decided',
  'campaign_item.reassigned': 'Item reassigned',
  'remediation.marked_done': 'Remediation marked done',
  'remediation.verified': 'Remediation verified by sync',
  'remediation.reopened': 'Remediation reopened: access still there',
  'system.created': 'System added',
  'system.owner_changed': 'System owner changed',
  'system.synced': 'System synced',
  'account.linked': 'Account linked to a person',
  'account.unlinked': 'Account marked as having no person',
  'account.link_automatic': 'Account handed back to email matching',
  'people.imported': 'People imported',
  'user.role_changed': 'Role changed',
  'user.disabled': 'User disabled',
  'user.enabled': 'User enabled',
  'user.person_linked': 'Login linked to a person',
  'user.no_person': 'Login marked as having no HR record',
  'user.totp_reset': 'Authenticator reset',
  'user.sso_linked': 'Company account linked',
  'user.sso_unlinked': 'Company account unlinked',
  'user.totp_enrolled': 'New authenticator set up',
  'user.recovery_codes_made': 'Recovery codes made',
  'user.recovery_code_used': 'Signed in with a recovery code',
  'second_factor.resealed': 'Authenticator keys moved to a new key',
  'invitation.created': 'Invitation sent',
  'invitation.accepted': 'Invitation accepted',
  'approval.requested': 'Asked for a second Admin’s approval',
  'approval.approved': 'Request approved',
  'approval.rejected': 'Request rejected',
  'approval.withdrawn': 'Request withdrawn',
};

/** Known actions in words; anything newer than this list shows as the server names it. */
export function actionText(action: string): string {
  return actionWords[action] ?? action;
}

/**
 * The event's data as "key: value" lines, with a user's email in place of their id where the
 * server named one. Text only: nothing in it is ever treated as markup.
 */
export function dataLines(data: unknown, emails: Record<string, string> = {}): string[] {
  if (data === null || typeof data !== 'object' || Array.isArray(data)) {
    return data === null || data === undefined ? [] : [JSON.stringify(data)];
  }
  return Object.entries(data as Record<string, unknown>).map(
    ([key, value]) => `${key}: ${Object.hasOwn(emails, key) ? emails[key] : typeof value === 'string' ? value : JSON.stringify(value)}`,
  );
}
