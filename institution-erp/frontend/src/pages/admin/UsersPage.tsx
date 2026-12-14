import React, { useMemo, useState } from 'react';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { adminApi } from '../../api/endpoints';
import { User } from '../../types';
import DataTable from '../../components/ui/DataTable';
import Modal from '../../components/ui/Modal';
import { Shield, Plus, Search, CheckCircle, XCircle, Key, Filter, RefreshCw, Trash2, X, Power } from 'lucide-react';
import { Link } from 'react-router-dom';
import { getErrorMessage } from '../../utils/errorMessage';
import { useAuth } from '../../store/authContext';

import { toast, confirmDialog } from '../../utils/feedback';
import { naturalCompare } from '../../utils/format';
import { CredentialSlipModal, CredentialSlipData } from '../../components/common/CredentialSlipModal';

const ALL_ROLES = ['HOD', 'Teacher'];

export const UsersPage: React.FC = () => {
  const queryClient = useQueryClient();
  const { user: currentUser, refreshSession } = useAuth();
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState('');
  const [roleFilter, setRoleFilter] = useState('');
  const [isAddUserModalOpen, setIsAddUserModalOpen] = useState(false);

  // Password reset modal state
  const [resetModalUser, setResetModalUser] = useState<User | null>(null);
  const [newPassword, setNewPassword] = useState('');

  // Login details shown once after creating an account or resetting a password
  const [credentialSlip, setCredentialSlip] = useState<CredentialSlipData | null>(null);

  // Edit roles modal state
  const [editRolesUser, setEditRolesUser] = useState<User | null>(null);
  const [selectedRoles, setSelectedRoles] = useState<string[]>([]);

  // Form states for Create User
  const [firstName, setFirstName] = useState('');
  const [lastName, setLastName] = useState('');
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [role, setRole] = useState('Teacher');

  // Accounts show up on several pages (teacher list, student list, class teacher names,
  // dashboard counts), so refresh all of them after any account change.
  const invalidateAccountViews = () => {
    for (const key of [
      'users-list',
      'teachers-list',
      'students-list',
      'portal-students-list',
      'students-search',
      'classes-list',
      'admin-dashboard',
    ]) {
      queryClient.invalidateQueries({ queryKey: [key] });
    }
  };

  // Number of HOD accounts: the last HOD cannot lose the role, so its × is hidden.
  const { data: hodPage } = useQuery({
    queryKey: ['users-list', 'hod-count'],
    queryFn: () => adminApi.getUsers({ page: 1, pageSize: 1, role: 'HOD' }),
  });
  const hodCount = hodPage?.totalCount;

  const { data, isLoading, refetch } = useQuery({
    queryKey: ['users-list', page, search, roleFilter],
    queryFn: () => adminApi.getUsers({
      page,
      pageSize: 10,
      search: search || undefined,
      role: roleFilter || undefined,
    }),
  });

  const toggleStatusMutation = useMutation({
    mutationFn: ({ id, isActive }: { id: string; isActive: boolean }) =>
      adminApi.updateUserStatus(id, isActive),
    onSuccess: (_res, vars) => {
      invalidateAccountViews();
      toast.success(vars.isActive ? 'Account activated.' : 'Account deactivated.');
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  const createUserMutation = useMutation({
    mutationFn: (userData: { firstName: string; lastName: string; email: string; password: string; roles: string[] }) =>
      adminApi.createUser(userData),
    onSuccess: (created, sent) => {
      invalidateAccountViews();
      setIsAddUserModalOpen(false);
      setFirstName('');
      setLastName('');
      setEmail('');
      setPassword('');
      setCredentialSlip({
        title: 'Account created: login details',
        fullName: created?.fullName || `${sent.firstName} ${sent.lastName}`.trim(),
        role: sent.roles.join(', '),
        identifier: sent.email,
        email: sent.email,
        temporaryPassword: sent.password,
        mustChangePassword: true,
      });
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  const resetPasswordMutation = useMutation({
    mutationFn: ({ id, pass }: { id: string; pass: string }) =>
      adminApi.resetUserPassword(id, pass),
    onSuccess: (_res, vars) => {
      const u = resetModalUser;
      setResetModalUser(null);
      if (u) {
        setCredentialSlip({
          title: 'Password reset: new login details',
          fullName: nameOf(u),
          role: (u.roles || []).join(', '),
          identifier: u.email,
          email: u.email,
          temporaryPassword: vars.pass,
          mustChangePassword: true,
        });
      }
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  // Changing your own roles invalidates your sign-in: swap it for a fresh one so the menus update without signing out.
  const refreshOwnSession = async (what: string) => {
    const ok = await refreshSession();
    if (ok) toast.success(`${what} Your session was refreshed, so the menus now match your new roles.`);
    else toast.error(`${what} Please sign out and sign in again to see the menus for your new roles.`);
  };

  const updateRolesMutation = useMutation({
    mutationFn: ({ id, roles }: { id: string; roles: string[] }) =>
      adminApi.updateUserRoles(id, roles),
    onSuccess: async (_res, vars) => {
      setEditRolesUser(null);
      // Swap the tokens before anything refetches with the old one (two refreshes at once would look like token theft).
      if (vars.id === currentUser?.id) await refreshOwnSession('Your roles were updated.');
      else toast.success('Roles updated.');
      invalidateAccountViews();
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  // Removing a single role (the × on a role chip)
  const removeRoleMutation = useMutation({
    mutationFn: ({ id, roles }: { id: string; roles: string[] }) =>
      adminApi.updateUserRoles(id, roles),
    onSuccess: async (_res, vars) => {
      if (vars.id === currentUser?.id) await refreshOwnSession('Role removed.');
      else toast.success('Role removed.');
      invalidateAccountViews();
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  const deleteUserMutation = useMutation({
    mutationFn: (id: string) => adminApi.deleteUser(id),
    onSuccess: (res) => {
      invalidateAccountViews();
      toast.success(res?.message || 'Account deleted.');
    },
    onError: (err: any) => {
      toast.error(getErrorMessage(err));
    },
  });

  const nameOf = (u: User) => u.fullName || `${u.firstName} ${u.lastName}`.trim() || u.email;

  // Same rule as the Teacher form: first three letters of the first name + "$123" (e.g. sar$123).
  const standardPassword = (first: string) => {
    const letters = first.replace(/[^a-z]/gi, '').toLowerCase();
    return `${(letters.slice(0, 3) || 'usr').padEnd(3, 'x')}$123`;
  };

  // Stable order: by name, so rows don't jump around after a role or status change.
  const rows = useMemo(() => [...(data?.items ?? [])].sort((a, b) => naturalCompare(nameOf(a), nameOf(b))), [data]);

  const handleDeleteUser = async (u: User) => {
    const ok = await confirmDialog({
      title: `Delete the account of ${nameOf(u)}?`,
      message: `${u.email}\nThey will be signed out and can no longer log in.${
        u.roles?.includes('Teacher') ? ' Their teacher profile, class and subject allocations and timetable slots are removed too.' : ''
      }`,
      confirmLabel: 'Delete account',
      tone: 'danger',
    });
    if (ok) deleteUserMutation.mutate(u.id);
  };

  const handleRemoveRole = (u: User, r: string) => {
    const remaining = (u.roles || []).filter((x) => x !== r);
    if (remaining.length === 0) {
      toast.error(`${r} is the only role of ${nameOf(u)}. To remove it, delete the account instead.`);
      return;
    }
    void confirmDialog({
      title: `Remove the ${r} role from ${nameOf(u)}?`,
      confirmLabel: 'Remove role',
      tone: 'danger',
    }).then((ok) => ok && removeRoleMutation.mutate({ id: u.id, roles: remaining }));
  };

  const handleToggleActive = async (u: User) => {
    const activate = !u.isActive;
    const ok = await confirmDialog(
      activate
        ? { title: `Activate ${nameOf(u)}?`, message: 'They will be able to sign in again.', confirmLabel: 'Activate' }
        : {
            title: `Deactivate ${nameOf(u)}?`,
            message: 'They will be signed out and cannot sign in until you activate the account again.',
            confirmLabel: 'Deactivate',
            tone: 'danger',
          }
    );
    if (ok) toggleStatusMutation.mutate({ id: u.id, isActive: activate });
  };

  const roleChipClass = (r: string) =>
    r === 'HOD' ? 'bg-purple-100 text-purple-800' : r === 'Teacher' ? 'bg-blue-100 text-blue-800' : 'bg-slate-100 text-slate-700';

  const canRemoveRole = (row: User, r: string) => {
    if ((row.roles?.length ?? 0) < 2) return false;
    if (r !== 'HOD') return true;
    // You can't take HOD away from yourself, nor from the only HOD left.
    if (row.id === currentUser?.id) return false;
    return hodCount === undefined || hodCount > 1;
  };

  const renderRoleChips = (row: User) => (
    <div className="flex flex-wrap gap-1">
      {row.roles?.map((r) => (
        <span key={r} className={`inline-flex items-center rounded px-2 py-0.5 text-[11px] font-bold ${roleChipClass(r)}`}>
          {r}
          {canRemoveRole(row, r) && (
            <button
              type="button"
              onClick={() => handleRemoveRole(row, r)}
              disabled={removeRoleMutation.isPending}
              className="ml-1 rounded p-0.5 hover:bg-black/10 disabled:opacity-50"
              title={`Remove the ${r} role`}
              aria-label={`Remove the ${r} role from ${nameOf(row)}`}
            >
              <X className="h-3 w-3" />
            </button>
          )}
        </span>
      ))}
    </div>
  );

  const renderStatus = (row: User) => (
    <span
      className={`inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 text-[11px] font-semibold ${
        row.isActive ? 'bg-emerald-100 text-emerald-800' : 'bg-rose-100 text-rose-800'
      }`}
    >
      {row.isActive ? <CheckCircle className="h-3 w-3" /> : <XCircle className="h-3 w-3" />}
      {row.isActive ? 'Active' : 'Deactivated'}
    </span>
  );

  const renderActions = (row: User) => {
    const isSelf = row.id === currentUser?.id;
    return (
      <div className="flex flex-wrap items-center gap-2">
        <button
          type="button"
          onClick={() => handleOpenEditRoles(row)}
          aria-label={`Change roles for ${nameOf(row)}`}
          className="inline-flex items-center gap-1 rounded-lg bg-indigo-50 px-2.5 py-1.5 text-xs font-semibold text-indigo-700 hover:bg-indigo-100"
        >
          <Shield className="h-3.5 w-3.5" />
          Roles
        </button>
        <button
          type="button"
          onClick={() => {
            setResetModalUser(row);
            setNewPassword('');
          }}
          aria-label={`Reset password for ${nameOf(row)}`}
          className="inline-flex items-center gap-1 rounded-lg bg-slate-100 px-2.5 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-200"
        >
          <Key className="h-3.5 w-3.5" />
          Reset password
        </button>
        {!isSelf && (
          <button
            type="button"
            onClick={() => handleToggleActive(row)}
            disabled={toggleStatusMutation.isPending}
            aria-label={`${row.isActive ? 'Deactivate' : 'Activate'} ${nameOf(row)}`}
            className={`inline-flex items-center gap-1 rounded-lg px-2.5 py-1.5 text-xs font-semibold disabled:opacity-50 ${
              row.isActive ? 'bg-amber-50 text-amber-800 hover:bg-amber-100' : 'bg-emerald-50 text-emerald-700 hover:bg-emerald-100'
            }`}
          >
            <Power className="h-3.5 w-3.5" />
            {row.isActive ? 'Deactivate' : 'Activate'}
          </button>
        )}
        {!isSelf && (
          <button
            type="button"
            onClick={() => handleDeleteUser(row)}
            disabled={deleteUserMutation.isPending}
            aria-label={`Delete the account of ${nameOf(row)}`}
            className="inline-flex items-center gap-1 rounded-lg bg-rose-50 px-2.5 py-1.5 text-xs font-semibold text-rose-700 hover:bg-rose-100"
          >
            <Trash2 className="h-3.5 w-3.5" />
            Delete
          </button>
        )}
      </div>
    );
  };

  const handleOpenEditRoles = (user: User) => {
    setEditRolesUser(user);
    setSelectedRoles(user.roles ? [...user.roles] : []);
  };

  const toggleRoleSelection = (r: string) => {
    if (selectedRoles.includes(r) && r === 'HOD' && editRolesUser?.id === currentUser?.id) {
      toast.error('You cannot remove the HOD role from your own account.');
      return;
    }
    if (selectedRoles.includes(r)) {
      if (selectedRoles.length === 1) {
        toast.error('A user must have at least one role assigned.');
        return;
      }
      setSelectedRoles(selectedRoles.filter((item) => item !== r));
    } else {
      setSelectedRoles([...selectedRoles, r]);
    }
  };

  const columns = [
    {
      header: 'Name & email',
      accessor: (row: User) => (
        <div>
          <p className="font-semibold text-slate-900">
            {nameOf(row)}
            {row.id === currentUser?.id && <span className="ml-1.5 text-xs font-normal text-slate-500">(you)</span>}
          </p>
          <p className="text-xs text-slate-500 font-mono break-all">{row.email}</p>
        </div>
      ),
    },
    { header: 'Roles', accessor: renderRoleChips },
    { header: 'Status', accessor: renderStatus },
    { header: 'Actions', accessor: renderActions },
  ];

  const renderMobileCard = (row: User) => (
    <div className="space-y-2.5">
      <div className="flex items-start justify-between gap-3">
        <div className="min-w-0">
          <p className="font-semibold text-slate-900">
            {nameOf(row)}
            {row.id === currentUser?.id && <span className="ml-1.5 text-xs font-normal text-slate-500">(you)</span>}
          </p>
          <p className="text-xs text-slate-500 font-mono break-all">{row.email}</p>
        </div>
        {renderStatus(row)}
      </div>
      {renderRoleChips(row)}
      {renderActions(row)}
    </div>
  );

  return (
    <div className="space-y-6">
      {/* Header */}
      <div className="flex flex-col justify-between gap-4 sm:flex-row sm:items-center">
        <div>
          <h1 className="text-2xl font-bold tracking-tight text-slate-900">Staff & Roles Management</h1>
          <p className="text-sm text-slate-500">
            Create staff accounts, change roles, reset passwords and turn accounts on or off
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={() => refetch()}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm font-semibold text-slate-700 hover:bg-slate-50"
          >
            <RefreshCw className="h-4 w-4" />
            Refresh
          </button>
          <button
            onClick={() => setIsAddUserModalOpen(true)}
            className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-semibold text-white shadow-sm hover:bg-indigo-700"
          >
            <Plus className="h-4 w-4" />
            Create account
          </button>
        </div>
      </div>

      {/* Filter and Search Bar */}
      <div className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-4">
        <div className="relative w-full md:max-w-md">
          <Search className="absolute left-3 top-2.5 h-4 w-4 text-slate-400" />
          <input
            type="text"
            placeholder="Search by name or email"
            value={search}
            onChange={(e) => {
              setSearch(e.target.value);
              setPage(1);
            }}
            className="w-full rounded-lg border border-slate-300 py-2 pl-9 pr-4 text-xs focus:border-indigo-500 focus:outline-none"
          />
        </div>

        <div className="flex items-center gap-2">
          <Filter className="h-4 w-4 text-slate-400" />
          <label htmlFor="users-role-filter" className="text-xs font-semibold text-slate-600">Role:</label>
          <select
            id="users-role-filter"
            value={roleFilter}
            onChange={(e) => {
              setRoleFilter(e.target.value);
              setPage(1);
            }}
            className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 focus:border-indigo-500 focus:outline-none"
          >
            <option value="">All Roles</option>
            <option value="HOD">HOD (Head of Department)</option>
            <option value="Teacher">Teacher</option>
          </select>
        </div>
      </div>

      {/* Table */}
      <DataTable
        columns={columns}
        data={rows}
        isLoading={isLoading}
        page={page}
        totalPages={data?.totalPages || 1}
        onPageChange={setPage}
        mobileCard={renderMobileCard}
        emptyMessage="No accounts match your search."
      />

      {/* Create User Modal */}
      <Modal
        isOpen={isAddUserModalOpen}
        onClose={() => setIsAddUserModalOpen(false)}
        title="Create account"
      >
        <div className="space-y-4">
          <p className="rounded-lg bg-blue-50 p-3 text-xs text-blue-800">
            Adding a teacher? Use{' '}
            <Link to="/teachers" className="font-semibold underline" onClick={() => setIsAddUserModalOpen(false)}>
              Teachers &amp; Staff
            </Link>{' '}
            instead, so they also get a teacher profile and can be given classes.
          </p>
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label htmlFor="new-user-first" className="block text-xs font-semibold text-slate-700">First Name *</label>
              <input
                id="new-user-first"
                type="text"
                value={firstName}
                onChange={(e) => setFirstName(e.target.value)}
                placeholder="e.g. Eleanor"
                className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs focus:border-indigo-500 focus:outline-none"
              />
            </div>
            <div>
              <label htmlFor="new-user-last" className="block text-xs font-semibold text-slate-700">Last Name *</label>
              <input
                id="new-user-last"
                type="text"
                value={lastName}
                onChange={(e) => setLastName(e.target.value)}
                placeholder="e.g. Vance"
                className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs focus:border-indigo-500 focus:outline-none"
              />
            </div>
          </div>

          <div>
            <label htmlFor="new-user-email" className="block text-xs font-semibold text-slate-700">Email Address *</label>
            <input
              id="new-user-email"
              type="email"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              placeholder="e.g. e.vance@institution.edu"
              className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs focus:border-indigo-500 focus:outline-none"
            />
          </div>

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label htmlFor="new-user-role" className="block text-xs font-semibold text-slate-700">Initial Role *</label>
              <select
                id="new-user-role"
                value={role}
                onChange={(e) => setRole(e.target.value)}
                className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs focus:border-indigo-500 focus:outline-none"
              >
                <option value="Teacher">Teacher</option>
                <option value="HOD">HOD (Head of Department)</option>
              </select>
            </div>
            <div>
              <label htmlFor="new-user-password" className="block text-xs font-semibold text-slate-700">
                Initial login password (optional)
              </label>
              <input
                id="new-user-password"
                type="text"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder="Leave blank to use the standard password"
                aria-describedby="new-user-password-help"
                className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs font-mono focus:border-indigo-500 focus:outline-none"
              />
            </div>
          </div>
          <p id="new-user-password-help" className="-mt-2 text-[11px] text-slate-500">
            If left blank, the password is the first three letters of the first name, in lowercase, followed by $123 (e.g.{' '}
            <span className="font-mono font-semibold text-indigo-600">{standardPassword(firstName || 'Sarah')}</span>
            {firstName ? '' : ' for Sarah'}). You will see the login details after the account is created; they must
            change the password when they first sign in.
          </p>

          <div className="flex justify-end gap-2 border-t border-slate-200 pt-4">
            <button
              type="button"
              onClick={() => setIsAddUserModalOpen(false)}
              className="rounded-lg border border-slate-300 px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
            >
              Cancel
            </button>
            <button
              type="button"
              disabled={!firstName.trim() || !lastName.trim() || !email.trim() || createUserMutation.isPending}
              onClick={() =>
                createUserMutation.mutate({
                  firstName: firstName.trim(),
                  lastName: lastName.trim(),
                  email: email.trim(),
                  password: password.trim() || standardPassword(firstName),
                  roles: [role],
                })
              }
              className="rounded-lg bg-indigo-600 px-4 py-1.5 text-xs font-semibold text-white hover:bg-indigo-700 disabled:opacity-50"
            >
              {createUserMutation.isPending ? 'Creating...' : 'Create Account'}
            </button>
          </div>
        </div>
      </Modal>

      {/* Edit Roles Modal */}
      {editRolesUser && (
        <Modal
          isOpen={!!editRolesUser}
          onClose={() => setEditRolesUser(null)}
          title={`Edit roles: ${nameOf(editRolesUser)}`}
        >
          <div className="space-y-4">
            <p className="text-xs text-slate-500">
              Choose what this person can do. HOD can manage the whole college; Teacher can mark attendance and enter marks for their classes.
            </p>

            <div className="grid grid-cols-1 sm:grid-cols-2 gap-2">
              {ALL_ROLES.map((r) => {
                const isSelected = selectedRoles.includes(r);
                return (
                  <button
                    key={r}
                    type="button"
                    onClick={() => toggleRoleSelection(r)}
                    aria-pressed={isSelected}
                    className={`flex items-center justify-between rounded-lg border p-2.5 text-xs font-semibold transition-all ${
                      isSelected
                        ? 'border-indigo-600 bg-indigo-50 text-indigo-900 shadow-sm'
                        : 'border-slate-200 bg-white text-slate-700 hover:bg-slate-50'
                    }`}
                  >
                    <span>{r === 'HOD' ? 'HOD (Head of Department)' : r}</span>
                    {isSelected && <CheckCircle className="h-4 w-4 text-indigo-600" />}
                  </button>
                );
              })}
            </div>

            <div className="flex justify-end gap-2 border-t border-slate-200 pt-4">
              <button
                type="button"
                onClick={() => setEditRolesUser(null)}
                className="rounded-lg border border-slate-300 px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
              >
                Cancel
              </button>
              <button
                type="button"
                disabled={selectedRoles.length === 0 || updateRolesMutation.isPending}
                onClick={() =>
                  updateRolesMutation.mutate({
                    id: editRolesUser.id,
                    roles: selectedRoles,
                  })
                }
                className="rounded-lg bg-indigo-600 px-4 py-1.5 text-xs font-semibold text-white hover:bg-indigo-700 disabled:opacity-50"
              >
                {updateRolesMutation.isPending ? 'Saving...' : 'Save Roles'}
              </button>
            </div>
          </div>
        </Modal>
      )}

      {/* Reset Password Modal */}
      {resetModalUser && (
        <Modal
          isOpen={!!resetModalUser}
          onClose={() => setResetModalUser(null)}
          title={`Reset password: ${nameOf(resetModalUser)}`}
        >
          <div className="space-y-4">
            <div className="rounded-lg bg-amber-50 p-3 text-xs text-amber-800">
              The old password for <span className="font-mono font-bold break-all">{resetModalUser.email}</span> stops
              working straight away. You will see the new login details next; share them with the person. They must
              change the password when they sign in.
            </div>

            <div>
              <label htmlFor="reset-user-password" className="block text-xs font-semibold text-slate-700">New password *</label>
              <input
                id="reset-user-password"
                type="text"
                autoFocus
                value={newPassword}
                onChange={(e) => setNewPassword(e.target.value)}
                placeholder="At least 8 characters"
                className="mt-1 w-full rounded-lg border border-slate-300 p-2 text-xs font-mono focus:border-indigo-500 focus:outline-none"
              />
            </div>

            <div className="flex justify-end gap-2 border-t border-slate-200 pt-4">
              <button
                type="button"
                onClick={() => setResetModalUser(null)}
                className="rounded-lg border border-slate-300 px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
              >
                Cancel
              </button>
              <button
                type="button"
                disabled={newPassword.trim().length < 8 || resetPasswordMutation.isPending}
                onClick={() =>
                  resetPasswordMutation.mutate({
                    id: resetModalUser.id,
                    pass: newPassword.trim(),
                  })
                }
                className="rounded-lg bg-indigo-600 px-4 py-1.5 text-xs font-semibold text-white hover:bg-indigo-700 disabled:opacity-50"
              >
                {resetPasswordMutation.isPending ? 'Resetting...' : 'Reset password'}
              </button>
            </div>
          </div>
        </Modal>
      )}

      <CredentialSlipModal isOpen={!!credentialSlip} onClose={() => setCredentialSlip(null)} data={credentialSlip} />
    </div>
  );
};

export default UsersPage;
