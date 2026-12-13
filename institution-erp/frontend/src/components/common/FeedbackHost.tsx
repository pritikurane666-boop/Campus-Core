import React, { useEffect, useRef, useSyncExternalStore } from 'react';
import { AlertTriangle, CheckCircle2, Info, X, XCircle } from 'lucide-react';
import { dismissToast, feedbackStore } from '../../utils/feedback';

const toneStyles = {
  success: {
    icon: CheckCircle2,
    box: 'border-emerald-200 dark:border-emerald-900/60',
    iconCls: 'text-emerald-600 dark:text-emerald-400',
  },
  error: {
    icon: XCircle,
    box: 'border-red-200 dark:border-red-900/60',
    iconCls: 'text-red-600 dark:text-red-400',
  },
  info: {
    icon: Info,
    box: 'border-primary-200 dark:border-primary-900/60',
    iconCls: 'text-primary-600 dark:text-primary-400',
  },
} as const;

/** Renders toasts and the confirm dialog queued through utils/feedback. Mount once. */
export const FeedbackHost: React.FC = () => {
  const { toasts, confirm } = useSyncExternalStore(feedbackStore.subscribe, feedbackStore.getSnapshot);
  const confirmBtn = useRef<HTMLButtonElement | null>(null);

  useEffect(() => {
    if (!confirm) return;
    confirmBtn.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') confirm.resolve(false);
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [confirm]);

  const danger = confirm?.tone === 'danger';

  return (
    <>
      {/* Toasts: bottom-centre on phones, top-right on desktop. A page with a sticky action bar sets
          --toast-offset (its height) so toasts sit above the bar instead of over it. */}
      <div
        aria-live="polite"
        style={{ '--toast-bottom': 'calc(var(--toast-offset, 0px) + 1rem)' } as React.CSSProperties}
        className="fixed z-[70] inset-x-3 bottom-[var(--toast-bottom)] sm:bottom-auto sm:top-4 sm:right-4 sm:left-auto sm:w-96 flex flex-col gap-2 pointer-events-none"
      >
        {toasts.map((t) => {
          const s = toneStyles[t.tone];
          const Icon = s.icon;
          return (
            <div
              key={t.id}
              role={t.tone === 'error' ? 'alert' : 'status'}
              className={`pointer-events-auto flex items-start gap-3 rounded-xl border bg-white dark:bg-slate-900 shadow-lg px-4 py-3 animate-slide-up ${s.box}`}
            >
              <Icon className={`w-5 h-5 shrink-0 mt-0.5 ${s.iconCls}`} aria-hidden="true" />
              <p className="flex-1 text-sm text-slate-800 dark:text-slate-100 break-words">{t.message}</p>
              <button
                type="button"
                onClick={() => dismissToast(t.id)}
                aria-label="Dismiss message"
                className="p-0.5 rounded text-slate-400 hover:text-slate-600 dark:hover:text-slate-200"
              >
                <X className="w-4 h-4" />
              </button>
            </div>
          );
        })}
      </div>

      {confirm && (
        <div className="fixed inset-0 z-[60] flex items-end sm:items-center justify-center p-3 sm:p-4">
          <div className="fixed inset-0 bg-slate-900/60 backdrop-blur-sm animate-fade-in" onClick={() => confirm.resolve(false)} />
          <div
            role="alertdialog"
            aria-modal="true"
            aria-labelledby={`confirm-title-${confirm.id}`}
            aria-describedby={confirm.message ? `confirm-msg-${confirm.id}` : undefined}
            className="relative z-10 w-full max-w-md bg-white dark:bg-slate-900 rounded-2xl shadow-2xl border border-slate-200 dark:border-slate-800 p-5 sm:p-6 animate-scale-in"
          >
            <div className="flex items-start gap-3">
              {danger && (
                <div className="w-10 h-10 rounded-full bg-red-50 dark:bg-red-950/40 flex items-center justify-center shrink-0">
                  <AlertTriangle className="w-5 h-5 text-red-600 dark:text-red-400" aria-hidden="true" />
                </div>
              )}
              <div className="min-w-0">
                <h3 id={`confirm-title-${confirm.id}`} className="text-base font-semibold text-slate-900 dark:text-slate-100">
                  {confirm.title}
                </h3>
                {confirm.message && (
                  <p id={`confirm-msg-${confirm.id}`} className="mt-1.5 text-sm text-slate-600 dark:text-slate-400 whitespace-pre-line">
                    {confirm.message}
                  </p>
                )}
              </div>
            </div>
            <div className="mt-6 flex flex-col-reverse sm:flex-row sm:justify-end gap-2">
              <button
                type="button"
                onClick={() => confirm.resolve(false)}
                className="px-4 py-2.5 rounded-xl text-sm font-semibold text-slate-700 dark:text-slate-200 bg-slate-100 hover:bg-slate-200 dark:bg-slate-800 dark:hover:bg-slate-700"
              >
                {confirm.cancelLabel || 'Cancel'}
              </button>
              <button
                ref={confirmBtn}
                type="button"
                onClick={() => confirm.resolve(true)}
                className={`px-4 py-2.5 rounded-xl text-sm font-semibold text-white focus:outline-none focus:ring-2 focus:ring-offset-2 ${
                  danger
                    ? 'bg-red-600 hover:bg-red-700 focus:ring-red-500'
                    : 'bg-primary-600 hover:bg-primary-700 focus:ring-primary-500'
                }`}
              >
                {confirm.confirmLabel || 'OK'}
              </button>
            </div>
          </div>
        </div>
      )}
    </>
  );
};

export default FeedbackHost;
