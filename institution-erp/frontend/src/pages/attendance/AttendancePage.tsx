import React from 'react';
import { useAuth } from '../../store/authContext';
import { HodAttendancePage } from './HodAttendancePage';
import { MarkAttendancePage } from './MarkAttendancePage';

/** HOD views attendance (students by class, and teachers); teachers mark their classes. */
export const AttendancePage: React.FC = () => {
  const { hasRole } = useAuth();
  return hasRole('HOD') ? <HodAttendancePage /> : <MarkAttendancePage />;
};

export default AttendancePage;
