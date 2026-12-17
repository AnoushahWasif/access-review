import { api } from '../api/client';

export interface User {
  id: string;
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpEnabled: boolean;
  disabledAt: string | null;
  createdAt: string;
}

export const usersKey = ['users'] as const;

export const fetchUsers = () => api.get<User[]>('/users');

export const roleLabel: Record<User['role'], string> = { admin: 'Admin', auditor: 'Auditor', member: 'Member' };

export const changeUser = (id: string, change: { role?: User['role']; disabled?: boolean }) => api.patch<User>(`/users/${id}`, change);

export interface InvitationLink {
  link: string;
  expiresAt: string;
}

export const inviteUser = (invite: { email: string; role: User['role'] }) => api.post<InvitationLink>('/invitations', invite);

export const resetAuthenticator = (id: string) => api.post<InvitationLink>(`/users/${id}/totp-reset`);
