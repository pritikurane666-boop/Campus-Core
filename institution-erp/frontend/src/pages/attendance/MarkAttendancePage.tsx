import React, { useState, useEffect, useMemo, useRef } from 'react';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { attendanceApi, studentsApi } from '../../api/endpoints';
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
  Eye,
  BookOpen,
} from 'lucide-react';
import { Skeleton } from '../../components/common/Skeleton';
import { getErrorMessage } from '../../utils/errorMessage';
import { toast } from '../../utils/feedback';
import { formatDate, plural, sortByRoll } from '../../utils/format';
import type { AttendanceStatusName, TeacherLecture } from '../../types';

type MarkStatus = AttendanceStatusName | 'Unmarked';

interface RollRow {
  studentId: string;
  rollNumber: string;
  studentName: string;
  status: MarkStatus;
  remarks: string;
}

const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

const WEEKDAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
/** Weekday of a yyyy-mm-dd date, read as a calendar date (no timezone shift). */
const weekdayOf = (iso: string) => WEEKDAYS[new Date(`${iso}T00:00:00Z`).getUTCDay()];
const lectureLabel = (l: TeacherLecture) => `Lecture ${l.periodNumber} · ${l.subjectName} · ${l.className}`;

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
  // A dashboard link can open a lecture (?lecture=) or the first lecture of a class (?classId=).
  const linkedLectureId = searchParams.get('lecture') || '';
  const linkedClassId = searchParams.get('classId') || '';

  // Same "today" the server uses for its same-day rule (UTC date).
  const [todayIso] = useState(() => new Date().toISOString().slice(0, 10));
  const [selectedDate, setSelectedDate] = useState(todayIso);
  const [selectedLectureId, setSelectedLectureId] = useState(linkedLectureId);
  const [viewStyle, setViewStyle] = useState<'cards' | 'table'>('cards');
  const [isEditing, setIsEditing] = useState(false);
  const [attendanceRecords, setAttendanceRecords] = useState<RollRow[]>([]);
  // Attendance can only be marked or changed on the same day; earlier days are view only.
  const isPastDate = selectedDate < todayIso;

  // The teacher's own lectures that day, straight from the timetable.
  const { data: lectures, isLoading: isLecturesLoading } = useQuery({
    queryKey: ['my-lectures', selectedDate],
    queryFn: () => attendanceApi.getMyLectures(selectedDate),
  });

  useEffect(() => {
    if (!lectures) return;
    if (selectedLectureId && lectures.some((l) => l.timetableEntryId === selectedLectureId)) return;
    if (lectures.length === 0) {
      if (selectedLectureId) setSelectedLectureId('');
      return;
    }
    // Open the linked class's lecture, else the first lecture still to be marked, else the first one.
    const pool = linkedClassId ? lectures.filter((l) => l.classRoomId === linkedClassId) : [];
    const candidates = pool.length > 0 ? pool : lectures;
    setSelectedLectureId((candidates.find((l) => !l.isMarked) ?? candidates[0]).timetableEntryId);
  }, [lectures, selectedLectureId, linkedClassId]);

  const selectedLecture = lectures?.find((l) => l.timetableEntryId === selectedLectureId);
  const selectedClassId = selectedLecture?.classRoomId ?? '';

  const { data: studentsData, isLoading: isStudentsLoading } = useQuery({
    queryKey: ['students-class-att', selectedClassId],
    queryFn: () => studentsApi.getList({ classId: selectedClassId, pageSize: 100 }),
    enabled: !!selectedClassId,
  });

  const { data: existingAttendance } = useQuery({
    queryKey: ['attendance-existing', selectedClassId, selectedDate, selectedLectureId],
    queryFn: () => attendanceApi.getClass(selectedClassId, selectedDate, { timetableEntryId: selectedLectureId }),
    enabled: !!selectedClassId && !!selectedLectureId,
  });

  const savedRecords = (existingAttendance?.records ?? []).filter((r) => r.id && r.id !== EMPTY_GUID);
  const isAlreadyMarked = Boolean(existingAttendance?.isMarked || savedRecords.length > 0);

  useEffect(() => {
    setIsEditing(false);
  }, [selectedLectureId, selectedDate]);

  /** The roll as last saved; students with no saved record start unmarked (never silently Present). */
  const buildRoll = (): RollRow[] =>
    sortByRoll(studentsData?.items ?? []).map((s) => {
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
    if (!selectedLectureId) {
      setAttendanceRecords([]);
      return;
    }
    if (!studentsData?.items) return;
    setAttendanceRecords(buildRoll());
    // buildRoll only reads the two query results listed here.
  }, [studentsData, existingAttendance, selectedLectureId]);

  const markMutation = useMutation({
    mutationFn: (data: Parameters<typeof attendanceApi.mark>[0]) => attendanceApi.mark(data),
    onSuccess: (_res, sent) => {
      queryClient.invalidateQueries({ queryKey: ['admin-dashboard'] });
      queryClient.invalidateQueries({ queryKey: ['teacher-dashboard'] });
      queryClient.invalidateQueries({ queryKey: ['attendance-existing', selectedClassId, selectedDate, selectedLectureId] });
      queryClient.invalidateQueries({ queryKey: ['my-lectures'] });
      queryClient.invalidateQueries({ queryKey: ['attendance-overview'] });
      // The API notifies only students who are newly marked absent.
      const notified = sent.records.filter(
        (r) => r.status === 'Absent' && savedRecords.find((s) => s.studentId === r.studentId)?.status !== 'Absent'
      ).length;
      const what = selectedLecture ? `Lecture ${selectedLecture.periodNumber} (${selectedLecture.subjectName})` : 'Attendance';
      const base = isAlreadyMarked ? `${what} updated.` : `${what} saved.`;
      const message =
        notified > 0 ? `${base} ${plural(notified, 'absent student')} will get an absence notice.` : base;
      toast.success(message);
      setIsEditing(false);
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
    if (isPastDate) return;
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
    if (isPastDate) return;
    startEditingIfNeeded();
    setAttendanceRecords((prev) => prev.map((r) => (r.studentId === studentId ? { ...r, status } : r)));
  };

  const updateStudentRemarks = (studentId: string, remarks: string) => {
    if (isPastDate) return;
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
    if (!selectedLecture) return;
    markMutation.mutate({
      classRoomId: selectedClassId,
      date: selectedDate,
      timetableEntryId: selectedLecture.timetableEntryId,
      records: attendanceRecords.map((r) => ({
        studentId: r.studentId,
        status: r.status,
        remarks: r.remarks.trim() || undefined,
      })),
    });
  };

  const canEdit = !isPastDate && (!isAlreadyMarked || isEditing);
  const showSaveBar = canEdit && totalCount > 0;

  // Keep toasts above the sticky save bar on phones (FeedbackHost reads --toast-offset).
  const saveBarRef = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    const root = document.documentElement;
    const el = saveBarRef.current;
    if (!showSaveBar || !el) {
      root.style.removeProperty('--toast-offset');
      return;
    }
    const update = () => root.style.setProperty('--toast-offset', `${el.offsetHeight}px`);
    update();
    const ro = new ResizeObserver(update);
    ro.observe(el);
    return () => {
      ro.disconnect();
      root.style.removeProperty('--toast-offset');
    };
  }, [showSaveBar]);

  return (
    // Extra room at the bottom on phones so a toast never sits over the last student.
    <div className={`space-y-5 ${showSaveBar ? 'pb-4' : 'pb-24 sm:pb-0'}`}>
      {/* Header */}
      <div className="flex flex-col justify-between gap-4 lg:flex-row lg:items-center">
        <div>
          <div className="flex flex-wrap items-center gap-2">
            <h1 className="text-2xl font-bold tracking-tight text-slate-900">
              {isPastDate ? 'Attendance' : isAlreadyMarked ? (isEditing ? 'Edit attendance' : 'Attendance') : 'Mark attendance'}
            </h1>
            {isPastDate ? (
              <span className="rounded-full border border-slate-200 bg-slate-100 px-2.5 py-0.5 text-xs font-bold text-slate-700 flex items-center gap-1">
                <Eye className="w-3.5 h-3.5" /> View only
              </span>
            ) : isAlreadyMarked && (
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
            {isPastDate
              ? `Showing ${formatDate(selectedDate)}. Past days are view only: attendance can be marked or changed only on the same day.`
              : isAlreadyMarked
              ? isEditing
                ? 'Change any student, then tap Update attendance at the bottom.'
                : "This lecture's attendance is saved. To change it, tap the Edit attendance button."
              : 'Pick a lecture from your timetable, then tap a student to mark them Present; tap again for Absent. Use the List view for Late or Leave.'}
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

          {isPastDate ? null : isAlreadyMarked && !isEditing ? (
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
                {!(unmarkedCount > 0 && markedCount > 0) && (
                <button
                  type="button"
                  onClick={() => setAll('Present')}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-emerald-300 bg-emerald-50 px-3 py-2 text-xs font-bold text-emerald-800 hover:bg-emerald-100 transition"
                >
                  <CheckCheck className="h-4 w-4 text-emerald-600" />
                  All present
                </button>
                )}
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

      {isPastDate && (
        <div role="note" className="flex items-start gap-2 rounded-xl border border-slate-200 bg-slate-50 p-4 text-sm text-slate-700">
          <Eye className="h-5 w-5 shrink-0 text-slate-500" />
          <span>
            This is a past day, shown for reference only.{' '}
            <button type="button" onClick={() => setSelectedDate(todayIso)} className="font-semibold text-indigo-700 underline hover:text-indigo-800">
              Go to today
            </button>{' '}
            to mark attendance.
          </span>
        </div>
      )}

      {/* The day's lectures from the teacher's timetable */}
      <section aria-labelledby="att-lectures" className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm">
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <h2 id="att-lectures" className="text-sm font-bold text-slate-900">
            Your lectures on {weekdayOf(selectedDate)}, {formatDate(selectedDate)}
          </h2>
          {lectures && lectures.length > 0 && (
            <p className="text-xs text-slate-500">
              {lectures.filter((l) => l.isMarked).length} of {plural(lectures.length, 'lecture')} marked
            </p>
          )}
        </div>
        {isLecturesLoading ? (
          <div className="mt-3 flex gap-2">
            {Array.from({ length: 3 }).map((_, i) => (
              <Skeleton key={i} className="h-20 w-44 rounded-lg" />
            ))}
          </div>
        ) : lectures && lectures.length > 0 ? (
          <div className="mt-3 flex gap-2 overflow-x-auto pb-1" role="radiogroup" aria-label="Lecture">
            {lectures.map((l) => {
              const active = l.timetableEntryId === selectedLectureId;
              return (
                <button
                  key={l.timetableEntryId}
                  type="button"
                  role="radio"
                  aria-checked={active}
                  aria-label={`${lectureLabel(l)}, ${l.startTime} to ${l.endTime}: ${l.isMarked ? 'marked' : 'not marked'}`}
                  onClick={() => setSelectedLectureId(l.timetableEntryId)}
                  className={`min-w-[11rem] shrink-0 rounded-lg border-2 p-3 text-left transition focus:outline-none focus-visible:ring-4 focus-visible:ring-indigo-300 ${
                    active ? 'border-indigo-600 bg-indigo-50' : 'border-slate-200 bg-white hover:border-indigo-300'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-[11px] font-bold uppercase tracking-wide text-indigo-700">Lecture {l.periodNumber}</span>
                    {l.isMarked ? (
                      <span className="inline-flex items-center gap-0.5 rounded-full bg-emerald-100 px-1.5 py-0.5 text-[10px] font-bold text-emerald-800">
                        <CheckCircle2 className="h-3 w-3" /> Marked
                      </span>
                    ) : (
                      <span className="rounded-full bg-amber-100 px-1.5 py-0.5 text-[10px] font-bold text-amber-800">To mark</span>
                    )}
                  </div>
                  <p className="mt-1 text-sm font-bold text-slate-900 truncate">{l.subjectName}</p>
                  <p className="text-xs font-semibold text-slate-700 truncate">{l.className}</p>
                  <p className="mt-0.5 text-[11px] text-slate-500">
                    {l.startTime}–{l.endTime}
                    {l.roomNumber ? ` · Room ${l.roomNumber}` : ''}
                  </p>
                </button>
              );
            })}
          </div>
        ) : (
          <div className="mt-3 flex items-start gap-2 rounded-lg border border-dashed border-slate-200 bg-slate-50 p-4 text-sm text-slate-600">
            <BookOpen className="h-5 w-5 shrink-0 text-slate-400" />
            <span>
              You have no lectures on {weekdayOf(selectedDate)} in the timetable. Attendance is marked lecture by lecture, so ask
              the HOD to add your lectures to the timetable if this looks wrong.
            </span>
          </div>
        )}
      </section>

      {/* Date and counts */}
      <div className="grid grid-cols-1 gap-4 rounded-xl border border-slate-200 bg-white p-4 lg:grid-cols-3 shadow-sm">
        <div>
          <label htmlFor="att-date" className="block text-xs font-semibold text-slate-700">Date</label>
          <input
            id="att-date"
            type="date"
            value={selectedDate}
            max={todayIso}
            aria-describedby="att-date-help"
            onChange={(e) => e.target.value && setSelectedDate(e.target.value > todayIso ? todayIso : e.target.value)}
            className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-sm font-semibold text-slate-800 focus:border-indigo-500 focus:outline-none"
          />
          <p id="att-date-help" className="mt-1 text-[11px] text-slate-500">
            Mark today only. Earlier days open view only.
          </p>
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
                  disabled={isPastDate}
                  aria-label={`${rec.studentName}, roll ${rec.rollNumber}: ${style ? style.label : 'not marked'}.${isPastDate ? '' : ' Tap to change.'}`}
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
          selectedLecture && <EmptyRoll className={selectedLecture.className} />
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
                      disabled={isPastDate}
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
                  readOnly={isPastDate}
                  onChange={(e) => updateStudentRemarks(rec.studentId, e.target.value)}
                  className="w-full md:flex-1 rounded-md border border-slate-200 px-2.5 py-1.5 text-xs text-slate-700 focus:border-indigo-500 focus:outline-none"
                />
              </div>
            ))
          ) : (
            selectedLecture && <EmptyRoll className={selectedLecture.className} />
          )}
        </div>
      )}

      {/* Save bar: sticks to the bottom of the screen so it is always reachable on phones */}
      {showSaveBar && (
        <div ref={saveBarRef} className="sticky bottom-0 z-20 -mx-4 sm:mx-0 border-t sm:border border-slate-200 bg-white/95 backdrop-blur px-4 py-3 sm:rounded-xl shadow-[0_-4px_12px_rgba(15,23,42,0.06)] flex flex-col sm:flex-row sm:items-center gap-3">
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
            {unmarkedCount > 0 && markedCount > 0 && (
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
