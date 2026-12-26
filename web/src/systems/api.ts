import { api } from '../api/client';
import type { PersonChoice } from '../people/PersonForm';

export interface ConnectedSystem {
  id: string;
  name: string;
  kind: 'csv' | 'github';
  ownerUserId: string | null;
  createdAt: string;
  lastSyncAt: string | null;
}

export interface SyncRun {
  id: string;
  source: string;
  status: 'running' | 'succeeded' | 'failed';
  startedAt: string;
  finishedAt: string | null;
  counts: Record<string, unknown>;
  error: string | null;
}

export type NewSystem = { name: string; ownerUserId: string | null } & ({ kind: 'csv' } | { kind: 'github'; installationId: number });

export const systemsKey = ['systems'] as const;

export const fetchSystems = () => api.get<ConnectedSystem[]>('/systems');

export const fetchSyncRuns = (systemId: string) => api.get<SyncRun[]>(`/systems/${systemId}/sync-runs`);

export const createSystem = (system: NewSystem) => api.post<ConnectedSystem>('/systems', system);

export const changeOwner = (systemId: string, ownerUserId: string | null) =>
  api.patch<ConnectedSystem>(`/systems/${systemId}`, { ownerUserId });

export const startSync = (systemId: string) => api.post<{ jobId: string }>(`/systems/${systemId}/sync`);

export interface AccountPerson {
  employeeId: string;
  name: string;
  email: string;
  status: 'active' | 'left';
}

export interface Account {
  id: string;
  login: string;
  email: string | null;
  linkSource: 'email' | 'manual' | null;
  person: AccountPerson | null;
  /** Who the login looks like. A guess for an Admin to check, never a link. */
  suggestion: AccountPerson | null;
}

export const accountPageSize = 50;

export const fetchAccounts = (systemId: string, undecided: boolean, page: number) =>
  api.get<{ items: Account[]; total: number }>(
    `/accounts?systemId=${systemId}${undecided ? '&undecided=true' : ''}&page=${String(page)}&pageSize=${String(accountPageSize)}`,
  );

export const linkAccount = (id: string, choice: PersonChoice) =>
  api.put<Account>(`/accounts/${id}/person`, 'employeeId' in choice ? choice : { personId: null });

export const kindLabel = { csv: 'CSV upload', github: 'GitHub' } as const;
