import React, { useRef, useEffect } from 'react';

interface TotpInputProps {
  length?: number;
  value: string;
  onChange: (value: string) => void;
  disabled?: boolean;
  autoFocus?: boolean;
  id?: string;
}

/**
 * Six-box OTP/TOTP input with:
 * - Auto-advance on digit entry
 * - Backspace moves to previous box
 * - Paste support (handles full 6-digit paste from any position)
 * - Keyboard accessible
 */
export const TotpInput: React.FC<TotpInputProps> = ({
  length = 6,
  value,
  onChange,
  disabled = false,
  autoFocus = false,
  id = 'totp-input',
}) => {
  const inputs = useRef<(HTMLInputElement | null)[]>([]);
  // The boxes are derived from `value`; `latest` mirrors what we last emitted so
  // that several key presses arriving before React re-renders all build on the
  // newest digits instead of a stale copy.
  const latest = useRef(value);
  useEffect(() => {
    latest.current = value;
  }, [value]);

  const toBoxes = (v: string) => Array.from({ length }, (_, i) => (v[i] && v[i] !== ' ' ? v[i] : ''));
  const boxes = toBoxes(value);

  const focus = (i: number) => inputs.current[Math.max(0, Math.min(i, length - 1))]?.focus();

  const current = () => toBoxes(latest.current);

  const emit = (vals: string[]) => {
    // An empty box in the middle is kept as a space so later digits stay in place;
    // callers should treat the code as complete only when it is all digits.
    const joined = vals.map((v) => v || ' ').join('').trimEnd();
    latest.current = joined;
    onChange(joined);
  };

  /** Writes `digits` starting at box `start` and returns the index after the last one written. */
  const fillFrom = (start: number, digits: string) => {
    const next = current();
    let i = start;
    for (const d of digits) {
      if (i >= length) break;
      next[i] = d;
      i++;
    }
    emit(next);
    return i;
  };

  const handleChange = (i: number, rawVal: string) => {
    const digits = rawVal.replace(/\D/g, '');
    if (!digits) {
      const next = current();
      next[i] = '';
      emit(next);
      return;
    }
    // A box may receive several digits at once (autofill from SMS/email, very fast
    // typing, or typing over a selected digit). Spread them across the boxes.
    if (digits.length >= length) {
      fillFrom(0, digits.slice(0, length));
      focus(length - 1);
      return;
    }
    // Typing into a box that already holds a digit: keep only the new keystroke.
    const prev = current()[i];
    const incoming = digits.length === 2 && prev && digits.startsWith(prev) ? digits.slice(1) : digits;
    const end = fillFrom(i, incoming);
    focus(end);
  };

  const handleKeyDown = (i: number, e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Backspace') {
      const vals = current();
      if (vals[i]) {
        vals[i] = '';
        emit(vals);
      } else if (i > 0) {
        vals[i - 1] = '';
        emit(vals);
        focus(i - 1);
      }
      e.preventDefault();
    } else if (e.key === 'ArrowLeft' && i > 0) {
      focus(i - 1);
    } else if (e.key === 'ArrowRight' && i < length - 1) {
      focus(i + 1);
    }
  };

  const handlePaste = (i: number, e: React.ClipboardEvent) => {
    e.preventDefault();
    const pasted = e.clipboardData.getData('text').replace(/\D/g, '');
    if (!pasted) return;
    // A full code always fills from the first box, wherever the cursor was.
    const start = pasted.length >= length ? 0 : i;
    const end = fillFrom(start, pasted.slice(0, length - start));
    focus(end >= length ? length - 1 : end);
  };

  return (
    <div className="flex gap-1.5 sm:gap-2 justify-center" role="group" aria-label="6-digit code">
      {Array.from({ length }).map((_, i) => (
        <input
          key={i}
          id={i === 0 ? id : undefined}
          ref={(el) => { inputs.current[i] = el; }}
          type="text"
          inputMode="numeric"
          pattern="[0-9]*"
          value={boxes[i]}
          disabled={disabled}
          autoFocus={autoFocus && i === 0}
          autoComplete="one-time-code"
          aria-label={`Digit ${i + 1}`}
          onChange={(e) => handleChange(i, e.target.value)}
          onKeyDown={(e) => handleKeyDown(i, e)}
          onPaste={(e) => handlePaste(i, e)}
          onFocus={(e) => e.target.select()}
          className={[
            'w-10 h-12 sm:w-11 sm:h-14 text-center text-2xl font-bold rounded-xl border-2 transition-all',
            'bg-slate-50 dark:bg-slate-800',
            'text-slate-900 dark:text-slate-100',
            boxes[i]
              ? 'border-primary-500 ring-2 ring-primary-500/20'
              : 'border-slate-200 dark:border-slate-700',
            'focus:outline-none focus:border-primary-500 focus:ring-2 focus:ring-primary-500/30',
            disabled ? 'opacity-50 cursor-not-allowed' : '',
          ].join(' ')}
        />
      ))}
    </div>
  );
};
