import { useQuery } from '@tanstack/react-query';
import { api } from '../api/client';

/** What the company sign-in button is called, or null when it’s off. While that isn’t known there’s no button. */
export function useCompanySignIn(): string | null {
  const { data } = useQuery({ queryKey: ['sign-in-methods'], queryFn: () => api.get<{ sso: string | null }>('/auth/methods'), staleTime: Infinity });
  return data?.sso ?? null;
}

/** Both answer with the provider’s address, for the browser to go to. */
export const startSso = async (next: string) => (await api.post<{ url: string }>('/auth/sso/start', { next })).url;

export const startSsoLink = async (proof: { password: string; code?: string }) => (await api.post<{ url: string }>('/auth/sso/link', proof)).url;

/** Joining with an invitation instead of choosing a password. */
export const startSsoJoin = async (token: string) => (await api.post<{ url: string }>('/invitations/sso', { token })).url;

/** Said on the invitation page, for someone sent back without an account. None of these uses the invitation up. */
export const joinOutcome: Record<string, string> = {
  cancelled: 'Company sign-in was cancelled, so your account wasn’t created. Open your invitation link again to carry on.',
  taken: 'That company account already belongs to another login here. Sign in with it, or open your invitation link again and use a different one.',
  failed: 'Company sign-in didn’t work, so your account wasn’t created. Open your invitation link again to retry.',
  unusable: 'Your invitation expired, or was used or withdrawn, before you came back. Ask an Admin for a new one.',
};

/** Said on the sign-in page, for the outcome the server put in the address. */
export const signInOutcome: Record<string, string> = {
  'not-linked':
    'That company account isn’t linked to a login here. Sign in with your password first, then link it on your account page. If you have no login, ask an Admin to invite you.',
  cancelled: 'Company sign-in was cancelled.',
  failed: 'Company sign-in didn’t work. Try again, and if it keeps failing, ask an Admin.',
};

/** Said on the account page after trying to link. */
export const linkOutcome: Record<string, { ok: boolean; text: string }> = {
  linked: { ok: true, text: 'Your company account is linked. Use it to sign in from now on: your password no longer signs you in.' },
  taken: { ok: false, text: 'That company account is already linked to another login here, so nothing changed.' },
  cancelled: { ok: false, text: 'Linking was cancelled, so nothing changed.' },
  failed: { ok: false, text: 'Linking didn’t work, so nothing changed. Try again.' },
};
