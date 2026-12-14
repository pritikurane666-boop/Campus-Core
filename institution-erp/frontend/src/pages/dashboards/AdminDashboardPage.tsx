import React from 'react';
import { useQuery } from '@tanstack/react-query';
import { Line, Bar, Doughnut } from 'react-chartjs-2';
import '../../utils/chartSetup';
import { academicApi, dashboardApi } from '../../api/endpoints';
import StatCard from '../../components/ui/StatCard';
import { Skeleton, SkeletonStatCard, SkeletonChart, SkeletonTable } from '../../components/common/Skeleton';
import {
  Users,
  GraduationCap,
  IndianRupee,
  CalendarCheck,
  AlertTriangle,
  ArrowRight,
  FileText,
  CheckCircle2,
  Clock,
  ShieldCheck,
  History,
  ExternalLink,
  RefreshCw,
} from 'lucide-react';
import { Link } from 'react-router-dom';

import { classOptionLabel, classWithDepartment, formatINR, naturalCompare, plural, sortClasses } from '../../utils/format';
export const AdminDashboardPage: React.FC = () => {
  // The strength chart only carries class names; the class list adds departments and the natural order.
  const { data: classList } = useQuery({ queryKey: ['classes-list'], queryFn: academicApi.getClasses, staleTime: 60_000 });
  const { data, isLoading, error, refetch, isFetching } = useQuery({
    queryKey: ['admin-dashboard'],
    queryFn: dashboardApi.getAdmin,
    staleTime: 60000,
    refetchInterval: 120000,
    refetchOnWindowFocus: false,
  });

  if (isLoading) {
    return (
      <div className="space-y-6 animate-fade-in">
        {/* Top Banner Skeleton */}
        <div className="flex flex-col justify-between gap-4 sm:flex-row sm:items-center">
          <div className="space-y-2">
            <Skeleton className="h-7 w-64" />
            <Skeleton className="h-4 w-96 max-w-full" />
          </div>
          <div className="flex items-center gap-2">
            <Skeleton className="h-9 w-24 rounded-lg" />
            <Skeleton className="h-9 w-36 rounded-lg" />
            <Skeleton className="h-9 w-28 rounded-lg" />
          </div>
        </div>

        {/* KPI Cards Skeleton */}
        <div className="grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-4">
          <SkeletonStatCard />
          <SkeletonStatCard />
          <SkeletonStatCard />
          <SkeletonStatCard />
        </div>

        {/* Analytics Charts Grid Skeleton */}
        <div className="grid grid-cols-1 gap-6 lg:grid-cols-2">
          <SkeletonChart title="Fee Inflow Trend (Last 6 Months)" />
          <SkeletonChart title="Student Strength by Classroom" />
        </div>

        {/* Tables & Lists Skeleton */}
        <div className="grid grid-cols-1 gap-6 lg:grid-cols-3">
          <div className="lg:col-span-2">
            <SkeletonTable columns={4} rows={5} />
          </div>
          <div className="space-y-4">
            <Skeleton className="h-56 rounded-xl" />
            <Skeleton className="h-44 rounded-xl" />
          </div>
        </div>
      </div>
    );
  }

  if (error || !data) {
    return (
      <div className="rounded-xl border border-rose-200 bg-rose-50 p-6 text-rose-800">
        <p className="font-semibold">Failed to load admin dashboard data.</p>
        <p className="text-sm text-rose-600">Please verify API connection on http://localhost:5050</p>
      </div>
    );
  }

  // Monthly fee collection trend (Bar chart)
  const feeMonths = data.monthlyFeeCollectionTrend?.map((t) => t.label) || [];
  const feeValues = data.monthlyFeeCollectionTrend?.map((t) => t.value) || [];
  const feeChartData = {
    labels: feeMonths,
    datasets: [
      {
        label: 'Collected (₹)',
        data: feeValues,
        backgroundColor: '#6366f1',
        borderRadius: 6,
        hoverBackgroundColor: '#4f46e5',
      },
    ],
  };

  // 30 days attendance trend (Line chart)
  const attTrendDates = data.attendanceTrend30Days?.map((t) => t.label) || [];
  const attTrendPercents = data.attendanceTrend30Days?.map((t) => t.value) || [];
  const attTrendChartData = {
    labels: attTrendDates,
    datasets: [
      {
        label: 'Daily Attendance %',
        data: attTrendPercents,
        borderColor: '#06b6d4',
        backgroundColor: 'rgba(6, 182, 212, 0.12)',
        fill: true,
        tension: 0.35,
        pointRadius: 2,
        pointHoverRadius: 5,
      },
    ],
  };

  // Class wise strength (Doughnut chart as specified in prompt section 5.9)
  const orderedClasses = sortClasses(classList ?? []);
  const rankOf = (name: string) => {
    const i = orderedClasses.findIndex((c) => c.fullName === name);
    return i === -1 ? Number.MAX_SAFE_INTEGER : i;
  };
  const strength = [...(data.classWiseStrength ?? [])].sort(
    (a, b) => rankOf(a.className) - rankOf(b.className) || naturalCompare(a.className, b.className)
  );
  // Only classes that have students; with many of them keep the biggest few (still in class order)
  // and fold the rest into "Others", so the chart and its legend stay readable.
  const MAX_SLICES = 8;
  const withStudents = strength
    .filter((c) => c.studentCount > 0)
    .map((c) => {
      const cls = orderedClasses.find((x) => x.fullName === c.className);
      return {
        label: cls ? classOptionLabel(cls) : classWithDepartment(c.className, c.departmentName),
        count: c.studentCount,
      };
    });
  let slices = withStudents;
  if (withStudents.length > MAX_SLICES) {
    const keep = new Set(
      [...withStudents].sort((a, b) => b.count - a.count).slice(0, MAX_SLICES - 1).map((c) => c.label)
    );
    const others = withStudents.filter((c) => !keep.has(c.label));
    slices = [
      ...withStudents.filter((c) => keep.has(c.label)),
      { label: `Others (${plural(others.length, 'class', 'classes')})`, count: others.reduce((n, c) => n + c.count, 0) },
    ];
  }
  const classLabels = slices.map((c) => c.label);
  const classCounts = slices.map((c) => c.count);
  const doughnutColors = [
    '#6366f1',
    '#06b6d4',
    '#10b981',
    '#f59e0b',
    '#ec4899',
    '#8b5cf6',
    '#3b82f6',
    '#14b8a6',
  ];
  const classStrengthData = {
    labels: classLabels,
    datasets: [
      {
        data: classCounts,
        backgroundColor: classLabels.map((_, i) => doughnutColors[i % doughnutColors.length]),
        borderWidth: 2,
        borderColor: '#ffffff',
      },
    ],
  };

  const lowAttendanceList = data.lowAttendanceStudents || [];

  return (
    <div className="space-y-6">
      {/* Top Executive Header */}
      <div className="flex flex-col justify-between gap-4 sm:flex-row sm:items-center">
        <div>
          <div className="flex items-center gap-2">
            <h1 className="text-2xl font-bold tracking-tight text-slate-900 dark:text-slate-100">
              HOD Dashboard
            </h1>
            <span className="inline-flex items-center rounded-full bg-indigo-50 dark:bg-indigo-950/60 px-2.5 py-0.5 text-xs font-semibold text-indigo-700 dark:text-indigo-300 border border-indigo-200 dark:border-indigo-800">
              HOD
            </span>
          </div>
          <p className="text-sm text-slate-500 dark:text-slate-400">
            Students, teachers, fees and attendance at a glance
          </p>
        </div>
        <div className="flex items-center gap-2">
          <button
            onClick={() => refetch()}
            disabled={isFetching}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 dark:border-slate-700 bg-white dark:bg-slate-800 px-3 py-2 text-sm font-medium text-slate-700 dark:text-slate-200 hover:bg-slate-50 dark:hover:bg-slate-700 transition"
            title="Refresh dashboard metrics"
          >
            <RefreshCw className={`h-4 w-4 ${isFetching ? 'animate-spin text-indigo-600' : ''}`} />
            <span className="hidden sm:inline">Refresh</span>
          </button>
          <Link
            to="/admissions"
            className="inline-flex items-center rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-semibold text-white shadow-sm hover:bg-indigo-700 transition"
          >
            Review Admissions
          </Link>
          <Link
            to="/fees"
            className="inline-flex items-center rounded-lg border border-slate-300 dark:border-slate-700 bg-white dark:bg-slate-800 px-3.5 py-2 text-sm font-semibold text-slate-700 dark:text-slate-200 hover:bg-slate-50 dark:hover:bg-slate-700 transition"
          >
            Fees
          </Link>
        </div>
      </div>

      {/* KPI Cards */}
      <div className="grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-4">
        <StatCard
          title="Students on roll"
          value={data.totalStudents}
          icon={GraduationCap}
          trend={{ value: plural(data.totalClasses, 'class', 'classes'), isPositive: true }}
          description="Everyone on the student list"
        />
        <StatCard
          title="Teachers on roll"
          value={data.totalTeachers}
          icon={Users}
          color="emerald"
          description="Everyone on the teacher list, including those on leave"
        />
        <StatCard
          title="Fees collected this month"
          value={formatINR(data.monthlyFeeCollected || 0)}
          icon={IndianRupee}
          color="amber"
          trend={{ value: `${formatINR(data.totalPendingFees || 0)} still due`, isPositive: false }}
          description="Payments received since the 1st"
        />
        <StatCard
          title="Today's attendance"
          value={`${(data.todayAttendancePercentage || 0).toFixed(1)}%`}
          icon={CalendarCheck}
          color={data.todayAttendancePercentage < 75 ? 'rose' : 'cyan'}
          description="Students present in classes marked today"
        />
      </div>

      {/* Analytics Charts Grid */}
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-2">
        {/* Fee Collection Trend */}
        <div className="rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-5 shadow-sm">
          <div className="mb-4 flex items-center justify-between">
            <div>
              <h2 className="text-base font-semibold text-slate-900 dark:text-slate-100">Fee Inflow Trend (Last 6 Months)</h2>
              <p className="text-xs text-slate-500 dark:text-slate-400">Collected tuition, admission & lab fees</p>
            </div>
            <Link to="/fees" className="text-xs font-semibold text-indigo-600 dark:text-indigo-400 hover:underline">
              Fees &rarr;
            </Link>
          </div>
          <div className="h-64">
            <Bar
              data={feeChartData}
              options={{
                responsive: true,
                maintainAspectRatio: false,
                plugins: { legend: { display: false } },
                scales: { y: { beginAtZero: true } },
              }}
            />
          </div>
        </div>

        {/* Class-wise Strength - Doughnut Chart */}
        <div className="rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-5 shadow-sm">
          <div className="mb-4 flex items-center justify-between">
            <div>
              <h2 className="text-base font-semibold text-slate-900 dark:text-slate-100">Student Strength by Classroom</h2>
              <p className="text-xs text-slate-500 dark:text-slate-400">Students in each class</p>
            </div>
            <Link to="/classes" className="text-xs font-semibold text-indigo-600 dark:text-indigo-400 hover:underline">
              Manage Classes &rarr;
            </Link>
          </div>
          {classLabels.length > 0 ? (
            <div className="flex flex-col items-center gap-4 sm:flex-row">
              <div className="h-48 w-48 shrink-0">
                <Doughnut
                  data={classStrengthData}
                  options={{
                    responsive: true,
                    maintainAspectRatio: false,
                    plugins: { legend: { display: false } },
                  }}
                />
              </div>
              {/* Own legend: long class names wrap instead of being cut off */}
              <ul className="max-h-56 min-w-0 flex-1 space-y-1.5 self-stretch overflow-y-auto pr-1 text-xs">
                {classLabels.map((label, i) => (
                  <li key={label} className="flex items-start gap-2">
                    <span
                      className="mt-1 h-2.5 w-2.5 shrink-0 rounded-sm"
                      style={{ backgroundColor: doughnutColors[i % doughnutColors.length] }}
                    />
                    <span className="min-w-0 flex-1 break-words text-slate-700 dark:text-slate-300">{label}</span>
                    <span className="shrink-0 font-semibold text-slate-900 dark:text-slate-100">{classCounts[i]}</span>
                  </li>
                ))}
              </ul>
            </div>
          ) : (
            <div className="flex h-48 items-center justify-center">
              <p className="text-xs text-slate-400">No students are enrolled in any class yet.</p>
            </div>
          )}
        </div>
      </div>

      {/* Secondary Row: 30-day Attendance Trend & Recent Admissions */}
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-3">
        {/* Attendance Trend Line */}
        <div className="rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-5 shadow-sm lg:col-span-2">
          <div className="mb-4 flex items-center justify-between">
            <div>
              <h2 className="text-base font-semibold text-slate-900 dark:text-slate-100">30-Day Attendance Health Curve</h2>
              <p className="text-xs text-slate-500 dark:text-slate-400">Daily attendance percentage trend</p>
            </div>
            <Link to="/attendance" className="text-xs font-semibold text-indigo-600 dark:text-indigo-400 hover:underline">
              Mark / View &rarr;
            </Link>
          </div>
          <div className="h-64">
            <Line
              data={attTrendChartData}
              options={{
                responsive: true,
                maintainAspectRatio: false,
                plugins: { legend: { display: false } },
                scales: { y: { min: 40, max: 100 } },
              }}
            />
          </div>
        </div>

        {/* Recent Admissions Queue */}
        <div className="flex flex-col justify-between rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-5 shadow-sm">
          <div>
            <div className="mb-4 flex items-center justify-between">
              <div>
                <h2 className="text-base font-semibold text-slate-900 dark:text-slate-100">New Admissions</h2>
                <p className="text-xs text-slate-500 dark:text-slate-400">Recent student applicants</p>
              </div>
              <Link to="/admissions" className="text-xs font-semibold text-indigo-600 dark:text-indigo-400 hover:underline">
                View All &rarr;
              </Link>
            </div>

            <div className="space-y-3">
              {data.recentAdmissions && data.recentAdmissions.length > 0 ? (
                data.recentAdmissions.map((adm) => (
                  <div
                    key={adm.id}
                    className="flex items-center justify-between rounded-lg border border-slate-100 dark:border-slate-800 p-2.5 hover:bg-slate-50 dark:hover:bg-slate-800/60 transition"
                  >
                    <div className="min-w-0 flex-1">
                      <p className="truncate text-xs font-semibold text-slate-800 dark:text-slate-200">{adm.fullName}</p>
                      <p className="text-[11px] text-slate-500 dark:text-slate-400">
                        {adm.desiredClassName} • Ref: {adm.referenceNumber}
                      </p>
                    </div>
                    <span
                      className={`ml-2 inline-flex items-center rounded px-2 py-0.5 text-[10px] font-medium ${
                        adm.status === 'Approved'
                          ? 'bg-emerald-100 text-emerald-800 dark:bg-emerald-950 dark:text-emerald-300'
                          : adm.status === 'Rejected'
                          ? 'bg-rose-100 text-rose-800 dark:bg-rose-950 dark:text-rose-300'
                          : adm.status === 'Waitlisted'
                          ? 'bg-amber-100 text-amber-800 dark:bg-amber-950 dark:text-amber-300'
                          : 'bg-indigo-100 text-indigo-800 dark:bg-indigo-950 dark:text-indigo-300'
                      }`}
                    >
                      {adm.status}
                    </span>
                  </div>
                ))
              ) : (
                <p className="text-xs text-slate-400">No recent applications submitted.</p>
              )}
            </div>
          </div>

          <div className="mt-4 border-t border-slate-100 dark:border-slate-800 pt-3">
            <Link
              to="/admissions"
              className="flex items-center justify-between text-xs font-medium text-indigo-600 dark:text-indigo-400 hover:text-indigo-800"
            >
              <span>Process Pending Applications</span>
              <ArrowRight className="h-3.5 w-3.5" />
            </Link>
          </div>
        </div>
      </div>

      {/* Low Attendance Watchlist Section (< 75%) */}
      <div className="rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 p-5 shadow-sm">
        <div className="mb-4 flex flex-col sm:flex-row sm:items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <div className="p-2 bg-rose-100 dark:bg-rose-950/80 rounded-lg text-rose-600 dark:text-rose-400">
              <AlertTriangle className="h-5 w-5" />
            </div>
            <div>
              <h2 className="text-base font-semibold text-slate-900 dark:text-slate-100">
                Low Attendance Watchlist (&lt; 75%)
              </h2>
              <p className="text-xs text-slate-500 dark:text-slate-400">
                Students below 75% attendance who may need follow-up
              </p>
            </div>
          </div>
          <Link
            to="/attendance"
            className="inline-flex items-center gap-1 text-xs font-semibold text-indigo-600 dark:text-indigo-400 hover:underline"
          >
            <span>Full Attendance Register</span>
            <ArrowRight className="h-3.5 w-3.5" />
          </Link>
        </div>

        {lowAttendanceList.length > 0 ? (
          <div className="overflow-x-auto">
            <table className="min-w-full divide-y divide-slate-200 dark:divide-slate-800 text-left text-xs">
              <thead className="bg-slate-50 dark:bg-slate-800/50 text-slate-600 dark:text-slate-400 font-medium">
                <tr>
                  <th className="px-3 py-2.5">Roll No</th>
                  <th className="px-3 py-2.5">Student Name</th>
                  <th className="px-3 py-2.5">Class</th>
                  <th className="px-3 py-2.5">Total Days</th>
                  <th className="px-3 py-2.5">Present / Absent</th>
                  <th className="px-3 py-2.5">Attendance %</th>
                  <th className="px-3 py-2.5 text-right">Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100 dark:divide-slate-800 font-normal text-slate-700 dark:text-slate-300">
                {lowAttendanceList.map((st) => (
                  <tr key={st.studentId} className="hover:bg-slate-50 dark:hover:bg-slate-800/40">
                    <td className="px-3 py-2.5 font-mono text-slate-500 dark:text-slate-400">{st.rollNumber}</td>
                    <td className="px-3 py-2.5 font-medium text-slate-900 dark:text-slate-100">{st.studentName}</td>
                    <td className="px-3 py-2.5">{classWithDepartment(st.className, st.classDepartmentName)}</td>
                    <td className="px-3 py-2.5">{st.totalDays} lectures</td>
                    <td className="px-3 py-2.5">
                      <span className="text-emerald-600 font-semibold">{st.presentDays}</span> /{' '}
                      <span className="text-rose-600 font-semibold">{st.absentDays}</span>
                      {(st.lateDays > 0 || st.leaveDays > 0) && (
                        <span className="text-[10px] text-slate-400"> (late {st.lateDays}, leave {st.leaveDays})</span>
                      )}
                    </td>
                    <td className="px-3 py-2.5">
                      <span className="inline-flex items-center rounded-full bg-rose-100 dark:bg-rose-950 px-2 py-0.5 text-xs font-bold text-rose-700 dark:text-rose-300">
                        {st.attendancePercentage == null ? '—' : `${st.attendancePercentage.toFixed(1)}%`}
                      </span>
                    </td>
                    <td className="px-3 py-2.5 text-right">
                      <Link
                        to={`/students`}
                        className="inline-flex items-center gap-1 text-xs text-indigo-600 hover:text-indigo-800 font-medium"
                      >
                        Profile
                        <ExternalLink className="h-3 w-3" />
                      </Link>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <div className="flex flex-col items-center justify-center p-6 text-center text-slate-400">
            <CheckCircle2 className="h-8 w-8 text-emerald-500 mb-1" />
            <p className="text-sm font-medium text-slate-700 dark:text-slate-300">Every class is above 75% attendance</p>
            <p className="text-xs text-slate-500">No active students are currently below the 75% threshold.</p>
          </div>
        )}
      </div>

      {/* Quick Executive Shortcuts */}
      <div className="grid grid-cols-2 sm:grid-cols-4 lg:grid-cols-6 gap-3">
        <Link
          to="/admissions"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-indigo-50 dark:bg-indigo-950 text-indigo-600 dark:text-indigo-400 group-hover:scale-110 transition-transform mb-2">
            <FileText className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Admissions Queue</span>
          <span className="text-[10px] text-slate-400">Review & Enroll</span>
        </Link>

        <Link
          to="/students"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-cyan-50 dark:bg-cyan-950 text-cyan-600 dark:text-cyan-400 group-hover:scale-110 transition-transform mb-2">
            <GraduationCap className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Students Directory</span>
          <span className="text-[10px] text-slate-400">Profiles & Data</span>
        </Link>

        <Link
          to="/teachers"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-emerald-50 dark:bg-emerald-950 text-emerald-600 dark:text-emerald-400 group-hover:scale-110 transition-transform mb-2">
            <Users className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Faculty Staff</span>
          <span className="text-[10px] text-slate-400">Teaching Allocations</span>
        </Link>

        <Link
          to="/timetable"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-amber-50 dark:bg-amber-950 text-amber-600 dark:text-amber-400 group-hover:scale-110 transition-transform mb-2">
            <Clock className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Timetable Guide</span>
          <span className="text-[10px] text-slate-400">Schedules & Slots</span>
        </Link>

        <Link
          to="/admin/users"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-purple-50 dark:bg-purple-950 text-purple-600 dark:text-purple-400 group-hover:scale-110 transition-transform mb-2">
            <ShieldCheck className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Staff & Roles</span>
          <span className="text-[10px] text-slate-400">Security & RBAC</span>
        </Link>

        <Link
          to="/admin/audit-logs"
          className="flex flex-col items-center justify-center p-4 rounded-xl border border-slate-200 dark:border-slate-800 bg-white dark:bg-slate-900 hover:border-indigo-400 dark:hover:border-indigo-600 hover:shadow-sm transition text-center group"
        >
          <div className="p-2.5 rounded-lg bg-rose-50 dark:bg-rose-950 text-rose-600 dark:text-rose-400 group-hover:scale-110 transition-transform mb-2">
            <History className="h-5 w-5" />
          </div>
          <span className="text-xs font-semibold text-slate-800 dark:text-slate-200">Audit Trails</span>
          <span className="text-[10px] text-slate-400">System Activity</span>
        </Link>
      </div>
    </div>
  );
};

export default AdminDashboardPage;
