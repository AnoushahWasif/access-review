import { QueryClientProvider } from '@tanstack/react-query';
import { act, render } from '@testing-library/react';
import { useLayoutEffect } from 'react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, useLocation, useNavigate, type NavigateFunction } from 'react-router';
import { setCsrfToken } from '../api/client';
import { AppRoutes, newQueryClient } from '../App';

let currentLocation = '';
let navigate: NavigateFunction | null = null;

function LocationProbe() {
  const location = useLocation();
  const navigateHere = useNavigate();
  // With the page update, not after it: a test that sees the new page must see its address.
  useLayoutEffect(() => {
    navigate = navigateHere;
    currentLocation = location.pathname + location.search + location.hash;
  }, [navigateHere, location]);
  return null;
}

/** The whole app at <paramref name="path"/>, with a fresh cache and no token. */
export function renderApp(path: string) {
  setCsrfToken(null);
  const user = userEvent.setup();
  const result = render(
    <QueryClientProvider client={newQueryClient()}>
      <MemoryRouter initialEntries={[path]}>
        <AppRoutes />
        <LocationProbe />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  // A navigation the router sees, like following a link to another address in the same tab.
  const navigateTo = (to: string) => act(async () => navigate?.(to));
  return { user, ...result, location: () => currentLocation, navigateTo };
}
