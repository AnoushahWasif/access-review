import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect } from 'react';
import { ApiError, api, onSignedOut, setCsrfToken } from '../api/client';

export interface CurrentUser {
  id: string;
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpEnabled: boolean;
  /** Signs in with a company account, and not with the password. */
  ssoLinked: boolean;
  csrfToken: string;
}

export const meKey = ['me'] as const;

/** The signed-in user, or null when signed out. */
export function useMe() {
  const queryClient = useQueryClient();
  useEffect(
    () =>
      onSignedOut(() => {
        setCsrfToken(null);
        queryClient.setQueryData(meKey, null);
      }),
    [queryClient],
  );
  return useQuery({ queryKey: meKey, queryFn: fetchMe, staleTime: Infinity });
}

/** GET /auth/me: the user, or null when signed out. Also picks up the session's anti-forgery token. */
export async function fetchMe(): Promise<CurrentUser | null> {
  try {
    const me = await api.get<CurrentUser>('/auth/me');
    setCsrfToken(me.csrfToken);
    return me;
  } catch (e) {
    if (e instanceof ApiError && e.status === 401) {
      return null;
    }
    throw e;
  }
}

export type SignInStatus = 'signed_in' | 'totp_required';

export async function signIn(email: string, password: string): Promise<SignInStatus> {
  const { status } = await api.post<{ status: SignInStatus }>('/auth/login', { email, password });
  return status;
}

export async function submitTotp(entry: { code: string } | { recoveryCode: string }): Promise<void> {
  await api.post('/auth/totp', entry);
}

export async function signOut(): Promise<void> {
  await api.post('/auth/logout');
}

/**
 * Where to go after signing in. Only a path on this site: "//evil.test" and "/\evil.test" are
 * read by browsers as other hosts, so anything but a plain "/path" goes to the start page.
 */
export function safeNext(next: string | null): string {
  if (next === null || !next.startsWith('/') || next.startsWith('//') || next.includes('\\') || next.startsWith('/sign-in')) {
    return '/';
  }
  return next;
}
