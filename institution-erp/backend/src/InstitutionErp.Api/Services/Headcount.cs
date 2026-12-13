using System.Linq.Expressions;
using Microsoft.Extensions.Caching.Memory;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;

namespace InstitutionErp.Api.Services;

/// <summary>
/// Who counts as a teacher or student on the HOD dashboard. The totals match the default (unfiltered)
/// Teachers and Students lists: every profile that is not deleted and whose login account is not deleted,
/// whatever its status (a teacher on leave or resigned, an inactive student, a disabled login all still
/// appear in those lists, so they are counted too). Attendance figures use the stricter
/// <see cref="IsAttendingStudent"/> rule.
/// </summary>
public static class Headcount
{
    /// <summary>Same rows as GET /teachers: profile and login account not deleted.</summary>
    public static readonly Expression<Func<Teacher, bool>> IsCountedTeacher =
        t => !t.IsDeleted && t.User != null && !t.User.IsDeleted;

    /// <summary>Same rows as GET /students with no status filter: profile and login account not deleted.</summary>
    public static readonly Expression<Func<Student, bool>> IsCountedStudent =
        s => !s.IsDeleted && s.User != null && !s.User.IsDeleted;

    /// <summary>Students whose attendance counts today: active profile, login not deleted and active.</summary>
    public static readonly Expression<Func<Student, bool>> IsAttendingStudent =
        s => s.Status == StudentStatus.Active && !s.IsDeleted && s.User != null && !s.User.IsDeleted && s.User.IsActive;
}

/// <summary>The HOD dashboards are cached briefly; anything that changes who is counted clears them.</summary>
public static class DashboardCache
{
    public const string AdminKey = "admin_dashboard_cache";
    public const string AccountantKey = "accountant_dashboard_cache";

    public static void Invalidate(IMemoryCache? cache)
    {
        if (cache == null) return;
        cache.Remove(AdminKey);
        cache.Remove(AccountantKey);
    }

    /// <summary>For controllers that do not take the cache in their constructor.</summary>
    public static void Invalidate(Microsoft.AspNetCore.Http.HttpContext? httpContext) =>
        Invalidate(httpContext?.RequestServices?.GetService(typeof(IMemoryCache)) as IMemoryCache);
}
