import { Link } from 'react-router';
import { formatTime } from '../format';
import type { Held } from './api';

/** Says an action hasn’t happened yet, so nobody reads the closed form as “done”. */
export function HeldNote({ held }: { held: Held }) {
  return (
    <p role="status" className="mt-2 rounded border border-amber-600 bg-amber-50 p-3">
      Nothing has changed yet: another Admin has to approve this by {formatTime(held.expiresAt)}. It’s on the{' '}
      <Link to="/approvals" className="text-blue-800 underline">
        Approvals page
      </Link>
      .
    </p>
  );
}
