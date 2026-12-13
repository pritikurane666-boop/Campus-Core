import React, { useState } from 'react';
import { CalendarDays, ClipboardCheck, Eye } from 'lucide-react';
import { useAuth } from '../../store/authContext';
import { HodAttendancePage } from './HodAttendancePage';
import { MarkAttendancePage } from './MarkAttendancePage';

/**
 * Teachers mark attendance for their classes (only they can: the API requires a teacher
 * allocated to the class). HOD-only users get the college-wide view. Someone who is both
 * HOD and Teacher lands on marking and can switch to the college-wide view.
 */
export const AttendancePage: React.FC = () => {
  const { hasRole } = useAuth();
  const isTeacher = hasRole('Teacher');
  const isHod = hasRole('HOD');
  const [mode, setMode] = useState<'mark' | 'overview'>('mark');

  if (!isTeacher) return <HodAttendancePage />;
  if (!isHod) return <MarkAttendancePage />;

  const tab = (key: 'mark' | 'overview', label: string, Icon: React.ElementType) => (
    <button
      type="button"
      onClick={() => setMode(key)}
      aria-pressed={mode === key}
      className={`flex flex-1 items-center justify-center gap-1.5 rounded-md px-4 py-2 text-sm font-bold transition sm:flex-none ${
        mode === key ? 'bg-white text-indigo-700 shadow-sm' : 'text-slate-600 hover:text-slate-900'
      }`}
    >
      <Icon className="h-4 w-4" />
      {label}
    </button>
  );

  return (
    <div className="space-y-5">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        {mode === 'overview' ? (
          <h1 className="flex items-center gap-2 text-2xl font-bold tracking-tight text-slate-900">
            <CalendarDays className="h-6 w-6 text-indigo-600" /> Attendance
          </h1>
        ) : (
          <span className="sr-only">Attendance</span>
        )}
        <div className="flex rounded-lg border border-slate-200 bg-slate-100 p-1 sm:ml-auto" role="group" aria-label="Attendance mode">
          {tab('mark', 'Mark my classes', ClipboardCheck)}
          {tab('overview', 'College overview', Eye)}
        </div>
      </div>
      {mode === 'mark' ? <MarkAttendancePage /> : <HodAttendancePage embedded />}
    </div>
  );
};

export default AttendancePage;
