import { Navigate, useLocation } from 'react-router';
import { useMe } from '../auth/session';
import { AppShell } from './AppShell';

/** The shell for signed-in pages. Anyone else goes to sign-in and comes back afterwards. */
export function RequireSignedIn() {
  const { data: me, isPending, isError } = useMe();
  const location = useLocation();

  if (isPending) {
    return (
      <p className="p-4" role="status">
        Loading…
      </p>
    );
  }
  if (isError) {
    return (
      <p className="p-4" role="alert">
        Couldn&apos;t reach the server. Reload the page to try again.
      </p>
    );
  }
  if (me === null || me === undefined) {
    const next = encodeURIComponent(location.pathname + location.search);
    return <Navigate to={`/sign-in?next=${next}`} replace />;
  }
  return <AppShell me={me} />;
}
