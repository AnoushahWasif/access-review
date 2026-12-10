import { Outlet } from 'react-router';
import { useMe, type CurrentUser } from '../auth/session';

type Role = CurrentUser['role'];

/**
 * Pages for some roles only. The API refuses the requests anyway; this saves a page full of
 * 403 errors and says plainly why there's nothing here.
 */
export function RequireRole({ roles }: { roles: Role[] }) {
  const { data: me } = useMe();
  if (!me || !roles.includes(me.role)) {
    return (
      <>
        <h1 className="text-xl font-semibold">No access</h1>
        <p className="mt-2">You don&apos;t have access to this page. Ask an Admin if you need it.</p>
      </>
    );
  }
  return <Outlet />;
}

export function canChange(me: CurrentUser | null | undefined): boolean {
  return me?.role === 'admin';
}
