import { api } from '../api/client';

export const recoveryCodesKey = ['recovery-codes'] as const;

export const fetchRecoveryCodesLeft = () => api.get<{ left: number }>('/auth/recovery-codes');

/** Replaces the old codes. Needs a code from the authenticator app that hasn't been used yet. */
export const makeRecoveryCodes = (code: string) => api.post<{ recoveryCodes: string[] }>('/auth/recovery-codes', { code });
