import React, { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { adminApi } from '../../api/endpoints';
import { AuditLog } from '../../types';
import DataTable from '../../components/ui/DataTable';
import Modal from '../../components/ui/Modal';
import { Eye, Search, Filter, RefreshCw } from 'lucide-react';

import { formatDateTime, formatDate, formatTime } from '../../utils/format';
// Every action the API records (see LogAsync calls in the backend), so each one can be filtered.
const AUDIT_ACTIONS = [
  'Login', 'Logout', 'AccountLockout', 'ChangePassword', 'KeepPassword', 'ResetPassword',
  'EmailOtpChallengeCreated', 'EmailOtpResent', 'EmailOtpVerified',
  'TotpEnrolled', 'TotpVerified', 'TotpVerifyFailed', 'TotpConfirmFailed', 'TotpAdminReset',
  'TotpRecoveryCodeUsed', 'TotpRecoveryCodesRegenerated',
  'TrustedDeviceCreated', 'TrustedDeviceUsed', 'TrustedDevicesRevoked', 'SecurityBreach',
  'CreateUser', 'UpdateUserStatus', 'UpdateUserRoles', 'ResetUserPassword', 'DeleteUser',
  'UpdateAdmissionStatus', 'DeleteAdmission',
  'CreateStudent', 'UpdateStudent', 'ResetStudentPassword', 'DeleteStudent',
  'CreateTeacher', 'UpdateTeacher', 'ResetTeacherPassword', 'DeleteTeacher',
  'AllocateTeacher', 'DeallocateTeacher', 'AssignSubjectTeacher', 'RemoveSubjectTeacher', 'AssociateTeacherToSubject',
  'CreateDepartment', 'UpdateDepartment', 'DeleteDepartment',
  'CreateClass', 'UpdateClass', 'DeleteClass', 'AssignClassTeacher', 'RemoveClassTeacher',
  'AssignClassSubject', 'RemoveClassSubject',
  'CreateSubject', 'UpdateSubject', 'DeleteSubject',
  'CreateAcademicYear', 'UpdateAcademicYear', 'DeleteAcademicYear',
  'CreateTimetableEntry', 'DeleteTimetableEntry', 'FixTimetable', 'UnfixTimetable',
  'MarkAttendance', 'MarkTeacherAttendance',
  'CreateExam', 'UpdateExam', 'DeleteExam', 'SaveMarks', 'PublishExam',
  'CreateFeeHead', 'UpdateFeeHead', 'DeleteFeeHead',
  'CreateFeeStructure', 'CreateFeeStructureForAllClasses', 'UpdateFeeStructure', 'DeleteFeeStructure',
  'RecordFeePayment', 'RecordBulkFeePayment',
  'CreateNotice', 'DeleteNotice',
];

const AUDIT_ENTITIES = [
  'User', 'LoginChallenge', 'TrustedDevice', 'Admission', 'Student', 'Teacher', 'TeacherAllocation',
  'Department', 'ClassRoom', 'ClassSubject', 'Subject', 'AcademicYear', 'TimetableEntry',
  'Attendance', 'TeacherAttendance', 'Exam', 'ExamMark', 'FeeHead', 'FeeStructure', 'FeePayment', 'Notice',
];

const WORDS: Record<string, string> = {
  Totp: 'authenticator',
  Otp: 'code',
  ClassRoom: 'class',
  FeeStructure: 'fee plan',
  FeeStructureForAllClasses: 'fee plan for all classes',
  TimetableEntry: 'timetable period',
  TeacherAllocation: 'teacher assignment',
  ClassSubject: 'class subject',
  LoginChallenge: 'sign-in code',
  ExamMark: 'exam marks',
  Unfix: 'unpublish',
  Fix: 'publish',
};

const ACTION_OVERRIDES: Record<string, string> = {
  Login: 'Signed in',
  Logout: 'Signed out',
  AccountLockout: 'Account locked after failed sign-ins',
  KeepPassword: 'Kept password after first sign-in',
  EmailOtpChallengeCreated: 'Sign-in code emailed',
  EmailOtpResent: 'Sign-in code re-sent',
  EmailOtpVerified: 'Sign-in code accepted',
  UpdateUserStatus: 'Activate / deactivate user',
  UpdateAdmissionStatus: 'Change admission status',
  AllocateTeacher: 'Assign teacher to class',
  DeallocateTeacher: 'Remove teacher from class',
  AssociateTeacherToSubject: 'Link teacher to subject',
  FixTimetable: 'Publish timetable',
  UnfixTimetable: 'Unlock timetable',
  SaveMarks: 'Save marks',
  PublishExam: 'Publish results',
  SecurityBreach: 'Security alert',
};

/** "DeleteUser" -> "Delete user", "CreateFeeStructure" -> "Create fee plan". */
const humanize = (code: string, overrides: Record<string, string> = {}) => {
  if (!code) return '';
  if (overrides[code]) return overrides[code];
  let rest = code;
  const parts: string[] = [];
  while (rest) {
    const key = Object.keys(WORDS)
      .sort((a, b) => b.length - a.length)
      .find((k) => rest.startsWith(k));
    if (key) {
      parts.push(WORDS[key]);
      rest = rest.slice(key.length);
      continue;
    }
    const m = rest.match(/^[A-Z][a-z0-9]*|^[a-z0-9]+|^./);
    parts.push(m![0].toLowerCase());
    rest = rest.slice(m![0].length);
  }
  const text = parts.join(' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
};

const actionLabel = (code: string) => humanize(code, ACTION_OVERRIDES);
const entityLabel = (code: string) => humanize(code);

/** Localhost addresses mean the request came from the server's own machine. */
const ipLabel = (ip?: string | null) => {
  if (!ip) return '';
  return ['::1', '127.0.0.1', '::ffff:127.0.0.1'].includes(ip) ? 'This computer' : ip;
};

const parseJson = (text?: string | null): unknown => {
  if (!text) return null;
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
};

/**
 * A readable name for the record, taken from the saved before/after values when they hold one
 * (name, full name, title, email…). The API only sends the record's id, which means nothing to people.
 */
const recordName = (log: AuditLog): string => {
  if (log.recordLabel) return log.recordLabel;
  for (const raw of [log.newValuesJson, log.oldValuesJson]) {
    const v = parseJson(raw);
    if (!v || typeof v !== 'object' || Array.isArray(v)) continue;
    const o = Object.fromEntries(Object.entries(v as Record<string, unknown>).map(([k, val]) => [k.toLowerCase(), val]));
    const str = (k: string) => (typeof o[k] === 'string' && (o[k] as string).trim() ? (o[k] as string).trim() : '');
    const first = str('firstname');
    const last = str('lastname');
    const name =
      str('fullname') ||
      (first || last ? `${first} ${last}`.trim() : '') ||
      str('name') ||
      str('studentname') ||
      str('teachername') ||
      str('classname') ||
      str('title') ||
      str('email');
    if (name) return name;
  }
  return '';
};

/** The person's name when the API knows the account, else their email, else "Not signed in". */
const actorLabel = (log: AuditLog) =>
  log.actorName || (log.userEmail && log.userEmail !== 'Anonymous' ? log.userEmail : log.userId ? 'Unknown user' : 'Not signed in');

const prettyJson = (text: string) => {
  const v = parseJson(text);
  return v === null ? text : JSON.stringify(v, null, 2);
};

export const AuditLogsPage: React.FC = () => {
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState('');
  const [actionFilter, setActionFilter] = useState('');
  const [entityFilter, setEntityFilter] = useState('');
  const [selectedLog, setSelectedLog] = useState<AuditLog | null>(null);

  const { data, isLoading, refetch } = useQuery({
    queryKey: ['audit-logs', page, search, actionFilter, entityFilter],
    queryFn: () =>
      adminApi.getAuditLogs({
        page,
        pageSize: 12,
        search: search || undefined,
        action: actionFilter || undefined,
        entity: entityFilter || undefined,
      }),
  });

  const columns = [
    {
      header: 'When',
      accessor: (row: AuditLog) => (
        <div>
          <span className="text-xs font-mono font-medium text-slate-700">
            {formatDate(row.createdAt)}
          </span>
          <p className="text-[10px] font-mono text-slate-400">
            {formatTime(row.createdAt)}
          </p>
        </div>
      ),
    },
    {
      header: 'Who',
      accessor: (row: AuditLog) => (
        <div>
          <p className="font-semibold text-slate-900 break-words">{actorLabel(row)}</p>
          {row.actorName && row.userEmail && <p className="text-[11px] text-slate-500 break-all">{row.userEmail}</p>}
          {ipLabel(row.ipAddress) && <p className="text-[11px] text-slate-400">{ipLabel(row.ipAddress)}</p>}
        </div>
      ),
    },
    {
      header: 'Action',
      accessor: (row: AuditLog) => (
        <span
          title={row.action}
          className={`rounded px-2 py-0.5 text-xs font-semibold ${
            row.action.toLowerCase().includes('delete') || row.action.toLowerCase().includes('reject')
              ? 'bg-rose-50 text-rose-700 border border-rose-200'
              : row.action.toLowerCase().includes('create') || row.action.toLowerCase().includes('approve')
              ? 'bg-emerald-50 text-emerald-700 border border-emerald-200'
              : 'bg-indigo-50 text-indigo-700 border border-indigo-200'
          }`}
        >
          {actionLabel(row.action)}
        </span>
      ),
    },
    {
      header: 'Record',
      accessor: (row: AuditLog) => (
        <span className="text-xs font-medium text-slate-700">
          <span className="rounded bg-slate-100 px-1.5 py-0.5 font-semibold text-slate-800">
            {entityLabel(row.entityName)}
          </span>
          {recordName(row) && <span className="ml-1 break-words">{recordName(row)}</span>}
        </span>
      ),
    },
    {
      header: 'Details',
      accessor: (row: AuditLog) => (
        <button
          type="button"
          onClick={() => setSelectedLog(row)}
          aria-label={`View details: ${actionLabel(row.action)}, ${formatDateTime(row.createdAt)}`}
          className="inline-flex items-center gap-1 rounded bg-slate-100 px-2.5 py-1 text-xs font-semibold text-slate-700 hover:bg-slate-200 transition-colors"
        >
          <Eye className="h-3 w-3" />
          View
        </button>
      ),
      className: 'text-right',
    },
  ];

  return (
    <div className="space-y-6">
      {/* Header */}
      <div className="flex flex-col justify-between gap-4 sm:flex-row sm:items-center">
        <div>
          <h1 className="text-2xl font-bold tracking-tight text-slate-900">Activity log</h1>
          <p className="text-sm text-slate-500">
            Who signed in and what was added, changed or deleted, newest first
          </p>
        </div>
        <div className="flex items-center gap-2">
          <button
            onClick={() => refetch()}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
          >
            <RefreshCw className="h-3.5 w-3.5" />
            Refresh
          </button>
        </div>
      </div>

      {/* Filter and Search Bar */}
      <div className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-4">
        <div className="relative w-full md:max-w-sm">
          <Search className="absolute left-3 top-2.5 h-4 w-4 text-slate-400" />
          <input
            type="text"
            placeholder="Search by email or action"
            value={search}
            onChange={(e) => {
              setSearch(e.target.value);
              setPage(1);
            }}
            className="w-full rounded-lg border border-slate-300 py-2 pl-9 pr-4 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </div>

        <div className="flex flex-wrap items-center gap-3">
          <div className="flex items-center gap-1.5">
            <Filter className="h-3.5 w-3.5 text-slate-400" />
            <label htmlFor="audit-action" className="text-xs font-semibold text-slate-600">Action:</label>
            <select
              id="audit-action"
              value={actionFilter}
              onChange={(e) => {
                setActionFilter(e.target.value);
                setPage(1);
              }}
              className="rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-xs font-semibold text-slate-700 focus:border-indigo-500 focus:outline-none"
            >
              <option value="">All actions</option>
              {[...AUDIT_ACTIONS]
                .sort((x, y) => actionLabel(x).localeCompare(actionLabel(y)))
                .map((act) => (
                  <option key={act} value={act}>
                    {actionLabel(act)}
                  </option>
                ))}
            </select>
          </div>

          <div className="flex items-center gap-1.5">
            <label htmlFor="audit-entity" className="text-xs font-semibold text-slate-600">Record:</label>
            <select
              id="audit-entity"
              value={entityFilter}
              onChange={(e) => {
                setEntityFilter(e.target.value);
                setPage(1);
              }}
              className="rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-xs font-semibold text-slate-700 focus:border-indigo-500 focus:outline-none"
            >
              <option value="">All records</option>
              {[...AUDIT_ENTITIES]
                .sort((x, y) => entityLabel(x).localeCompare(entityLabel(y)))
                .map((ent) => (
                  <option key={ent} value={ent}>
                    {entityLabel(ent)}
                  </option>
                ))}
            </select>
          </div>
        </div>
      </div>

      {/* Table */}
      <DataTable
        columns={columns}
        data={data?.items || []}
        isLoading={isLoading}
        page={page}
        totalPages={data?.totalPages || 1}
        onPageChange={setPage}
        mobileCard={(row: AuditLog) => (
          <button type="button" onClick={() => setSelectedLog(row)} className="w-full text-left">
            <p className="text-sm font-semibold text-slate-900">{actionLabel(row.action)}</p>
            <p className="text-xs text-slate-600 break-all">
              {actorLabel(row)} · {entityLabel(row.entityName)}
              {recordName(row) ? `: ${recordName(row)}` : ''}
            </p>
            <p className="text-[11px] text-slate-400">{formatDateTime(row.createdAt)}</p>
          </button>
        )}
      />

      {/* Audit Log Detail Modal */}
      {selectedLog && (
        <Modal
          isOpen={!!selectedLog}
          onClose={() => setSelectedLog(null)}
          title={actionLabel(selectedLog.action)}
          size="lg"
        >
          <div className="space-y-4">
            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3 rounded-lg bg-slate-50 p-3 text-xs">
              <div>
                <span className="text-slate-400">Who:</span>
                <p className="font-semibold text-slate-800 break-words">{actorLabel(selectedLog)}</p>
                {selectedLog.actorName && selectedLog.userEmail && <p className="text-[11px] text-slate-500 break-all">{selectedLog.userEmail}</p>}
              </div>
              <div>
                <span className="text-slate-400">Record:</span>
                <p className="font-semibold text-slate-800 break-all">
                  {entityLabel(selectedLog.entityName)}
                  {recordName(selectedLog) ? `: ${recordName(selectedLog)}` : ''}
                </p>
              </div>
              <div>
                <span className="text-slate-400">When:</span>
                <p className="font-semibold text-slate-800">{formatDateTime(selectedLog.createdAt)}</p>
              </div>
              <div>
                <span className="text-slate-400">From:</span>
                <p className="font-semibold text-slate-800">{ipLabel(selectedLog.ipAddress) || 'Not recorded'}</p>
              </div>
            </div>

            {selectedLog.oldValuesJson && (
              <div>
                <h4 className="text-xs font-bold uppercase tracking-wider text-rose-600">Before</h4>
                <pre className="mt-1 max-h-48 overflow-y-auto rounded-lg bg-slate-900 p-3 font-mono text-[11px] text-rose-300">
                  {prettyJson(selectedLog.oldValuesJson)}
                </pre>
              </div>
            )}

            {selectedLog.newValuesJson ? (
              <div>
                <h4 className="text-xs font-bold uppercase tracking-wider text-emerald-600">After</h4>
                <pre className="mt-1 max-h-48 overflow-y-auto rounded-lg bg-slate-900 p-3 font-mono text-[11px] text-emerald-300">
                  {prettyJson(selectedLog.newValuesJson)}
                </pre>
              </div>
            ) : (
              !selectedLog.oldValuesJson && (
                <p className="text-xs italic text-slate-400">No details recorded for this event.</p>
              )
            )}

            <div className="flex justify-end pt-2">
              <button
                onClick={() => setSelectedLog(null)}
                className="rounded-lg bg-indigo-600 px-4 py-1.5 text-xs font-semibold text-white hover:bg-indigo-700"
              >
                Close
              </button>
            </div>
          </div>
        </Modal>
      )}
    </div>
  );
};

export default AuditLogsPage;
