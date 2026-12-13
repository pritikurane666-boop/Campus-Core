/**
 * In-app replacements for window.alert / window.confirm.
 *
 *   toast.success('Class created.');
 *   toast.error(getErrorMessage(err));
 *   if (await confirmDialog({ title: 'Delete class?', message: '…', confirmLabel: 'Delete', tone: 'danger' })) { … }
 *
 * <FeedbackHost /> (mounted once in App) renders whatever is queued here.
 */

export type ToastTone = 'success' | 'error' | 'info';

export interface ToastItem {
  id: number;
  tone: ToastTone;
  message: string;
}

export interface ConfirmOptions {
  title: string;
  message?: string;
  confirmLabel?: string;
  cancelLabel?: string;
  /** 'danger' paints the confirm button red (delete, deactivate, remove). */
  tone?: 'danger' | 'default';
}

export interface ConfirmRequest extends ConfirmOptions {
  id: number;
  resolve: (ok: boolean) => void;
}

interface FeedbackState {
  toasts: ToastItem[];
  confirm: ConfirmRequest | null;
}

let state: FeedbackState = { toasts: [], confirm: null };
const listeners = new Set<() => void>();
let nextId = 1;

const set = (next: Partial<FeedbackState>) => {
  state = { ...state, ...next };
  listeners.forEach((l) => l());
};

export const feedbackStore = {
  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => {
      listeners.delete(listener);
    };
  },
  getSnapshot: () => state,
};

export const dismissToast = (id: number) => set({ toasts: state.toasts.filter((t) => t.id !== id) });

const push = (tone: ToastTone, message: string) => {
  const id = nextId++;
  // Keep at most 3 on screen so a burst of messages can't cover the page.
  set({ toasts: [...state.toasts, { id, tone, message }].slice(-3) });
  window.setTimeout(() => dismissToast(id), tone === 'error' ? 7000 : 4000);
  return id;
};

export const toast = {
  success: (message: string) => push('success', message),
  error: (message: string) => push('error', message),
  info: (message: string) => push('info', message),
};

/** Shows an in-app confirm dialog; resolves true when the user confirms. */
export const confirmDialog = (options: ConfirmOptions): Promise<boolean> =>
  new Promise((resolve) => {
    // A second request replaces (and cancels) any dialog still open.
    state.confirm?.resolve(false);
    set({
      confirm: {
        ...options,
        id: nextId++,
        resolve: (ok: boolean) => {
          set({ confirm: null });
          resolve(ok);
        },
      },
    });
  });
