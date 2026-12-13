using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.Api.Services;

/// <summary>
/// Checks, on every authenticated request, that the account behind a JWT still exists, is not deleted,
/// is active and still holds every role the token claims. The answer is cached for a short time per user;
/// anything that deletes, deactivates or changes the roles of an account calls <see cref="Evict"/>, so the
/// change takes effect on the very next request instead of when the token expires.
/// </summary>
public static class UserAccess
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    public const string RejectedMessage = "This account has been deactivated or deleted.";

    public sealed record Snapshot(bool Allowed, IReadOnlySet<string> Roles);

    public static string CacheKey(Guid userId) => $"user_access:{userId}";

    public static void Evict(IMemoryCache? cache, Guid userId) => cache?.Remove(CacheKey(userId));

    /// <summary>For controllers that do not take the cache in their constructor.</summary>
    public static void Evict(Microsoft.AspNetCore.Http.HttpContext? httpContext, Guid userId) =>
        Evict(httpContext?.RequestServices?.GetService(typeof(IMemoryCache)) as IMemoryCache, userId);

    public static async Task<Snapshot> GetAsync(ApplicationDbContext db, IMemoryCache cache, Guid userId, CancellationToken ct = default)
    {
        if (cache.TryGetValue(CacheKey(userId), out Snapshot? cached) && cached != null) return cached;

        // IgnoreQueryFilters: a soft-deleted user must be seen (and refused), not silently skipped.
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.IsDeleted, Roles = u.UserRoles.Select(ur => ur.Role.Name).ToList() })
            .FirstOrDefaultAsync(ct);

        var snapshot = user == null
            ? new Snapshot(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            : new Snapshot(user.IsActive && !user.IsDeleted, new HashSet<string>(user.Roles, StringComparer.OrdinalIgnoreCase));

        cache.Set(CacheKey(userId), snapshot, CacheDuration);
        return snapshot;
    }

    /// <summary>Returns null when the principal may continue, otherwise the reason it is refused.</summary>
    public static async Task<string?> ValidateAsync(ClaimsPrincipal? principal, ApplicationDbContext db, IMemoryCache cache, CancellationToken ct = default)
    {
        var id = principal?.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal?.FindFirstValue("sub");
        if (!Guid.TryParse(id, out var userId)) return "Token has no valid user id.";

        var snapshot = await GetAsync(db, cache, userId, ct);
        if (!snapshot.Allowed) return RejectedMessage;

        var tokenRoles = principal!.Identities
            .SelectMany(i => i.FindAll(i.RoleClaimType))
            .Concat(principal.FindAll(ClaimTypes.Role))
            .Select(c => c.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if (tokenRoles.Any(r => !snapshot.Roles.Contains(r)))
            return "This account's roles have changed. Please sign in again.";

        return null;
    }
}
