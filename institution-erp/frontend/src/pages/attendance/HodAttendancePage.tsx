import React, { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { naturalCompare, plural } from '../../utils/format';
import { ArrowLeft, CalendarDays, CheckCircle2, Clock, Eye, GraduationCap, Users } from 'lucide-react';
import { attendanceApi, teachersApi } from '../../api/endpoints';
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

const ClassSheet: React.FC<{ cls: ClassAttendanceOverview; date: string; onBack: () => void }> = ({ cls, date, onBack }) => {
  const { data, isLoading, error } = useQuery({
    queryKey: ['attendance-sheet', cls.classRoomId, date],
    queryFn: () => attendanceApi.getClass(cls.classRoomId, date),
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
            <h2 className="text-lg font-bold text-slate-900">{cls.className}</h2>
            <p className="text-xs text-slate-500">
              {new Date(date + 'T00:00:00').toLocaleDateString(undefined, { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric' })}
              {cls.markedBy ? ` · Marked by ${cls.markedBy}` : ''}
            </p>
          </div>
          <span className="inline-flex items-center gap-1 rounded-full border border-slate-200 bg-slate-50 px-2.5 py-0.5 text-[11px] font-semibold text-slate-600">
            <Eye className="h-3.5 w-3.5" /> View only
          </span>
        </div>
        <div className="mt-3 grid grid-cols-5 gap-1 rounded-lg bg-slate-50 p-2">
          <Count label="Total" value={cls.totalStudents} tone="text-slate-500" />
          <Count label="Present" value={cls.presentCount} tone="text-emerald-600" />
          <Count label="Absent" value={cls.absentCount} tone="text-rose-600" />
          <Count label="Late" value={cls.lateCount} tone="text-amber-600" />
          <Count label="Leave" value={cls.leaveCount} tone="text-sky-600" />
        </div>
      </div>

      {error ? (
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
          {!data.isMarked && (
            <div className="rounded-xl border border-amber-200 bg-amber-50 px-4 py-3 text-xs text-amber-900">
              The teacher has not marked attendance for this class on this date yet.
            </div>
          )}
          <ul className="divide-y divide-slate-100 overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm">
            {data.records.map((r) => {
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

  if (openClass) {
    return <ClassSheet cls={openClass} date={date} onBack={() => setOpenClass(null)} />;
  }

  const markedCount = data?.filter((c) => c.isMarked).length ?? 0;
  const sorted = [...(data ?? [])].sort((a, b) => naturalCompare(a.className, b.className));

  return (
    <div className="space-y-4">
      <div className="flex flex-col gap-3 rounded-xl border border-slate-200 bg-white p-4 shadow-sm sm:flex-row sm:items-end sm:justify-between">
        <DateField label="Date" value={date} onChange={setDate} max={todayIso()} />
        {data && (
          <p className="text-sm text-slate-600">
            <strong className="text-slate-900">{markedCount}</strong> of <strong className="text-slate-900">{data.length}</strong> classes marked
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
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 xl:grid-cols-3">
          {sorted.map((c) => (
            <button
              key={c.classRoomId}
              type="button"
              onClick={() => setOpenClass(c)}
              aria-label={`${c.className}: ${c.isMarked ? 'marked' : 'not marked'}. Open the class list.`}
              className="rounded-xl border border-slate-200 bg-white p-4 text-left shadow-sm transition hover:border-indigo-300 hover:shadow-md focus:outline-none focus-visible:ring-4 focus-visible:ring-indigo-300"
            >
              <div className="flex items-start justify-between gap-2">
                <div className="min-w-0">
                  <p className="truncate text-sm font-bold text-slate-900">{c.className}</p>
                  <p className="text-xs text-slate-500">{plural(c.totalStudents, 'student')}</p>
                </div>
                {c.isMarked ? (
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
                  <span className="text-slate-500">Present %</span>
                  <span className="font-bold text-slate-900">{c.isMarked ? `${c.presentPercentage}%` : '—'}</span>
                </div>
                <div className="mt-1 h-1.5 w-full overflow-hidden rounded-full bg-slate-100">
                  <div
                    className={`h-full rounded-full ${c.presentPercentage < 75 ? 'bg-rose-500' : 'bg-emerald-500'}`}
                    style={{ width: `${c.isMarked ? Math.min(100, c.presentPercentage) : 0}%` }}
                  />
                </div>
                <p className="mt-2 truncate text-[11px] text-slate-500">
                  {c.isMarked ? `Marked by ${c.markedBy ?? 'teacher'}` : 'Waiting for the teacher'}
                </p>
              </div>
            </button>
          ))}
        </div>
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
