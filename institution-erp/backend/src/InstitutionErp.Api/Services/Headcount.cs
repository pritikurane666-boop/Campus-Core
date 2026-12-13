using System.Linq.Expressions;
using Microsoft.Extensions.Caching.Memory;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;

namespace InstitutionErp.Api.Services;

/// <summary>
/// Who counts as a teacher or student on the dashboards: an active profile whose login account
/// still exists and is active. Soft-deleted profiles and users are already hidden by the global
/// query filter; these rules add the status checks so the numbers match the Teachers/Students lists.
/// </summary>
public static class Headcount
{
    public static readonly Expression<Func<Teacher, bool>> IsCountedTeacher =
        t => t.Status == TeacherStatus.Active && !t.IsDeleted && t.User != null && !t.User.IsDeleted && t.User.IsActive;

    public static readonly Expression<Func<Student, bool>> IsCountedStudent =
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
