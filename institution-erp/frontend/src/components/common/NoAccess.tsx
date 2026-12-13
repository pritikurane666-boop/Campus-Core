import React from 'react';
import { Link } from 'react-router-dom';
import { Lock } from 'lucide-react';

/** Shown inside the app layout when someone opens a page their role cannot use. */
export const NoAccess: React.FC = () => (
  <div className="mx-auto max-w-md py-16 text-center">
    <div className="mx-auto flex h-14 w-14 items-center justify-center rounded-2xl bg-slate-100 text-slate-500">
      <Lock className="h-7 w-7" aria-hidden="true" />
    </div>
    <h1 className="mt-5 text-xl font-bold text-slate-900">You don't have access to this page</h1>
    <p className="mt-2 text-sm text-slate-500">
      This page is for other roles. If you think you should be able to see it, ask your HOD.
    </p>
    <Link
      to="/dashboard"
      className="mt-6 inline-flex items-center justify-center rounded-xl bg-indigo-600 px-5 py-2.5 text-sm font-semibold text-white shadow-sm hover:bg-indigo-700"
    >
      Back to my dashboard
    </Link>
  </div>
);

export default NoAccess;
