import React, { useState, useEffect, useMemo } from 'react';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { attendanceApi, academicApi, studentsApi } from '../../api/endpoints';
import {
  CheckCircle2,
  XCircle,
  CheckCheck,
  Save,
  Users,
  RotateCcw,
  LayoutGrid,
  List,
  Pencil,
  X,
  Clock,
  CalendarOff,
  AlertCircle,
} from 'lucide-react';
import { Skeleton } from '../../components/common/Skeleton';
import { getErrorMessage } from '../../utils/errorMessage';
import { toast } from '../../utils/feedback';
import { classOptionLabel, plural, sortClasses } from '../../utils/format';
import type { AttendanceStatusName } from '../../types';

type MarkStatus = AttendanceStatusName | 'Unmarked';

interface RollRow {
  studentId: string;
  rollNumber: string;
  studentName: string;
  status: MarkStatus;
  remarks: string;
}

const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

/** Look of each status, shared by the cards, the list buttons and the counts. */
const STATUS_STYLE: Record<AttendanceStatusName, { label: string; card: string; button: string; icon: React.ElementType }> = {
  Present: {
    label: 'Present',
    card: 'bg-emerald-600 text-white border-emerald-700 ring-2 ring-emerald-300',
    button: 'bg-emerald-600 text-white',
    icon: CheckCircle2,
  },
  Absent: {
    label: 'Absent',
    card: 'bg-rose-600 text-white border-rose-700 ring-2 ring-rose-300',
    button: 'bg-rose-600 text-white',
    icon: XCircle,
  },
  Late: {
    label: 'Late',
    card: 'bg-amber-500 text-white border-amber-600 ring-2 ring-amber-200',
    button: 'bg-amber-500 text-white',
    icon: Clock,
  },
  Leave: {
    label: 'Leave',
    card: 'bg-sky-600 text-white border-sky-700 ring-2 ring-sky-200',
    button: 'bg-sky-600 text-white',
    icon: CalendarOff,
  },
};

const STATUSES: AttendanceStatusName[] = ['Present', 'Absent', 'Late', 'Leave'];

