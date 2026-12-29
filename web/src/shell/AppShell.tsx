import { useQueryClient } from '@tanstack/react-query';
import { NavLink, Outlet, useNavigate } from 'react-router';
import { setCsrfToken } from '../api/client';
import { meKey, signOut, type CurrentUser } from '../auth/session';

const links: { to: string; label: string; roles: CurrentUser['role'][] }[] = [
  { to: '/reviews', label: 'My reviews', roles: ['admin', 'auditor', 'member'] },
  { to: '/remediations', label: 'Remediations', roles: ['admin', 'auditor', 'member'] },
  { to: '/campaigns', label: 'Campaigns', roles: ['admin', 'auditor'] },
  { to: '/approvals', label: 'Approvals', roles: ['admin', 'auditor'] },
  { to: '/systems', label: 'Systems', roles: ['admin', 'auditor'] },
  { to: '/people', label: 'People', roles: ['admin', 'auditor'] },
  { to: '/audit', label: 'Audit log', roles: ['admin', 'auditor'] },
  { to: '/users', label: 'Users', roles: ['admin'] },
];

export function AppShell({ me }: { me: CurrentUser }) {
  const queryClient = useQueryClient();
  const navigate = useNavigate();

  async function onSignOut() {
    try {
      await signOut();
    } finally {
      // Signed out locally even if the request failed: nothing of the last user stays on screen.
      setCsrfToken(null);
      queryClient.clear();
      queryClient.setQueryData(meKey, null);
      await navigate('/sign-in', { replace: true });
    }
  }

  return (
    <>
      <a href="#main" className="sr-only focus:not-sr-only focus:absolute focus:left-2 focus:top-2 focus:bg-white focus:p-2">
        Skip to content
      </a>
      <header className="border-b border-slate-300 bg-slate-50">
        <div className="mx-auto flex max-w-5xl flex-wrap items-center gap-x-6 gap-y-2 px-4 py-3">
          <span className="font-semibold">Access review</span>
          <nav aria-label="Main">
            <ul className="flex flex-wrap gap-x-4 gap-y-1">
              {links
                .filter((link) => link.roles.includes(me.role))
                .map((link) => (
                  <li key={link.to}>
                    <NavLink to={link.to} className={({ isActive }) => (isActive ? 'font-medium underline' : 'hover:underline')}>
                      {link.label}
                    </NavLink>
                  </li>
                ))}
            </ul>
          </nav>
          <div className="ml-auto flex min-w-0 items-center gap-3 text-sm">
            <NavLink to="/account" className="truncate underline" title={me.email} aria-label={`Your account: ${me.email}`}>
              {me.email}
            </NavLink>
            <button
              type="button"
              onClick={() => void onSignOut().catch(() => undefined)}
              className="rounded border border-slate-500 px-2 py-1 hover:bg-white"
            >
              Sign out
            </button>
          </div>
        </div>
      </header>
      <main id="main" tabIndex={-1} className="mx-auto max-w-5xl px-4 py-6">
        <Outlet />
      </main>
    </>
  );
}
