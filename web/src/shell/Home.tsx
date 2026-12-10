import { Navigate } from 'react-router';
import { useMe } from '../auth/session';

/** The start page: auditors follow campaigns; everyone else starts with their own reviews. */
export function Home() {
  const { data: me } = useMe();
  return <Navigate to={me?.role === 'auditor' ? '/campaigns' : '/reviews'} replace />;
}
