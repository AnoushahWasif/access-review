import { api } from '../api/client';
import type { Held } from '../approvals/api';
import type { PersonChoice } from '../people/PersonForm';

export interface User {
  id: string;
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpEnabled: boolean;
  disabledAt: string | null;
  createdAt: string;
  /** Who the login belongs to in the HR data. */
  person: { employeeId: string; name: string } | null;
  /** An Admin checked: there’s no HR record, so nothing is matched by email. */
  noPerson: boolean;
  /** Signs in with a company account, and not with the password. */
  ssoLinked: boolean;
  /** False for someone who joined with their company account and never set one. */
  hasPassword: boolean;
}

export const usersKey = ['users'] as const;

export const fetchUsers = () => api.get<User[]>('/users');

export const roleLabel: Record<User['role'], string> = { admin: 'Admin', auditor: 'Auditor', member: 'Member' };

export const changeUser = (id: string, change: { role?: User['role']; disabled?: boolean }) => api.patch<User | Held>(`/users/${id}`, change);

export const setPerson = (id: string, choice: PersonChoice) => api.put<{ user: User; ownItems: number }>(`/users/${id}/person`, choice);

export interface InvitationLink {
  link: string;
  expiresAt: string;
}

export const inviteUser = (invite: { email: string; role: User['role'] }) => api.post<InvitationLink | Held>('/invitations', invite);

export const unlinkCompanyAccount = (id: string) => api.post<{ user: User; setupLink: InvitationLink | null }>(`/users/${id}/sso-unlink`);

export const resetAuthenticator = (id: string) => api.post<InvitationLink>(`/users/${id}/totp-reset`);

/** A link that still works. The token itself is never sent back: only its hash is kept. */
export interface PendingInvitation {
  id: string;
  email: string;
  role: User['role'];
  /** An authenticator reset link for an existing account, rather than an invitation. */
  reset: boolean;
  createdBy: string | null;
  createdByEmail: string | null;
  createdAt: string;
  expiresAt: string;
}

export const invitationsKey = ['invitations'] as const;

export const fetchInvitations = () => api.get<PendingInvitation[]>('/invitations');

export const revokeInvitation = (id: string) => api.post<undefined>(`/invitations/${id}/revoke`);
