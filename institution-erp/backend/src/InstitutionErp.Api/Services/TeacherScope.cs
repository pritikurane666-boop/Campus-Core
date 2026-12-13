using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.Api.Services;

/// <summary>
/// What a signed-in teacher may see: only classes they are allocated to (a class teacher is allocated too).
/// One place for the rule so rosters, attendance and marks all answer the same way.
/// </summary>
public static class TeacherScope
{
    public const string NoProfileMessage =
        "Your account has the Teacher role but no teacher profile. Ask the HOD to add you on the Teachers page.";

    public const string NotAllocatedMessage = "You are not allocated to this class.";

    public static Task<Teacher?> ForUserAsync(ApplicationDbContext db, Guid? userId) =>
        userId.HasValue
            ? db.Teachers.FirstOrDefaultAsync(t => t.UserId == userId.Value)
            : Task.FromResult<Teacher?>(null);

    public static Task<bool> IsAllocatedAsync(ApplicationDbContext db, Guid teacherId, Guid classRoomId) =>
        db.TeacherAllocations.AnyAsync(a => a.TeacherId == teacherId && a.ClassRoomId == classRoomId && !a.IsDeleted);

    public static ObjectResult NoProfile() => Forbidden(NoProfileMessage);

    public static ObjectResult Forbidden(string message) =>
        new(new { message }) { StatusCode = StatusCodes.Status403Forbidden };
}