export const MarkAttendancePage: React.FC = () => {
  const queryClient = useQueryClient();
  const [searchParams] = useSearchParams();
  const initialClassId = searchParams.get('classId') || '';

  const [selectedClassId, setSelectedClassId] = useState(initialClassId);
  const [todayIso] = useState(() => new Date().toISOString().slice(0, 10));
  const [selectedDate, setSelectedDate] = useState(todayIso);
  const [viewStyle, setViewStyle] = useState<'cards' | 'table'>('cards');
  const [isEditing, setIsEditing] = useState(false);
  const [attendanceRecords, setAttendanceRecords] = useState<RollRow[]>([]);
  const [successMessage, setSuccessMessage] = useState<string | null>(null);

  // Teachers only get the classes they teach from the API.
  const { data: rawClasses } = useQuery({
    queryKey: ['classes-list'],
    queryFn: academicApi.getClasses,
  });
  const classes = useMemo(() => sortClasses(rawClasses), [rawClasses]);

  useEffect(() => {
    if (classes.length > 0 && !selectedClassId) {
      setSelectedClassId(classes[0].id);
    }
  }, [classes, selectedClassId]);

  const { data: studentsData, isLoading: isStudentsLoading } = useQuery({
    queryKey: ['students-class-att', selectedClassId],
    queryFn: () => studentsApi.getList({ classId: selectedClassId, pageSize: 100 }),
    enabled: !!selectedClassId,
  });

  const { data: existingAttendance } = useQuery({
    queryKey: ['attendance-existing', selectedClassId, selectedDate],
    queryFn: () => attendanceApi.getClass(selectedClassId, selectedDate),
    enabled: !!selectedClassId,
  });

  const savedRecords = (existingAttendance?.records ?? []).filter((r) => r.id && r.id !== EMPTY_GUID);
  const isAlreadyMarked = Boolean(existingAttendance?.isMarked || savedRecords.length > 0);

  useEffect(() => {
    setIsEditing(false);
  }, [selectedClassId, selectedDate]);

  /** The roll as last saved; students with no saved record start unmarked (never silently Present). */
  const buildRoll = (): RollRow[] =>
    (studentsData?.items ?? []).map((s) => {
      const existing = savedRecords.find((r) => r.studentId === s.id);
      return {
        studentId: s.id,
        rollNumber: s.rollNumber,
        studentName: s.fullName,
        status: (existing?.status as AttendanceStatusName | undefined) ?? 'Unmarked',
        remarks: existing?.remarks || '',
      };
    });

  useEffect(() => {
    if (!studentsData?.items) return;
    setAttendanceRecords(buildRoll());
    // buildRoll only reads the two query results listed here.
  }, [studentsData, existingAttendance]);

  const markMutation = useMutation({
    mutationFn: (data: Parameters<typeof attendanceApi.mark>[0]) => attendanceApi.mark(data),
    onSuccess: (_res, sent) => {
      queryClient.invalidateQueries({ queryKey: ['admin-dashboard'] });
      queryClient.invalidateQueries({ queryKey: ['teacher-dashboard'] });
      queryClient.invalidateQueries({ queryKey: ['attendance-existing', selectedClassId, selectedDate] });
      queryClient.invalidateQueries({ queryKey: ['attendance-overview'] });
      // The API notifies only students who are newly marked absent.
      const notified = sent.records.filter(
        (r) => r.status === 'Absent' && savedRecords.find((s) => s.studentId === r.studentId)?.status !== 'Absent'
      ).length;
      const base = isAlreadyMarked ? 'Attendance updated.' : 'Attendance saved.';
      const message =
        notified > 0 ? `${base} ${plural(notified, 'absent student')} will get an absence notice.` : base;
      setSuccessMessage(message);
      toast.success(message);
      setIsEditing(false);
      setTimeout(() => setSuccessMessage(null), 6000);
    },
    onError: (err: unknown) => {
      toast.error(`Attendance was not saved. ${getErrorMessage(err)}`);
    },
  });

  const startEditingIfNeeded = () => {
    if (isAlreadyMarked && !isEditing) setIsEditing(true);
  };

  const handleCancelEdit = () => {
    setAttendanceRecords(buildRoll());
    setIsEditing(false);
  };

  // Tapping a card: unmarked -> Present -> Absent -> Present. Late / Leave are set in the list view.
  const handleCardClick = (studentId: string) => {
    startEditingIfNeeded();
    setAttendanceRecords((prev) =>
      prev.map((r) =>
        r.studentId !== studentId ? r : { ...r, status: r.status === 'Present' ? 'Absent' : 'Present' }
      )
    );
  };

  const setAll = (status: MarkStatus) => {
    startEditingIfNeeded();
    setAttendanceRecords((prev) => prev.map((r) => ({ ...r, status })));
  };

  const markRestPresent = () => {
    setAttendanceRecords((prev) => prev.map((r) => (r.status === 'Unmarked' ? { ...r, status: 'Present' } : r)));
  };

  const updateStudentStatus = (studentId: string, status: MarkStatus) => {
    startEditingIfNeeded();
    setAttendanceRecords((prev) => prev.map((r) => (r.studentId === studentId ? { ...r, status } : r)));
  };

  const updateStudentRemarks = (studentId: string, remarks: string) => {
    startEditingIfNeeded();
    setAttendanceRecords((prev) => prev.map((r) => (r.studentId === studentId ? { ...r, remarks } : r)));
  };

  const presentCount = attendanceRecords.filter((r) => r.status === 'Present').length;
  const lateCount = attendanceRecords.filter((r) => r.status === 'Late').length;
  const absentCount = attendanceRecords.filter((r) => r.status === 'Absent').length;
  const leaveCount = attendanceRecords.filter((r) => r.status === 'Leave').length;
  const unmarkedCount = attendanceRecords.filter((r) => r.status === 'Unmarked').length;
  const totalCount = attendanceRecords.length;
  const markedCount = totalCount - unmarkedCount;
  // Same rule as the API: (Present + Late) out of the students who have been marked.
  const turnoutPct = markedCount > 0 ? Math.round(((presentCount + lateCount) / markedCount) * 100) : null;

  const handleSave = () => {
    if (unmarkedCount > 0) {
      toast.error(`${unmarkedCount} of ${totalCount} students are not marked yet.`);
      return;
    }
    markMutation.mutate({
      classRoomId: selectedClassId,
      date: selectedDate,
      records: attendanceRecords.map((r) => ({
        studentId: r.studentId,
        status: r.status,
        remarks: r.remarks.trim() || undefined,
      })),
    });
  };

  const selectedClass = classes.find((c) => c.id === selectedClassId);
  const canEdit = !isAlreadyMarked || isEditing;
  const showSaveBar = canEdit && totalCount > 0;

  return (
    <div className={`space-y-5 ${showSaveBar ? 'pb-4' : ''}`}>
      {/* Header */}
      <div className="flex flex-col justify-between gap-4 lg:flex-row lg:items-center">
        <div>
          <div className="flex flex-wrap items-center gap-2">
            <h1 className="text-2xl font-bold tracking-tight text-slate-900">
              {isAlreadyMarked ? (isEditing ? 'Edit attendance' : 'Attendance') : 'Mark attendance'}
            </h1>
            {isAlreadyMarked && (
              <span
                className={`rounded-full border px-2.5 py-0.5 text-xs font-bold flex items-center gap-1 ${
                  isEditing ? 'bg-amber-100 border-amber-200 text-amber-800' : 'bg-emerald-100 border-emerald-200 text-emerald-800'
                }`}
              >
                {isEditing ? (
                  <>
                    <Pencil className="w-3.5 h-3.5 text-amber-600" /> Editing
                  </>
                ) : (
                  <>
                    <CheckCircle2 className="w-3.5 h-3.5 text-emerald-600" /> Saved
                  </>
                )}
              </span>
            )}
          </div>
          <p className="text-sm text-slate-500">
            {isAlreadyMarked
              ? isEditing
                ? 'Change any student, then tap Update attendance at the bottom.'
                : 'Attendance for this day is saved. Tap Edit attendance to make changes.'
              : 'Tap a student to mark them Present; tap again for Absent. Use the List view for Late or Leave.'}
          </p>
        </div>
        <div className="flex items-center gap-2 flex-wrap">
          <div className="flex items-center rounded-lg bg-slate-100 p-1 border border-slate-200" role="group" aria-label="View">
            <button
              type="button"
              onClick={() => setViewStyle('cards')}
              aria-pressed={viewStyle === 'cards'}
              className={`flex items-center gap-1 rounded-md px-2.5 py-1.5 text-xs font-bold transition ${
                viewStyle === 'cards' ? 'bg-white text-indigo-700 shadow-sm' : 'text-slate-600 hover:text-slate-900'
              }`}
            >
              <LayoutGrid className="h-3.5 w-3.5" />
              Cards
            </button>
            <button
              type="button"
              onClick={() => setViewStyle('table')}
              aria-pressed={viewStyle === 'table'}
              className={`flex items-center gap-1 rounded-md px-2.5 py-1.5 text-xs font-bold transition ${
                viewStyle === 'table' ? 'bg-white text-indigo-700 shadow-sm' : 'text-slate-600 hover:text-slate-900'
              }`}
            >
              <List className="h-3.5 w-3.5" />
              List
            </button>
          </div>

          {isAlreadyMarked && !isEditing ? (
            <button
              type="button"
              onClick={() => setIsEditing(true)}
              className="inline-flex items-center gap-2 rounded-xl bg-indigo-600 px-4 py-2.5 text-xs font-bold text-white shadow-sm hover:bg-indigo-700 transition"
            >
              <Pencil className="h-4 w-4" />
              Edit attendance
            </button>
          ) : (
            totalCount > 0 && (
              <>
                <button
                  type="button"
                  onClick={() => setAll('Present')}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-emerald-300 bg-emerald-50 px-3 py-2 text-xs font-bold text-emerald-800 hover:bg-emerald-100 transition"
                >
                  <CheckCheck className="h-4 w-4 text-emerald-600" />
                  All present
                </button>
                <button
                  type="button"
                  onClick={() => setAll('Absent')}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-rose-300 bg-rose-50 px-3 py-2 text-xs font-bold text-rose-800 hover:bg-rose-100 transition"
                >
                  <XCircle className="h-4 w-4 text-rose-600" />
                  All absent
                </button>
                {!isEditing && (
                  <button
                    type="button"
                    onClick={() => setAll('Unmarked')}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-2 text-xs font-semibold text-slate-700 hover:bg-slate-50 transition"
                  >
                    <RotateCcw className="h-3.5 w-3.5 text-slate-500" />
                    Clear
                  </button>
                )}
              </>
            )
          )}
        </div>
      </div>

      {successMessage && (
        <div role="status" className="flex items-center gap-2 rounded-xl border border-emerald-200 bg-emerald-50 p-4 text-sm font-medium text-emerald-800">
          <CheckCircle2 className="h-5 w-5 text-emerald-600 shrink-0" />
          <span>{successMessage}</span>
        </div>
      )}

      {/* Class, date and counts */}
      <div className="grid grid-cols-1 gap-4 rounded-xl border border-slate-200 bg-white p-4 lg:grid-cols-4 shadow-sm">
        <div>
          <label htmlFor="att-class" className="block text-xs font-semibold text-slate-700">Class</label>
          <select
            id="att-class"
            value={selectedClassId}
            onChange={(e) => setSelectedClassId(e.target.value)}
            className="mt-1 w-full rounded-lg border border-slate-300 bg-white p-2 text-sm font-semibold text-slate-800 focus:border-indigo-500 focus:outline-none"
          >
            {classes.length === 0 && <option value="">No classes assigned to you</option>}
            {classes.map((c) => (
              <option key={c.id} value={c.id}>
                {classOptionLabel(c)}
              </option>
            ))}
          </select>
        </div>

        <div>
          <label htmlFor="att-date" className="block text-xs font-semibold text-slate-700">Date</label>
          <input
            id="att-date"
            type="date"
            value={selectedDate}
            max={todayIso}
            onChange={(e) => setSelectedDate(e.target.value)}
            className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-sm font-semibold text-slate-800 focus:border-indigo-500 focus:outline-none"
          />
        </div>

        <dl className="lg:col-span-2 grid grid-cols-3 sm:grid-cols-6 gap-2 rounded-lg bg-slate-50 p-3 border border-slate-100 text-center">
          <div>
            <dt className="text-[11px] font-semibold text-slate-500">Students</dt>
            <dd className="text-base font-bold text-slate-900">{totalCount}</dd>
          </div>
          <div>
            <dt className="text-[11px] font-semibold text-emerald-700">Present</dt>
            <dd className="text-base font-bold text-emerald-700">{presentCount}</dd>
          </div>
          <div>
            <dt className="text-[11px] font-semibold text-amber-700">Late</dt>
            <dd className="text-base font-bold text-amber-700">{lateCount}</dd>
          </div>
          <div>
            <dt className="text-[11px] font-semibold text-rose-700">Absent</dt>
            <dd className="text-base font-bold text-rose-700">{absentCount}</dd>
          </div>
          <div>
            <dt className="text-[11px] font-semibold text-sky-700">Leave</dt>
            <dd className="text-base font-bold text-sky-700">{leaveCount}</dd>
          </div>
          <div>
            <dt className="text-[11px] font-semibold text-indigo-700">Turnout</dt>
            <dd className="text-base font-bold text-indigo-700">{turnoutPct === null ? '–' : `${turnoutPct}%`}</dd>
          </div>
        </dl>
      </div>

      {/* Roll */}
      {viewStyle === 'cards' ? (
        isStudentsLoading ? (
          <div className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 xl:grid-cols-6 gap-3">
            {Array.from({ length: 12 }).map((_, i) => (
              <div key={i} className="rounded-xl p-4 bg-white border-2 border-slate-200 space-y-3">
                <Skeleton className="h-5 w-12 rounded" />
                <Skeleton className="h-4 w-24" />
                <Skeleton className="h-6 w-full rounded-md" />
              </div>
            ))}
          </div>
        ) : totalCount > 0 ? (
          <div className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 xl:grid-cols-6 gap-3">
            {attendanceRecords.map((rec) => {
              const style = rec.status === 'Unmarked' ? null : STATUS_STYLE[rec.status];
              const Icon = style?.icon;
              return (
                <button
                  type="button"
                  key={rec.studentId}
                  onClick={() => handleCardClick(rec.studentId)}
                  aria-label={`${rec.studentName}, roll ${rec.rollNumber}: ${style ? style.label : 'not marked'}. Tap to change.`}
                  className={`flex flex-col justify-between rounded-xl border-2 p-3.5 text-left transition-all duration-150 select-none active:scale-95 focus:outline-none focus-visible:ring-4 focus-visible:ring-indigo-300 ${
                    style ? style.card : 'bg-white text-slate-800 border-slate-200 hover:border-indigo-400'
                  }`}
                >
                  <div className="flex items-center justify-between">
                    <span
                      className={`font-mono text-xs font-bold px-2 py-0.5 rounded ${
                        style ? 'bg-white/20 text-white' : 'bg-slate-100 text-indigo-700 border border-slate-200'
                      }`}
                    >
                      {rec.rollNumber}
                    </span>
                    {Icon ? <Icon className="h-4 w-4" /> : <span className="h-3 w-3 rounded-full border-2 border-slate-300" />}
                  </div>
                  <span className={`my-2.5 text-sm font-bold leading-tight line-clamp-2 ${style ? 'text-white' : 'text-slate-900'}`}>
                    {rec.studentName}
                  </span>
                  <span
                    className={`block rounded-md px-2 py-1 text-center text-[11px] font-bold ${
                      style ? 'bg-white/20 text-white' : 'bg-slate-50 border border-dashed border-slate-300 text-slate-500'
                    }`}
                  >
                    {style ? style.label : 'Not marked'}
                  </span>
                </button>
              );
            })}
          </div>
        ) : (
          <EmptyRoll className={selectedClass ? classOptionLabel(selectedClass) : undefined} />
        )
      ) : (
        <div className="rounded-xl border border-slate-200 bg-white shadow-sm divide-y divide-slate-100">
          {isStudentsLoading ? (
            <p className="py-8 text-center text-sm text-slate-400">Loading students…</p>
          ) : totalCount > 0 ? (
            attendanceRecords.map((rec) => (
              <div key={rec.studentId} className="p-3 sm:px-4 flex flex-col gap-2 md:flex-row md:items-center md:gap-4">
                <div className="min-w-0 md:w-56 shrink-0">
                  <p className="font-semibold text-slate-900 text-sm truncate">{rec.studentName}</p>
                  <p className="font-mono text-xs text-slate-500">Roll {rec.rollNumber}</p>
                </div>
                <div className="grid grid-cols-4 gap-1 rounded-lg border border-slate-200 bg-white p-1 md:w-auto" role="group" aria-label={`Status for ${rec.studentName}`}>
                  {STATUSES.map((st) => (
                    <button
                      key={st}
                      type="button"
                      aria-pressed={rec.status === st}
                      onClick={() => updateStudentStatus(rec.studentId, st)}
                      className={`rounded px-2.5 py-1.5 text-xs font-semibold transition-colors ${
                        rec.status === st ? STATUS_STYLE[st].button : 'text-slate-600 hover:bg-slate-100'
                      }`}
                    >
                      {STATUS_STYLE[st].label}
                    </button>
                  ))}
                </div>
                <input
                  type="text"
                  aria-label={`Note for ${rec.studentName}`}
                  placeholder="Note (optional), e.g. doctor's appointment"
                  value={rec.remarks}
                  onChange={(e) => updateStudentRemarks(rec.studentId, e.target.value)}
                  className="w-full md:flex-1 rounded-md border border-slate-200 px-2.5 py-1.5 text-xs text-slate-700 focus:border-indigo-500 focus:outline-none"
                />
              </div>
            ))
          ) : (
            <EmptyRoll className={selectedClass ? classOptionLabel(selectedClass) : undefined} />
          )}
        </div>
      )}

      {/* Save bar: sticks to the bottom of the screen so it is always reachable on phones */}
      {showSaveBar && (
        <div className="sticky bottom-0 z-20 -mx-4 sm:mx-0 border-t sm:border border-slate-200 bg-white/95 backdrop-blur px-4 py-3 sm:rounded-xl shadow-[0_-4px_12px_rgba(15,23,42,0.06)] flex flex-col sm:flex-row sm:items-center gap-3">
          <div className="flex-1 text-sm" aria-live="polite">
            {unmarkedCount > 0 ? (
              <span className="flex items-center gap-1.5 font-semibold text-amber-700">
                <AlertCircle className="h-4 w-4 shrink-0" />
                {unmarkedCount} of {totalCount} not marked
              </span>
            ) : (
              <span className="flex items-center gap-1.5 font-semibold text-emerald-700">
                <CheckCircle2 className="h-4 w-4 shrink-0" />
                All {plural(totalCount, 'student')} marked
                {absentCount > 0 && <span className="font-normal text-slate-600">· {absentCount} absent</span>}
              </span>
            )}
          </div>
          <div className="flex flex-wrap gap-2">
            {isEditing && (
              <button
                type="button"
                onClick={handleCancelEdit}
                className="inline-flex flex-1 sm:flex-none items-center justify-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-2.5 text-sm font-semibold text-slate-700 hover:bg-slate-50"
              >
                <X className="h-4 w-4" />
                Cancel
              </button>
            )}
            {unmarkedCount > 0 && (
              <button
                type="button"
                onClick={markRestPresent}
                className="inline-flex flex-1 sm:flex-none items-center justify-center gap-1.5 rounded-lg border border-emerald-300 bg-emerald-50 px-3 py-2.5 text-sm font-bold text-emerald-800 hover:bg-emerald-100"
              >
                <CheckCheck className="h-4 w-4" />
                Mark rest present
              </button>
            )}
            <button
              type="button"
              onClick={handleSave}
              disabled={markMutation.isPending || unmarkedCount > 0}
              title={unmarkedCount > 0 ? 'Mark every student first' : undefined}
              className="inline-flex flex-1 sm:flex-none items-center justify-center gap-1.5 rounded-lg bg-indigo-600 px-5 py-2.5 text-sm font-bold text-white shadow-sm hover:bg-indigo-700 disabled:opacity-50 disabled:cursor-not-allowed"
            >
              <Save className="h-4 w-4" />
              {markMutation.isPending ? 'Saving…' : isEditing ? 'Update attendance' : 'Save attendance'}
            </button>
          </div>
        </div>
      )}
    </div>
  );
};

const EmptyRoll: React.FC<{ className?: string }> = ({ className }) => (
  <div className="rounded-xl border border-dashed border-slate-200 bg-white p-12 text-center text-slate-400">
    <Users className="mx-auto h-8 w-8 text-slate-300 mb-2" />
    <p className="font-semibold text-slate-700">No students in this class yet.</p>
    {className && <p className="text-xs text-slate-400">Students appear here once they are added to {className}.</p>}
  </div>
);
