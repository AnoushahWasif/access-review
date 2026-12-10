import { api } from '../api/client';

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

export interface User {
  id: string;
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpEnabled: boolean;
  disabledAt: string | null;
  createdAt: string;
}

export type NewSystem = { name: string; ownerUserId: string | null } & ({ kind: 'csv' } | { kind: 'github'; installationId: number });

export const systemsKey = ['systems'] as const;

export const fetchSystems = () => api.get<ConnectedSystem[]>('/systems');

export const fetchSyncRuns = (systemId: string) => api.get<SyncRun[]>(`/systems/${systemId}/sync-runs`);

export const fetchUsers = () => api.get<User[]>('/users');

export const createSystem = (system: NewSystem) => api.post<ConnectedSystem>('/systems', system);

export const startSync = (systemId: string) => api.post<{ jobId: string }>(`/systems/${systemId}/sync`);

export const kindLabel = { csv: 'CSV upload', github: 'GitHub' } as const;
