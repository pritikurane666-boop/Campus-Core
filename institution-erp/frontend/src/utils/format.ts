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

const inr = new Intl.NumberFormat('en-IN', { maximumFractionDigits: 2 });

/** Formats an amount with Indian digit grouping: 500000 → "₹5,00,000". */
export const formatINR = (amount: number | string | null | undefined) => {
  const n = typeof amount === 'string' ? Number(amount) : amount ?? 0;
  return `₹${inr.format(Number.isFinite(n) ? n : 0)}`;
};

/** "1 student", "3 students". */
export const plural = (count: number, singular: string, pluralForm = `${singular}s`) =>
  `${count} ${count === 1 ? singular : pluralForm}`;
