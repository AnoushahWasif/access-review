import type { CampaignDetail, CampaignItem, CampaignSummary } from '../campaigns/api';

export function summary(overrides: Partial<CampaignSummary> = {}): CampaignSummary {
  return {
    id: 'c1',
    name: 'Q1 2027 review',
    status: 'active',
    dueOn: '2027-03-31',
    snapshotStatus: 'ready',
    snapshotAt: '2027-01-02T08:00:00Z',
    createdAt: '2027-01-02T07:59:00Z',
    activatedAt: '2027-01-02T09:00:00Z',
    closedAt: null,
    items: 200,
    decided: 199,
    ...overrides,
  };
}

export function detail(overrides: Partial<CampaignDetail> = {}, campaign: Partial<CampaignSummary> = {}): CampaignDetail {
  return {
    campaign: summary(campaign),
    systemIds: ['s1'],
    snapshotProblems: [],
    reviewers: [
      { userId: 'u2', email: 'owner@example.test', disabled: false, decided: 150, open: 0, overdue: 0, personKnown: true, lastReminder: null, reminderFailing: false },
      { userId: 'u3', email: 'gone@example.test', disabled: true, decided: 49, open: 1, overdue: 1, personKnown: true, lastReminder: null, reminderFailing: false },
    ],
    systems: [{ name: 'AWS', decided: 199, open: 1 }],
    ...overrides,
  };
}

export function campaignItem(overrides: Partial<CampaignItem> = {}): CampaignItem {
  return {
    id: 'i1',
    systemName: 'AWS',
    accountLogin: 'sam',
    personId: 'p1',
    personName: 'Sam Lee',
    personDepartment: 'Engineering',
    personStatus: 'left',
    entitlement: 'AdministratorAccess',
    entitlementName: 'Administrator',
    privileged: true,
    hints: ['leaver'],
    hintDetails: { leaver: { endedOn: '2026-11-30' } },
    reviewerUserId: 'u3',
    decision: null,
    reason: null,
    decidedAt: null,
    ...overrides,
  };
}
