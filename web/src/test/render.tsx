import { QueryClientProvider } from '@tanstack/react-query';
import { act, render } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, useLocation, useNavigate, type NavigateFunction } from 'react-router';
import { setCsrfToken } from '../api/client';
import { AppRoutes, newQueryClient } from '../App';

let currentLocation = '';
let navigate: NavigateFunction | null = null;

function LocationProbe() {
  const location = useLocation();
  navigate = useNavigate();
  currentLocation = location.pathname + location.search + location.hash;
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
  // Like typing an address into the same tab; for a hash-only change the page doesn't reload.
  const navigateTo = (to: string) => act(async () => navigate?.(to));
  return { user, ...result, location: () => currentLocation, navigateTo };
}
