import { api } from '../api/client';

export interface InvitationPreview {
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpRequired: boolean;
  totpSecret: string;
  totpUri: string;
  /** The server's sealed copy of the secret, handed back on accept. */
  enrolment: string;
  /** A link from an authenticator reset: the account exists. */
  reset: boolean;
  /** False when the account has a password, which the link then asks for. */
  setsPassword: boolean;
}

export interface Acceptance {
  token: string;
  password: string;
  enrolment?: string;
  code?: string;
}

export const previewInvitation = (token: string) => api.post<InvitationPreview>('/invitations/preview', { token });

/** recoveryCodes is null when no authenticator app was set up. */
export const acceptInvitation = (acceptance: Acceptance) =>
  api.post<{ status: string; recoveryCodes?: string[] | null }>('/invitations/accept', acceptance);

/** The token from "#token=…". It travels in the fragment so it never reaches a server log or a Referer header. */
export function tokenFromHash(hash: string): string | null {
  const token = new URLSearchParams(hash.replace(/^#/, '')).get('token');
  return token === null || token.trim() === '' ? null : token;
}

/** "JBSWY3DPEHPK3PXP" as "JBSW Y3DP EHPK 3PXP", easier to type into a phone. */
export const groupedSecret = (secret: string) => secret.replace(/(.{4})(?=.)/g, '$1 ');
