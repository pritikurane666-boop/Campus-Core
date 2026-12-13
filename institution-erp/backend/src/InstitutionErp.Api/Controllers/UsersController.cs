using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.Common.Models;
using InstitutionErp.Application.Common.Utils;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;
using InstitutionErp.Api.Services;

namespace InstitutionErp.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Roles = "HOD")]
public class UsersController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly INotificationSender _notificationSender;
    private readonly IAuditLogService _auditLogService;
    private readonly ICurrentUserService _currentUserService;
    private readonly IMemoryCache _cache;
    private readonly ISequenceGenerator _sequenceGenerator;

    public UsersController(
        ApplicationDbContext db,
        IPasswordHasher passwordHasher,
        INotificationSender notificationSender,
        IAuditLogService auditLogService,
        ICurrentUserService currentUserService,
        IMemoryCache cache,
        ISequenceGenerator? sequenceGenerator = null)
    {
        _sequenceGenerator = sequenceGenerator ?? new DatabaseSequenceGenerator(db);
        _db = db;
        _passwordHasher = passwordHasher;
        _notificationSender = notificationSender;
        _auditLogService = auditLogService;
        _currentUserService = currentUserService;
        _cache = cache;
    }

    private static bool IsHodRole(string role) => role.Equals("HOD", StringComparison.OrdinalIgnoreCase);

    /// <summary>Active HOD accounts other than the given one (soft-deleted users are hidden by the query filter).</summary>
    private Task<int> CountOtherActiveHodsAsync(Guid exceptUserId) =>
        _db.Users.CountAsync(u => u.Id != exceptUserId && u.IsActive &&
                                  u.UserRoles.Any(ur => ur.Role.Name.ToLower() == "hod"));

    /// <summary>
    /// An account with the Teacher role needs a Teacher profile to be allocated to classes and to use the teacher
    /// pages. Creates one (next employee code, Active) when it is missing; the caller saves.
    /// </summary>
    private async Task<Teacher?> EnsureTeacherProfileAsync(User user)
    {
        var existing = await _db.Teachers.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.UserId == user.Id);
        if (existing != null)
        {
            if (existing.IsDeleted || existing.Status != TeacherStatus.Active)
            {
                existing.IsDeleted = false;
                existing.Status = TeacherStatus.Active;
            }
            return existing;
        }

        var teacher = new Teacher
        {
            UserId = user.Id,
            EmployeeCode = await _sequenceGenerator.NextTeacherEmployeeCodeAsync(),
            JoiningDate = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc),
            Status = TeacherStatus.Active
        };
        _db.Teachers.Add(teacher);
        return teacher;
    }

    /// <summary>One entry per known role, whatever the casing or repetition ("hod", "HOD", "HOD" -> "HOD").</summary>
    private static List<Role> ResolveRoles(IEnumerable<string> requested, List<Role> allRoles) =>
        requested
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(r => allRoles.FirstOrDefault(role => role.Name.Equals(r, StringComparison.OrdinalIgnoreCase)))
            .Where(r => r != null)
            .Select(r => r!)
            .GroupBy(r => r.Id)
            .Select(g => g.First())
            .ToList();

    private static bool IsTeacherRole(string role) => role.Equals("Teacher", StringComparison.OrdinalIgnoreCase);

    [HttpGet]
    public async Task<ActionResult<PagedResult<UserDto>>> GetUsers(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string? search = null,
        [FromQuery] string? role = null)
    {
        var query = _db.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .Where(u => !u.UserRoles.Any(ur => ur.Role.Name.ToLower() == "student"))
            .AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.ToLower();
            query = query.Where(u => u.FirstName.ToLower().Contains(s) ||
                                     u.LastName.ToLower().Contains(s) ||
                                     u.Email.ToLower().Contains(s));
        }

        if (!string.IsNullOrWhiteSpace(role))
        {
            var r = role.ToLower();
            query = query.Where(u => u.UserRoles.Any(ur => ur.Role.Name.ToLower() == r));
        }

        var total = await query.CountAsync();
        var users = await query
            .OrderByDescending(u => u.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(u => new UserDto
            {
                Id = u.Id,
                Email = u.Email,
                FirstName = u.FirstName,
                LastName = u.LastName,
                FullName = u.FullName,
                PhoneNumber = u.PhoneNumber,
                AvatarUrl = u.AvatarUrl,
                IsActive = u.IsActive,
                Roles = u.UserRoles.Select(ur => ur.Role.Name).ToList()
            })
            .ToListAsync();

        return Ok(PagedResult<UserDto>.Create(users, total, page, pageSize));
    }

    [HttpPost]
    public async Task<ActionResult<UserDto>> CreateUser([FromBody] CreateUserRequest request)
    {
        if (request.Roles == null || request.Roles.Count == 0 ||
            request.Roles.Any(r => r == null || (!r.Trim().Equals("HOD", StringComparison.OrdinalIgnoreCase) && !r.Trim().Equals("Teacher", StringComparison.OrdinalIgnoreCase))))
        {
            return BadRequest(new { message = "Only HOD and Teacher roles can be assigned." });
        }

        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == request.Email.ToLower()))
        {
            return BadRequest(new { message = "Email already in use." });
        }

        // Accounts deleted before emails were freed on delete still hold their address; release it now.
        var deletedHolders = await _db.Users.IgnoreQueryFilters()
            .Where(u => u.IsDeleted && u.Email.ToLower() == request.Email.ToLower())
            .ToListAsync();
        foreach (var old in deletedHolders) old.Email = DeletedAccount.EmailFor(old.Id);

        var password = string.IsNullOrWhiteSpace(request.Password)
            ? PasswordGenerator.Generate(14)
            : request.Password;

        var user = new User
        {
            Email = request.Email,
            FirstName = request.FirstName,
            LastName = request.LastName,
            PhoneNumber = request.PhoneNumber,
            PasswordHash = _passwordHasher.HashPassword(password),
            DefaultPassword = password,
            MustChangePassword = true,
            IsActive = true
        };

        var allRoles = await _db.Roles.ToListAsync();
        var roles = ResolveRoles(request.Roles, allRoles);
        if (roles.Count == 0)
        {
            return BadRequest(new { message = "None of the requested roles exist." });
        }
        foreach (var role in roles)
        {
            user.UserRoles.Add(new UserRole { RoleId = role.Id });
        }
        var roleNames = roles.Select(r => r.Name).ToList();

        _db.Users.Add(user);
        Teacher? teacherProfile = null;
        if (roleNames.Any(IsTeacherRole))
        {
            teacherProfile = await EnsureTeacherProfileAsync(user);
        }
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("CreateUser", "User", user.Id.ToString(), null,
            new { email = user.Email, roles = roleNames, teacherEmployeeCode = teacherProfile?.EmployeeCode });
        DashboardCache.Invalidate(_cache);

        return CreatedAtAction(nameof(GetUsers), new { id = user.Id }, new UserDto
        {
            Id = user.Id,
            Email = user.Email,
            FirstName = user.FirstName,
            LastName = user.LastName,
            FullName = user.FullName,
            PhoneNumber = user.PhoneNumber,
            IsActive = user.IsActive,
            Roles = roleNames
        });
    }

    [HttpPut("{id}/status")]
    public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] UpdateUserStatusRequest request)
    {
        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return NotFound(new { message = "Account not found." });

        var deactivating = user.IsActive && !request.IsActive;
        if (deactivating)
        {
            if (user.Id == _currentUserService.UserId)
            {
                return BadRequest(new { message = "You cannot deactivate your own account." });
            }
            if (user.UserRoles.Any(ur => IsHodRole(ur.Role.Name)) && await CountOtherActiveHodsAsync(user.Id) == 0)
            {
                return BadRequest(new { message = "This is the last active HOD and cannot be deactivated. Give another account the HOD role first." });
            }
        }

        var oldStatus = user.IsActive;
        user.IsActive = request.IsActive;

        if (deactivating)
        {
            // Signed-out everywhere: refresh tokens stop working, and the access-token check below refuses at once.
            var refreshTokens = await _db.RefreshTokens.Where(rt => rt.UserId == user.Id && !rt.IsRevoked).ToListAsync();
            foreach (var rt in refreshTokens) rt.IsRevoked = true;
            // Access tokens issued before now stay refused even if the account is reactivated later.
            await UserAccess.RevokeIssuedTokensAsync(_db, user.Id);
        }

        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("UpdateUserStatus", "User", user.Id.ToString(), new { isActive = oldStatus }, new { isActive = user.IsActive });
        DashboardCache.Invalidate(_cache);
        UserAccess.Evict(_cache, user.Id);

        return Ok(new { message = $"User status updated to {(user.IsActive ? "Active" : "Inactive")}." });
    }

    [HttpPut("{id}/reset-password")]
    public async Task<IActionResult> ResetPassword(Guid id, [FromBody] AdminResetPasswordRequest? request = null)
    {
        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return NotFound();

        var newPassword = !string.IsNullOrWhiteSpace(request?.NewPassword)
            ? request.NewPassword
            : PasswordGenerator.Generate(14);

        if (newPassword.Length < 8)
        {
            return BadRequest(new { message = "Password must be at least 8 characters long." });
        }

        user.PasswordHash = _passwordHasher.HashPassword(newPassword);
        user.DefaultPassword = newPassword;
        user.MustChangePassword = true;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
        user.PasswordResetToken = null;
        user.PasswordResetTokenExpires = null;

        var refreshTokens = await _db.RefreshTokens.Where(rt => rt.UserId == user.Id).ToListAsync();
        foreach (var rt in refreshTokens) rt.IsRevoked = true;
        await UserAccess.RevokeIssuedTokensAsync(_db, user.Id);

        await _db.SaveChangesAsync();
        UserAccess.Evict(_cache, user.Id);

        try
        {
            await _notificationSender.QueueOutboxAsync(
                NotificationChannelType.Email,
                user.Email,
                "Your CampusCore Portal Password Has Been Reset",
                $@"
                    <div style=""font-family: Arial, sans-serif; max-width: 500px; margin: 0 auto; color: #1e293b; line-height: 1.6;"">
                        <h2 style=""color: #4f46e5;"">Password Reset Notice</h2>
                        <p>Hello <strong>{user.FirstName}</strong>,</p>
                        <p>An administrator has reset your password for CampusCore ERP.</p>
                        <p>Please contact your administrator to receive your one-time temporary credential slip, then sign in and change your password.</p>
                        <div style=""text-align: center; margin: 20px 0;"">
                            <a href=""/login"" style=""background: #4f46e5; color: #ffffff; padding: 10px 20px; text-decoration: none; border-radius: 6px; font-weight: 600;"">Login to Portal</a>
                        </div>
                    </div>"
            );
        }
        catch
        {
            // Ignore notification error
        }

        await _auditLogService.LogAsync("ResetUserPassword", "User", user.Id.ToString(), null, new { email = user.Email });

        var primaryRole = user.UserRoles.Select(ur => ur.Role.Name).FirstOrDefault() ?? "User";
        var slip = new CredentialSlipDto
        {
            UserId = user.Id,
            Email = user.Email,
            FullName = user.FullName,
            Role = primaryRole,
            TemporaryPassword = newPassword,
            MustChangePassword = true,
            Identifier = user.Email,
            GeneratedAtUtc = DateTime.UtcNow
        };

        return Ok(new
        {
            message = "Password successfully reset.",
            email = user.Email,
            newPassword,
            credentialSlip = slip
        });
    }


    [HttpPut("{id}/roles")]
    public async Task<IActionResult> UpdateRoles(Guid id, [FromBody] UpdateUserRolesRequest request)
    {
        var user = await _db.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return NotFound();

        if (user.UserRoles.Any(ur => ur.Role.Name.Equals("Student", StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest(new { message = "Cannot modify roles of a student user." });
        }

        if (request.Roles == null || request.Roles.Count == 0)
        {
            return BadRequest(new { message = "An account needs at least one role. To remove the last role, delete the account instead." });
        }

        if (request.Roles.Any(r => r == null || (!r.Trim().Equals("HOD", StringComparison.OrdinalIgnoreCase) && !r.Trim().Equals("Teacher", StringComparison.OrdinalIgnoreCase))))
        {
            return BadRequest(new { message = "Only HOD and Teacher roles can be assigned." });
        }

        var allRoles = await _db.Roles.ToListAsync();
        // One entry per role, whatever the casing or repetition in the request ("hod", "HOD", "HOD" -> "HOD").
        var newRoles = ResolveRoles(request.Roles, allRoles);
        if (newRoles.Count == 0)
        {
            return BadRequest(new { message = "None of the requested roles exist." });
        }

        var oldRoles = user.UserRoles.Select(ur => ur.Role.Name).ToList();
        var newRoleNames = newRoles.Select(r => r.Name).ToList();

        var removingTeacher = oldRoles.Any(r => r.Equals("Teacher", StringComparison.OrdinalIgnoreCase)) &&
                              !newRoleNames.Any(r => r.Equals("Teacher", StringComparison.OrdinalIgnoreCase));
        if (removingTeacher && await _db.Teachers.AnyAsync(t => t.UserId == user.Id))
        {
            return BadRequest(new { message = "This account still has a Teacher profile. Remove them from the Teachers page instead of removing the Teacher role." });
        }

        var removingHod = oldRoles.Any(IsHodRole) && !newRoleNames.Any(IsHodRole);
        if (removingHod)
        {
            if (user.Id == _currentUserService.UserId)
            {
                return BadRequest(new { message = "You cannot remove the HOD role from your own account." });
            }
            if (user.IsActive && await CountOtherActiveHodsAsync(user.Id) == 0)
            {
                return BadRequest(new { message = "This is the last active HOD. Give another account the HOD role first." });
            }
        }

        // Remove only the roles that go and add only the ones that are new, so no row is deleted and re-added.
        var newRoleIds = newRoles.Select(r => r.Id).ToHashSet();
        _db.UserRoles.RemoveRange(user.UserRoles.Where(ur => !newRoleIds.Contains(ur.RoleId)).ToList());
        foreach (var r in newRoles.Where(r => !user.UserRoles.Any(ur => ur.RoleId == r.Id)))
        {
            user.UserRoles.Add(new UserRole { RoleId = r.Id, UserId = user.Id });
        }

        if (newRoleNames.Any(IsTeacherRole))
        {
            await EnsureTeacherProfileAsync(user);
        }

        var roleRemoved = oldRoles.Any(r => !newRoleNames.Contains(r, StringComparer.OrdinalIgnoreCase));
        if (roleRemoved)
        {
            // Tokens issued with the old roles must sign in again, even if a role is given back later.
            await UserAccess.RevokeIssuedTokensAsync(_db, user.Id);
        }

        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("UpdateUserRoles", "User", user.Id.ToString(), new { roles = oldRoles }, new { roles = newRoleNames });
        DashboardCache.Invalidate(_cache);
        UserAccess.Evict(_cache, user.Id);

        return Ok(new { message = "User roles successfully updated.", roles = newRoleNames });
    }

    /// <summary>
    /// Deletes a whole account (soft delete): the login stops working, sessions and trusted devices
    /// are revoked, and a Teacher or Student profile is removed the same way the Teachers/Students pages do it.
    /// </summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteUser(Guid id)
    {
        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return NotFound(new { message = "Account not found." });

        if (user.Id == _currentUserService.UserId)
        {
            return BadRequest(new { message = "You cannot delete your own account." });
        }

        var roles = user.UserRoles.Select(ur => ur.Role.Name).ToList();
        if (roles.Any(IsHodRole) && user.IsActive && await CountOtherActiveHodsAsync(user.Id) == 0)
        {
            return BadRequest(new { message = "This is the last active HOD and cannot be deleted." });
        }

        // Teacher profile: same clean-up as TeachersController.DeleteTeacher.
        var teacher = await _db.Teachers
            .Include(t => t.Allocations)
            .FirstOrDefaultAsync(t => t.UserId == user.Id);
        if (teacher != null)
        {
            var timetable = await _db.TimetableEntries.Where(t => t.TeacherId == teacher.Id).ToListAsync();
            _db.TimetableEntries.RemoveRange(timetable);
            _db.TeacherAllocations.RemoveRange(teacher.Allocations);
            _db.Teachers.Remove(teacher); // soft delete via SaveChanges
        }

        // Student profile: same as StudentsController.Delete.
        var student = await _db.Students.FirstOrDefaultAsync(s => s.UserId == user.Id);
        if (student != null)
        {
            student.IsDeleted = true;
        }

        var originalEmail = user.Email;
        user.IsActive = false;
        user.IsDeleted = true;
        // Free the address so the same person can be added again (unique index on users.email);
        // the original email is kept in the audit log below.
        user.Email = DeletedAccount.EmailFor(user.Id);
        user.PasswordResetToken = null;
        user.PasswordResetTokenExpires = null;

        var refreshTokens = await _db.RefreshTokens.Where(rt => rt.UserId == user.Id && !rt.IsRevoked).ToListAsync();
        foreach (var rt in refreshTokens) rt.IsRevoked = true;

        _db.TrustedDevices.RemoveRange(await _db.TrustedDevices.Where(d => d.UserId == user.Id).ToListAsync());
        await UserAccess.RevokeIssuedTokensAsync(_db, user.Id);

        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("DeleteUser", "User", user.Id.ToString(),
            new { email = originalEmail, name = user.FullName, roles, teacherId = teacher?.Id, studentId = student?.Id }, null);
        DashboardCache.Invalidate(_cache);
        UserAccess.Evict(_cache, user.Id);

        return Ok(new { message = $"{user.FullName} ({originalEmail}) has been deleted." });
    }
}
