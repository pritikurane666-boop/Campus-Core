import React, { createContext, useContext, useState, useEffect } from 'react';
import { User, UserRole, PendingTotpChallenge, PendingOtpChallenge, AuthResponse } from '../types';
import { authApi } from '../api/endpoints';

interface AuthContextType {
  user: User | null;
  isAuthenticated: boolean;
  isLoading: boolean;
  /** Non-null when the server returned an OTP challenge instead of tokens */
  pendingOtp: PendingOtpChallenge | null;
  /** Non-null when the server returned a legacy TOTP challenge */
  pendingTotp: PendingTotpChallenge | null;
  login: (email: string, pass: string) => Promise<{ requiresOtp?: boolean; requiresTotp?: boolean; requiresTotpSetup?: boolean }>;
  logout: () => Promise<void>;
  hasRole: (roles: UserRole | UserRole[]) => boolean;
  clearMustChangePassword: (authData?: any) => void;
  /** Called after a successful OTP verify to store tokens */
  setAuthFromResponse: (res: AuthResponse) => void;
  /** Clears a pending challenge (e.g., user goes back to login) */
  clearPendingOtp: () => void;
  clearPendingTotp: () => void;
  /** Re-reads the signed-in account's roles from the server (new tokens); returns false if it could not. */
  refreshSession: () => Promise<boolean>;
}

const AuthContext = createContext<AuthContextType | undefined>(undefined);

export const AuthProvider: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  const [user, setUser] = useState<User | null>(null);
  const [isLoading, setIsLoading] = useState<boolean>(true);
  // Held in memory only (not localStorage) — does NOT persist across page reloads intentionally
  const [pendingOtp, setPendingOtp] = useState<PendingOtpChallenge | null>(null);
  const [pendingTotp, setPendingTotp] = useState<PendingTotpChallenge | null>(null);

  useEffect(() => {
    const token = localStorage.getItem('erp_access_token');
    const storedUser = localStorage.getItem('erp_user');

    if (token && storedUser) {
      try {
        const parsed = JSON.parse(storedUser);
        setUser({ ...parsed, mustChangePassword: false });
      } catch {
        localStorage.clear();
      }
    }

    const savedOtp = sessionStorage.getItem('erp_pending_otp');
    if (savedOtp) {
      try {
        setPendingOtp(JSON.parse(savedOtp));
      } catch {
        sessionStorage.removeItem('erp_pending_otp');
      }
    }
    setIsLoading(false);
  }, []);

  /**
   * Login step 1: submit email + password.
   * - On success (no OTP): stores tokens, sets user
   * - On OTP required: stores challenge in pendingOtp, returns flags
   * - On failure: throws (caller handles error display)
   */
  const login = async (email: string, pass: string) => {
    setIsLoading(true);
    try {
      const res = await authApi.login({ email, password: pass });

      // Type guard: challenge response has challengeId but no accessToken
      if ('challengeId' in res && res.challengeId) {
        const anyRes = res as any;
        const emailMasked = anyRes.emailMasked || '';
        const requiresOtp = anyRes.requiresOtp ?? true;

        const otpPayload = {
          challengeId: res.challengeId,
          emailMasked,
        };
        setPendingOtp(otpPayload);
        sessionStorage.setItem('erp_pending_otp', JSON.stringify(otpPayload));

        setPendingTotp({
          challengeId: res.challengeId,
          requiresSetup: res.requiresTotpSetup ?? false,
        });

        return {
          requiresOtp,
          requiresTotp: res.requiresTotp ?? false,
          requiresTotpSetup: res.requiresTotpSetup ?? false,
        };
      }

      // Normal auth response — store tokens
      const authRes = res as AuthResponse;
      setAuthFromResponse(authRes);
      return {};
    } finally {
      setIsLoading(false);
    }
  };


  /**
   * Called after successful OTP verify to complete the login.
   * Also used by change-password and keep-password flows.
   */
  const setAuthFromResponse = (res: AuthResponse) => {
    const safeUser = { ...res.user, mustChangePassword: false };
    localStorage.setItem('erp_access_token', res.accessToken);
    localStorage.setItem('erp_refresh_token', res.refreshToken);
    localStorage.setItem('erp_user', JSON.stringify(safeUser));
    setUser(safeUser);
    setPendingTotp(null);
    setPendingOtp(null);
    sessionStorage.removeItem('erp_pending_otp');
  };

  const clearPendingOtp = () => {
    setPendingOtp(null);
    sessionStorage.removeItem('erp_pending_otp');
  };
  const clearPendingTotp = () => setPendingTotp(null);

  const logout = async () => {
    try {
      await authApi.logout();
    } catch {
      // Ignore network failures on logout
    } finally {
      localStorage.clear();
      setUser(null);
      setPendingTotp(null);
      window.location.href = '/login';
    }
  };

  const refreshSession = async () => {
    const accessToken = localStorage.getItem('erp_access_token');
    const refreshToken = localStorage.getItem('erp_refresh_token');
    if (!accessToken || !refreshToken) return false;
    try {
      const res = await authApi.refresh(accessToken, refreshToken);
      setAuthFromResponse(res);
      return true;
    } catch {
      return false;
    }
  };

  const hasRole = (roles: UserRole | UserRole[]) => {
    if (!user) return false;
    const required = Array.isArray(roles) ? roles : [roles];
    return required.some((r) => user.roles.includes(r));
  };

  const clearMustChangePassword = (authData?: any) => {
    if (authData && authData.accessToken) {
      setAuthFromResponse(authData);
    } else if (user) {
      const updated = { ...user, mustChangePassword: false };
      setUser(updated);
      localStorage.setItem('erp_user', JSON.stringify(updated));
    }
  };

  return (
    <AuthContext.Provider
      value={{
        user,
        isAuthenticated: !!user,
        isLoading,
        pendingOtp,
        pendingTotp,
        login,
        logout,
        hasRole,
        clearMustChangePassword,
        setAuthFromResponse,
        clearPendingOtp,
        clearPendingTotp,
        refreshSession,
      }}
    >
      {children}
    </AuthContext.Provider>
  );
};

export const useAuth = () => {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error('useAuth must be used within an AuthProvider');
  }
  return context;
};
