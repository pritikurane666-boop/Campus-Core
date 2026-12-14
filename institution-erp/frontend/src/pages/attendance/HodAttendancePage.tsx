import React, { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { classOptionLabel, compareRoll, formatDate, plural, sortClasses } from '../../utils/format';
import { ArrowLeft, CalendarDays, CheckCircle2, Clock, Eye, GraduationCap, Users } from 'lucide-react';
import { academicApi, attendanceApi, teachersApi } from '../../api/endpoints';
import type { AttendanceStatusName, ClassAttendanceOverview } from '../../types';
import { Skeleton } from '../../components/common/Skeleton';
import { getErrorMessage } from '../../utils/errorMessage';

// Same "today" the server uses for the teachers' same-day rule (UTC date).
const todayIso = () => new Date().toISOString().slice(0, 10);
const daysAgoIso = (days: number) => {
  const d = new Date();
  d.setUTCDate(d.getUTCDate() - days);
  return d.toISOString().slice(0, 10);
};

const statusStyle: Record<AttendanceStatusName, string> = {
  Present: 'bg-emerald-100 text-emerald-800 border-emerald-200',
  Absent: 'bg-rose-100 text-rose-800 border-rose-200',
  Late: 'bg-amber-100 text-amber-800 border-amber-200',
  Leave: 'bg-sky-100 text-sky-800 border-sky-200',
};

const StatusPill: React.FC<{ status?: AttendanceStatusName | null }> = ({ status }) =>
  status ? (
    <span className={`inline-block rounded-full border px-2.5 py-0.5 text-[11px] font-bold ${statusStyle[status]}`}>{status}</span>
  ) : (
    <span className="inline-block rounded-full border border-slate-200 bg-slate-50 px-2.5 py-0.5 text-[11px] font-semibold text-slate-500">
      Not marked
    </span>
  );

const DateField: React.FC<{ label: string; value: string; onChange: (v: string) => void; max?: string; min?: string }> = ({
  label,
  value,
  onChange,
  max,
  min,
}) => (
  <label className="block">
    <span className="block text-xs font-semibold text-slate-700">{label}</span>
    <input
      type="date"
      value={value}
      max={max}
      min={min}
      onChange={(e) => e.target.value && onChange(e.target.value)}
      className="mt-1 w-full rounded-lg border border-slate-300 bg-white p-2 text-sm font-semibold text-slate-800 focus:border-indigo-500 focus:outline-none sm:w-44"
    />
  </label>
);

const ErrorBox: React.FC<{ error: unknown }> = ({ error }) => (
  <div className="rounded-xl border border-rose-200 bg-rose-50 p-4 text-sm text-rose-800">{getErrorMessage(error)}</div>
);

const Count: React.FC<{ label: string; value: number | string; tone: string }> = ({ label, value, tone }) => (
  <div className="text-center">
    <p className={`text-[10px] font-bold uppercase ${tone}`}>{label}</p>
    <p className="text-sm font-bold text-slate-900">{value}</p>
  </div>
);

/* ── Students: every class for a date ───────────────────────────────────── */

const ClassSheet: React.FC<{ cls: ClassAttendanceOverview; label: string; date: string; onBack: () => void }> = ({ cls, label, date, onBack }) => {
  const lectures = cls.lectures ?? [];
  // Open the first marked lecture, else the first one in the timetable.
  const [period, setPeriod] = useState<number | null>(
    () => (lectures.find((l) => l.isMarked) ?? lectures[0])?.periodNumber ?? null
  );
  const lecture = lectures.find((l) => l.periodNumber === period);
  const { data, isLoading, error } = useQuery({
    queryKey: ['attendance-sheet', cls.classRoomId, date, period],
    queryFn: () => attendanceApi.getClass(cls.classRoomId, date, { period: period ?? 0 }),
    enabled: period !== null,
  });

  return (
    <div className="space-y-4">
      <button
        type="button"
        onClick={onBack}
        className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 shadow-sm hover:bg-slate-50"
      >
        <ArrowLeft className="h-3.5 w-3.5" /> All classes
      </button>

      <div className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div>
            <h2 className="text-lg font-bold text-slate-900">{label}</h2>
            <p className="text-xs text-slate-500">
              {new Date(date + 'T00:00:00').toLocaleDateString('en-IN', { weekday: 'short' })}, {formatDate(date)}
              {' · '}
              {cls.lecturesMarked} of {plural(cls.lecturesScheduled, 'lecture')} marked
            </p>
          </div>
          <span className="inline-flex items-center gap-1 rounded-full border border-slate-200 bg-slate-50 px-2.5 py-0.5 text-[11px] font-semibold text-slate-600">
            <Eye className="h-3.5 w-3.5" /> View only
          </span>
        </div>
        {lectures.length > 0 && (
          <div className="mt-3 flex gap-2 overflow-x-auto pb-1" role="tablist" aria-label="Lectures">
            {lectures.map((l) => {
              const active = l.periodNumber === period;
              return (
                <button
                  key={l.periodNumber}
                  type="button"
                  role="tab"
                  aria-selected={active}
                  onClick={() => setPeriod(l.periodNumber)}
                  className={`min-w-[9.5rem] shrink-0 rounded-lg border-2 px-3 py-2 text-left transition ${
                    active ? 'border-indigo-600 bg-indigo-50' : 'border-slate-200 bg-white hover:border-indigo-300'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-[10px] font-bold uppercase text-indigo-700">
                      {l.periodNumber === 0 ? 'Whole day' : `Lecture ${l.periodNumber}`}
                    </span>
                    {l.isMarked ? (
                      <CheckCircle2 className="h-3.5 w-3.5 text-emerald-600" aria-label="Marked" />
                    ) : (
                      <Clock className="h-3.5 w-3.5 text-amber-600" aria-label="Not marked" />
                    )}
                  </div>
                  <p className="truncate text-xs font-bold text-slate-900">{l.subjectName}</p>
                  <p className="truncate text-[11px] text-slate-500">
                    {l.startTime && l.endTime ? `${l.startTime}–${l.endTime}` : ''}
                    {l.teacherName ? `${l.startTime ? ' · ' : ''}${l.teacherName}` : ''}
                  </p>
                </button>
              );
            })}
          </div>
        )}
        {lecture && (
          <div className="mt-3 grid grid-cols-5 gap-1 rounded-lg bg-slate-50 p-2">
            <Count label="Total" value={cls.totalStudents} tone="text-slate-500" />
            <Count label="Present" value={lecture.presentCount} tone="text-emerald-600" />
            <Count label="Absent" value={lecture.absentCount} tone="text-rose-600" />
            <Count label="Late" value={lecture.lateCount} tone="text-amber-600" />
            <Count label="Leave" value={lecture.leaveCount} tone="text-sky-600" />
          </div>
        )}
        {lecture?.markedBy && <p className="mt-2 text-[11px] text-slate-500">Marked by {lecture.markedBy}</p>}
      </div>

      {lectures.length === 0 ? (
        <div className="rounded-xl border border-dashed border-slate-200 p-10 text-center text-sm text-slate-500">
          This class has no lectures in the timetable on this day, so there is no attendance to mark.
        </div>
      ) : error ? (
        <ErrorBox error={error} />
      ) : isLoading ? (
        <div className="space-y-2">
          {Array.from({ length: 6 }).map((_, i) => (
            <Skeleton key={i} className="h-12 w-full rounded-lg" />
          ))}
        </div>
      ) : !data || data.records.length === 0 ? (
        <div className="rounded-xl border border-dashed border-slate-200 p-10 text-center text-sm text-slate-500">
          No active students in this class.
        </div>
      ) : (
        <>
          {!data.isMarked ? (
            <div className="rounded-xl border border-amber-200 bg-amber-50 px-4 py-3 text-xs text-amber-900">
              {lecture?.teacherName ?? 'The teacher'} has not marked attendance for this lecture yet.
            </div>
          ) : lecture && lecture.markedCount < cls.totalStudents ? (
            <div className="rounded-xl border border-amber-200 bg-amber-50 px-4 py-3 text-xs text-amber-900">
              Partly marked: {lecture.markedCount} of {cls.totalStudents} students have attendance for this lecture.
            </div>
          ) : null}
          <ul className="divide-y divide-slate-100 overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm">
            {[...data.records].sort((a, b) => compareRoll(a.rollNumber, b.rollNumber)).map((r) => {
              const recorded = data.isMarked && r.id && r.id !== '00000000-0000-0000-0000-000000000000';
              return (
                <li key={r.studentId} className="flex items-center gap-3 px-4 py-3">
                  <span className="w-12 shrink-0 font-mono text-xs font-bold text-indigo-700">{r.rollNumber}</span>
                  <div className="min-w-0 flex-1">
                    <p className="truncate text-sm font-semibold text-slate-900">{r.studentName}</p>
                    {r.remarks && <p className="truncate text-xs text-slate-500">{r.remarks}</p>}
                  </div>
                  <StatusPill status={recorded ? r.status : null} />
                </li>
              );
            })}
          </ul>
        </>
      )}
    </div>
  );
};

const StudentsView: React.FC = () => {
  const [date, setDate] = useState(todayIso());
  const [openClass, setOpenClass] = useState<ClassAttendanceOverview | null>(null);

  const { data, isLoading, error } = useQuery({
    queryKey: ['attendance-overview', date],
    queryFn: () => attendanceApi.getOverview(date),
  });
  // The overview has no department; the class list does, so labels read "FY - A · Computer Science".
  const { data: classList } = useQuery({ queryKey: ['classes-list'], queryFn: academicApi.getClasses, staleTime: 60_000 });
  const labelOf = (c: ClassAttendanceOverview) => {
    const full = classList?.find((x) => x.id === c.classRoomId);
    return full ? classOptionLabel(full) : c.className;
  };

  if (openClass) {
    return <ClassSheet cls={openClass} label={labelOf(openClass)} date={date} onBack={() => setOpenClass(null)} />;
  }

  // Order classes the same way as everywhere else (Class 1, 2, … 10, then section).
  const ordered = sortClasses(
    (data ?? []).map((c) => ({ ...c, name: classList?.find((x) => x.id === c.classRoomId)?.name ?? c.className, fullName: c.className }))
  );
  // Classes with no students have nothing to mark: list them apart and leave them out of the count.
  const withStudents = ordered.filter((c) => c.totalStudents > 0);
  const empty = ordered.filter((c) => c.totalStudents === 0);
  // Lecture-wise: a class is fully marked when every lecture in its timetable that day is marked.
  const isFull = (c: ClassAttendanceOverview) => c.lecturesScheduled > 0 && c.lecturesMarked >= c.lecturesScheduled;
  const isPartly = (c: ClassAttendanceOverview) => c.lecturesMarked > 0 && c.lecturesMarked < c.lecturesScheduled;
  const markedCount = withStudents.filter(isFull).length;
  const partlyCount = withStudents.filter(isPartly).length;
  const sorted = withStudents;

  return (
    <div className="space-y-4">
      <div className="flex flex-col gap-3 rounded-xl border border-slate-200 bg-white p-4 shadow-sm sm:flex-row sm:items-end sm:justify-between">
        <DateField label="Date" value={date} onChange={setDate} max={todayIso()} />
        {data && (
          <p className="text-sm text-slate-600">
            <strong className="text-slate-900">{markedCount}</strong> of <strong className="text-slate-900">{withStudents.length}</strong> classes fully marked
            {partlyCount > 0 && <span className="text-amber-700"> · {partlyCount} partly marked</span>}
          </p>
        )}
      </div>

      {error ? (
        <ErrorBox error={error} />
      ) : isLoading ? (
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 xl:grid-cols-3">
          {Array.from({ length: 6 }).map((_, i) => (
            <Skeleton key={i} className="h-36 w-full rounded-xl" />
          ))}
        </div>
      ) : !data || data.length === 0 ? (
        <div className="rounded-xl border border-dashed border-slate-200 p-10 text-center text-sm text-slate-500">No classes yet.</div>
      ) : (
        <>
        {sorted.length === 0 && (
          <div className="rounded-xl border border-dashed border-slate-200 p-10 text-center text-sm text-slate-500">
            No class has students yet.
          </div>
        )}
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 xl:grid-cols-3">
          {sorted.map((c) => {
            const partly = isPartly(c);
            const noLectures = c.lecturesScheduled === 0;
            const stateText = noLectures
              ? 'no lectures today'
              : !c.isMarked
              ? 'not marked'
              : partly
              ? `${c.lecturesMarked} of ${c.lecturesScheduled} lectures marked`
              : 'all lectures marked';
            return (
            <button
              key={c.classRoomId}
              type="button"
              onClick={() => setOpenClass(c)}
              aria-label={`${labelOf(c)}: ${stateText}. Open the class list.`}
              className="rounded-xl border border-slate-200 bg-white p-4 text-left shadow-sm transition hover:border-indigo-300 hover:shadow-md focus:outline-none focus-visible:ring-4 focus-visible:ring-indigo-300"
            >
              <div className="flex items-start justify-between gap-2">
                <div className="min-w-0">
                  <p className="truncate text-sm font-bold text-slate-900">{labelOf(c)}</p>
                  <p className="text-xs text-slate-500">
                    {plural(c.totalStudents, 'student')} · {plural(c.lecturesScheduled, 'lecture')}
                  </p>
                </div>
                {noLectures ? (
                  <span className="inline-flex shrink-0 items-center gap-1 rounded-full border border-slate-200 bg-slate-50 px-2 py-0.5 text-[11px] font-bold text-slate-600">
                    No lectures
                  </span>
                ) : partly ? (
                  <span className="inline-flex shrink-0 items-center gap-1 rounded-full border border-amber-200 bg-amber-50 px-2 py-0.5 text-[11px] font-bold text-amber-700">
                    <Clock className="h-3 w-3" /> {c.lecturesMarked} of {c.lecturesScheduled} marked
                  </span>
                ) : c.isMarked ? (
                  <span className="inline-flex shrink-0 items-center gap-1 rounded-full border border-emerald-200 bg-emerald-50 px-2 py-0.5 text-[11px] font-bold text-emerald-700">
                    <CheckCircle2 className="h-3 w-3" /> Marked
                  </span>
                ) : (
                  <span className="inline-flex shrink-0 items-center gap-1 rounded-full border border-amber-200 bg-amber-50 px-2 py-0.5 text-[11px] font-bold text-amber-700">
                    <Clock className="h-3 w-3" /> Not marked
                  </span>
                )}
              </div>

              <div className="mt-3 grid grid-cols-4 gap-1 rounded-lg bg-slate-50 p-2">
                <Count label="Present" value={c.presentCount} tone="text-emerald-600" />
                <Count label="Absent" value={c.absentCount} tone="text-rose-600" />
                <Count label="Late" value={c.lateCount} tone="text-amber-600" />
                <Count label="Leave" value={c.leaveCount} tone="text-sky-600" />
              </div>

              <div className="mt-3">
                <div className="flex items-center justify-between text-xs">
                  <span className="text-slate-500">
                    Present (all lectures today)
                  </span>
                  <span className="font-bold text-slate-900">{c.isMarked ? `${c.presentPercentage}%` : '—'}</span>
                </div>
                <div className="mt-1 h-1.5 w-full overflow-hidden rounded-full bg-slate-100">
                  <div
                    className={`h-full rounded-full ${c.presentPercentage < 75 ? 'bg-rose-500' : 'bg-emerald-500'}`}
                    style={{ width: `${c.isMarked ? Math.min(100, c.presentPercentage) : 0}%` }}
                  />
                </div>
                <p className="mt-2 truncate text-[11px] text-slate-500">
                  {noLectures
                    ? 'No lectures in the timetable on this day'
                    : c.isMarked
                    ? `Last marked by ${c.markedBy ?? 'teacher'}`
                    : 'Waiting for the teachers'}
                </p>
              </div>
            </button>
            );
          })}
        </div>
        {empty.length > 0 && (
          <div className="rounded-xl border border-dashed border-slate-200 bg-white p-4">
            <p className="text-xs font-bold uppercase tracking-wide text-slate-500">Classes with no students ({empty.length})</p>
            <p className="mt-1 text-xs text-slate-500">Nothing to mark here. Add students to these classes first.</p>
            <ul className="mt-2 flex flex-wrap gap-1.5">
              {empty.map((c) => (
                <li key={c.classRoomId} className="rounded-full border border-slate-200 bg-slate-50 px-2.5 py-0.5 text-[11px] font-semibold text-slate-600">
                  {labelOf(c)}
                </li>
              ))}
            </ul>
          </div>
        )}
        </>
      )}
    </div>
  );
};

/* ── Teachers: status for a date + summary for a range ──────────────────── */

const TeachersView: React.FC = () => {
  const [date, setDate] = useState(todayIso());
  const [from, setFrom] = useState(daysAgoIso(29));
  const [to, setTo] = useState(todayIso());

  const day = useQuery({
    queryKey: ['teacher-attendance-day', date],
    queryFn: () => teachersApi.getAttendanceDay(date),
  });

  const summary = useQuery({
    queryKey: ['teacher-attendance-summary', from, to],
    queryFn: () => teachersApi.getAttendanceSummary(from, to),
    enabled: from <= to,
  });

  const counts = (day.data ?? []).reduce(
    (acc, t) => {
      if (t.status) acc[t.status] += 1;
      else acc.notMarked += 1;
      return acc;
    },
    { Present: 0, Absent: 0, Late: 0, Leave: 0, notMarked: 0 }
  );

  return (
    <div className="space-y-6">
      <section className="space-y-3">
        <div className="flex flex-col gap-3 rounded-xl border border-slate-200 bg-white p-4 shadow-sm sm:flex-row sm:items-end sm:justify-between">
          <DateField label="Date" value={date} onChange={setDate} max={todayIso()} />
          <div className="grid grid-cols-5 gap-1 sm:w-96">
            <Count label="Present" value={counts.Present} tone="text-emerald-600" />
            <Count label="Absent" value={counts.Absent} tone="text-rose-600" />
            <Count label="Late" value={counts.Late} tone="text-amber-600" />
            <Count label="Leave" value={counts.Leave} tone="text-sky-600" />
            <Count label="Not marked" value={counts.notMarked} tone="text-slate-500" />
          </div>
        </div>

        {day.error ? (
          <ErrorBox error={day.error} />
        ) : day.isLoading ? (
          <div className="space-y-2">
            {Array.from({ length: 4 }).map((_, i) => (
              <Skeleton key={i} className="h-12 w-full rounded-lg" />
            ))}
          </div>
        ) : !day.data || day.data.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-200 p-10 text-center text-sm text-slate-500">No teachers yet.</div>
        ) : (
          <ul className="divide-y divide-slate-100 overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm">
            {day.data.map((t) => (
              <li key={t.teacherId} className="flex items-center gap-3 px-4 py-3">
                <div className="min-w-0 flex-1">
                  <p className="truncate text-sm font-semibold text-slate-900">{t.teacherName}</p>
                  <p className="truncate text-xs text-slate-500">
                    <span className="font-mono text-indigo-700">{t.employeeCode}</span>
                    {t.specialization ? ` · ${t.specialization}` : ''}
                    {t.remarks ? ` · ${t.remarks}` : ''}
                  </p>
                </div>
                <StatusPill status={t.status} />
              </li>
            ))}
          </ul>
        )}
        <p className="text-xs text-slate-500">
          To record teacher attendance, open{' '}
          <Link to="/teachers?tab=attendance" className="font-semibold text-indigo-700 underline hover:text-indigo-800">
            Teachers &amp; Staff › Staff Attendance
          </Link>
          .
        </p>
      </section>

      <section className="space-y-3">
        <div className="flex flex-col gap-3 rounded-xl border border-slate-200 bg-white p-4 shadow-sm sm:flex-row sm:items-end">
          <div className="mr-auto">
            <h2 className="text-sm font-bold text-slate-900">Summary</h2>
            <p className="text-xs text-slate-500">Days present, absent and on leave in this period</p>
          </div>
          <div className="grid grid-cols-2 gap-2 sm:flex">
            <DateField label="From" value={from} onChange={setFrom} max={to} />
            <DateField label="To" value={to} onChange={setTo} min={from} max={todayIso()} />
          </div>
        </div>

        {summary.error ? (
          <ErrorBox error={summary.error} />
        ) : summary.isLoading ? (
          <Skeleton className="h-32 w-full rounded-xl" />
        ) : (
          <div className="overflow-x-auto rounded-xl border border-slate-200 bg-white shadow-sm">
            <table className="min-w-full divide-y divide-slate-200 text-left text-xs">
              <thead>
                <tr className="bg-slate-50 font-bold uppercase tracking-wider text-slate-500">
                  <th className="px-3 py-3">Teacher</th>
                  <th className="px-2 py-3 text-center">Present</th>
                  <th className="px-2 py-3 text-center">Absent</th>
                  <th className="px-2 py-3 text-center">Leave</th>
                  <th className="px-3 py-3 text-right">%</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {(summary.data ?? []).map((s) => (
                  <tr key={s.teacherId}>
                    <td className="max-w-[9rem] px-3 py-3 sm:max-w-none">
                      <p className="truncate font-semibold text-slate-900">{s.teacherName}</p>
                      <p className="text-[11px] text-slate-500">
                        {plural(s.markedDays, 'day')} marked{s.lateDays ? ` · ${s.lateDays} late` : ''}
                      </p>
                    </td>
                    <td className="px-2 py-3 text-center font-bold text-emerald-700">{s.presentDays}</td>
                    <td className="px-2 py-3 text-center font-bold text-rose-700">{s.absentDays}</td>
                    <td className="px-2 py-3 text-center font-bold text-sky-700">{s.leaveDays}</td>
                    <td className="px-3 py-3 text-right font-bold text-slate-900">{s.markedDays ? `${s.attendancePercentage}%` : '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
            <p className="border-t border-slate-100 px-3 py-2 text-[11px] text-slate-500">% counts present and late days out of the days marked.</p>
          </div>
        )}
      </section>
    </div>
  );
};

/* ── Page ──────────────────────────────────────────────────────────────── */

export const HodAttendancePage: React.FC<{ embedded?: boolean }> = ({ embedded = false }) => {
  const [tab, setTab] = useState<'students' | 'teachers'>('students');

  const tabButton = (key: 'students' | 'teachers', label: string, Icon: React.ElementType) => (
    <button
      type="button"
      onClick={() => setTab(key)}
      aria-pressed={tab === key}
      className={`flex flex-1 items-center justify-center gap-1.5 rounded-md px-4 py-2 text-sm font-bold transition sm:flex-none ${
        tab === key ? 'bg-white text-indigo-700 shadow-sm' : 'text-slate-600 hover:text-slate-900'
      }`}
    >
      <Icon className="h-4 w-4" />
      {label}
    </button>
  );

  return (
    <div className="space-y-5">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div>
          {!embedded && (
            <h1 className="flex items-center gap-2 text-2xl font-bold tracking-tight text-slate-900">
              <CalendarDays className="h-6 w-6 text-indigo-600" /> Attendance
            </h1>
          )}
          <p className="text-sm text-slate-500">View only. Teachers mark student attendance for their classes.</p>
        </div>
        <div className="flex rounded-lg border border-slate-200 bg-slate-100 p-1">
          {tabButton('students', 'Students', GraduationCap)}
          {tabButton('teachers', 'Teachers', Users)}
        </div>
      </div>

      {tab === 'students' ? <StudentsView /> : <TeachersView />}
    </div>
  );
};

export default HodAttendancePage;
