/** Shared display helpers: natural class ordering, class labels and Indian-rupee amounts. */

const collator = new Intl.Collator('en', { numeric: true, sensitivity: 'base' });

/** Compares strings so that "Class 2" sorts before "Class 10". */
export const naturalCompare = (a?: string | null, b?: string | null) => collator.compare(a ?? '', b ?? '');

interface ClassLike {
  name?: string | null;
  section?: string | null;
  fullName?: string | null;
  className?: string | null;
  departmentName?: string | null;
}

const classKey = (c: ClassLike) => c.fullName || c.className || [c.name, c.section].filter(Boolean).join(' - ');

/** Returns a new array of classes in natural order (Class 1, 2, …, 10), then by section. */
export const sortClasses = <T extends ClassLike>(classes: readonly T[] | null | undefined): T[] =>
  [...(classes ?? [])].sort(
    (a, b) => naturalCompare(a.name ?? classKey(a), b.name ?? classKey(b)) || naturalCompare(classKey(a), classKey(b))
  );

/** Label for class dropdowns: "FY - A · Computer Science" when the class has a department. */
export const classOptionLabel = (c: ClassLike) => {
  const base = classKey(c);
  return c.departmentName ? `${base} · ${c.departmentName}` : base;
};

/** "FY - A · Computer Science": a class name with its department when it has one. */
export const classWithDepartment = (className?: string | null, departmentName?: string | null) =>
  className ? (departmentName ? `${className} · ${departmentName}` : className) : '';

const inr = new Intl.NumberFormat('en-IN', { maximumFractionDigits: 2 });

/** Formats an amount with Indian digit grouping: 500000 → "₹5,00,000". */
export const formatINR = (amount: number | string | null | undefined) => {
  const n = typeof amount === 'string' ? Number(amount) : amount ?? 0;
  return `₹${inr.format(Number.isFinite(n) ? n : 0)}`;
};

/** "1 student", "3 students". */
export const plural = (count: number, singular: string, pluralForm = `${singular}s`) =>
  `${count} ${count === 1 ? singular : pluralForm}`;

/** Compares roll numbers naturally: "2" before "10", "R2-9" before "R2-50". Empty rolls go last. */
export const compareRoll = (a?: string | number | null, b?: string | number | null) => {
  const x = a == null ? '' : String(a).trim();
  const y = b == null ? '' : String(b).trim();
  if (!x || !y) return x ? -1 : y ? 1 : 0;
  return collator.compare(x, y);
};

interface StudentLike {
  rollNumber?: string | number | null;
  fullName?: string | null;
  studentName?: string | null;
  firstName?: string | null;
  lastName?: string | null;
}

const studentName = (s: StudentLike) =>
  s.fullName || s.studentName || [s.firstName, s.lastName].filter(Boolean).join(' ');

/** Returns a new array of students ordered by roll number (natural), then by name. */
export const sortByRoll = <T extends StudentLike>(students: readonly T[] | null | undefined): T[] =>
  [...(students ?? [])].sort(
    (a, b) => compareRoll(a.rollNumber, b.rollNumber) || naturalCompare(studentName(a), studentName(b))
  );

type DateInput = string | number | Date | null | undefined;

const toDate = (value: DateInput): Date | null => {
  if (value == null || value === '') return null;
  if (value instanceof Date) return Number.isNaN(value.getTime()) ? null : value;
  // A bare "YYYY-MM-DD" is a calendar date: read it as local midnight, not UTC.
  if (typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value)) {
    const [y, m, d] = value.split('-').map(Number);
    return new Date(y, m - 1, d);
  }
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? null : d;
};

const dateFmt = new Intl.DateTimeFormat('en-IN', { day: '2-digit', month: '2-digit', year: 'numeric' });
const timeFmt = new Intl.DateTimeFormat('en-IN', { hour: 'numeric', minute: '2-digit', hour12: true });

/** "1:05 PM" style time (Indian locale writes am/pm in lower case; we keep one consistent style). */
const fmtTime = (d: Date) => timeFmt.format(d).replace(/\s?(am|pm)$/i, (m) => ` ${m.trim().toUpperCase()}`);

/** Indian date: "05/03/2026". Returns the fallback for empty or invalid values. */
export const formatDate = (value: DateInput, fallback = '—') => {
  const d = toDate(value);
  return d ? dateFmt.format(d) : fallback;
};

/** Indian date and time: "05/03/2026, 1:05 PM". */
export const formatDateTime = (value: DateInput, fallback = '—') => {
  const d = toDate(value);
  return d ? `${dateFmt.format(d)}, ${fmtTime(d)}` : fallback;
};

/**
 * Time of day as "1:05 PM". Accepts a Date/ISO value or a bare "HH:mm" / "HH:mm:ss" (timetable slots).
 */
export const formatTime = (value: DateInput, fallback = '—') => {
  if (typeof value === 'string') {
    const m = /^(\d{1,2}):(\d{2})(?::\d{2}(?:\.\d+)?)?$/.exec(value.trim());
    if (m) {
      const h = Number(m[1]);
      const min = m[2];
      return `${h % 12 === 0 ? 12 : h % 12}:${min} ${h < 12 ? 'AM' : 'PM'}`;
    }
  }
  const d = toDate(value);
  return d ? fmtTime(d) : fallback;
};

/** Today's date as "YYYY-MM-DD" in local time (for <input type="date"> min/max/value). */
export const todayISO = () => {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};

/** One set of audience names, used by the notice list, its filter chips, the publish form and the portals. */
export const NOTICE_AUDIENCE_NAMES: Record<string, string> = {
  All: 'Everyone',
  Teacher: 'Teachers',
  Student: 'Students',
  SpecificClass: 'One class',
  HOD: 'HOD only',
};

/** Who a notice is for, in plain words: "Everyone", "Students", "Class: FY - A · Computer Science", … */
export const noticeAudienceLabel = (n: {
  audience: string;
  targetClassName?: string | null;
  targetClassDepartmentName?: string | null;
}) => {
  const cls = classWithDepartment(n.targetClassName, n.targetClassDepartmentName);
  if (n.audience === 'SpecificClass' || n.targetClassName) return cls ? `Class: ${cls}` : NOTICE_AUDIENCE_NAMES.SpecificClass;
  return NOTICE_AUDIENCE_NAMES[n.audience] ?? n.audience;
};

/** "IdentityProof" → "Identity proof", "PreviousMarksheet" → "Previous marksheet". */
export const documentTypeLabel = (code?: string | null) => {
  if (!code) return 'Document';
  const text = code.replace(/[_-]+/g, ' ').replace(/([a-z0-9])([A-Z])/g, '$1 $2').trim().toLowerCase();
  return text.charAt(0).toUpperCase() + text.slice(1);
};

/** Short badge for an uploaded file, from its real content type (falling back to the file name). */
export const fileKind = (contentType?: string | null, fileName?: string | null): { label: string; isImage: boolean } => {
  const ct = (contentType ?? '').toLowerCase();
  const ext = (fileName ?? '').split('.').pop()?.toLowerCase() ?? '';
  if (ct === 'application/pdf' || ext === 'pdf') return { label: 'PDF', isImage: false };
  if (ct === 'image/png' || ext === 'png') return { label: 'PNG', isImage: true };
  if (ct === 'image/jpeg' || ct === 'image/jpg' || ext === 'jpg' || ext === 'jpeg') return { label: 'JPG', isImage: true };
  if (ct.startsWith('image/')) return { label: ct.slice(6).toUpperCase().slice(0, 4), isImage: true };
  return { label: ext ? ext.toUpperCase().slice(0, 4) : 'FILE', isImage: false };
};
