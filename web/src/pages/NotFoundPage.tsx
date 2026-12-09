import { Link } from 'react-router';

export function NotFoundPage() {
  return (
    <>
      <h1 className="text-xl font-semibold">Page not found</h1>
      <p className="mt-2">
        There&apos;s nothing at this address.{' '}
        <Link to="/reviews" className="text-blue-800 underline">
          Go to my reviews
        </Link>
        .
      </p>
    </>
  );
}
