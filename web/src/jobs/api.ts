import { useQuery } from '@tanstack/react-query';
import { api } from '../api/client';

export interface Job {
  id: string;
  kind: string;
  status: 'queued' | 'running' | 'succeeded' | 'failed';
  attempts: number;
  lastError: string | null;
  createdAt: string;
  finishedAt: string | null;
  outcome: unknown;
}

export const pollMs = 1500;

export function isFinished(job: Job | undefined): boolean {
  return job?.status === 'succeeded' || job?.status === 'failed';
}

/** Polls a background job until it finishes. Admins only, like the endpoint. */
export function useJob(jobId: string | null) {
  return useQuery({
    queryKey: ['job', jobId],
    queryFn: () => api.get<Job>(`/jobs/${jobId ?? ''}`),
    enabled: jobId !== null,
    refetchInterval: (query) => (isFinished(query.state.data) || query.state.error ? false : pollMs),
  });
}
