import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useState } from 'react';
import { BrowserRouter, Route, Routes } from 'react-router';
import { AccountPage } from './account/AccountPage';
import { ApprovalsPage } from './approvals/ApprovalsPage';
import { AuditPage } from './audit/AuditPage';
import { CampaignPage } from './campaigns/CampaignPage';
import { CampaignsPage } from './campaigns/CampaignsPage';
import { AcceptPage } from './invitations/AcceptPage';
import { NotFoundPage } from './pages/NotFoundPage';
import { SignInPage } from './pages/SignInPage';
import { PeoplePage } from './people/PeoplePage';
import { ReviewsPage } from './reviews/ReviewsPage';
import { RemediationsPage } from './remediations/RemediationsPage';
import { Home } from './shell/Home';
import { RequireRole } from './shell/RequireRole';
import { RequireSignedIn } from './shell/RequireSignedIn';
import { SystemPage } from './systems/SystemPage';
import { SystemsPage } from './systems/SystemsPage';
import { UsersPage } from './users/UsersPage';

export function AppRoutes() {
  return (
    <Routes>
      <Route path="/sign-in" element={<SignInPage />} />
      <Route path="/accept" element={<AcceptPage />} />
      <Route element={<RequireSignedIn />}>
        <Route index element={<Home />} />
        <Route path="/reviews" element={<ReviewsPage />} />
        <Route path="/remediations" element={<RemediationsPage />} />
        <Route path="/account" element={<AccountPage />} />
        <Route element={<RequireRole roles={['admin', 'auditor']} />}>
          <Route path="/systems" element={<SystemsPage />} />
          <Route path="/systems/:id" element={<SystemPage />} />
          <Route path="/campaigns" element={<CampaignsPage />} />
          <Route path="/campaigns/:id" element={<CampaignPage />} />
          <Route path="/approvals" element={<ApprovalsPage />} />
          <Route path="/people" element={<PeoplePage />} />
          <Route path="/audit" element={<AuditPage />} />
        </Route>
        <Route element={<RequireRole roles={['admin']} />}>
          <Route path="/users" element={<UsersPage />} />
        </Route>
        <Route path="*" element={<NotFoundPage />} />
      </Route>
    </Routes>
  );
}

export function newQueryClient() {
  // An API error is a real answer (404, 409), not a blip; retrying would only repeat it.
  return new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
}

export function App() {
  const [queryClient] = useState(newQueryClient);
  return (
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <AppRoutes />
      </BrowserRouter>
    </QueryClientProvider>
  );
}
