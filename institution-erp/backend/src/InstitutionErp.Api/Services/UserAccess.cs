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

    public const string StaleTokenMessage = "This sign-in is no longer valid. Please sign in again.";

    /// <param name="TokensValidAfter">Access tokens issued before this moment (deactivation, deletion, role change,
    /// password reset) are refused, so reactivating an account never revives an old token.</param>
    public sealed record Snapshot(bool Allowed, IReadOnlySet<string> Roles, DateTime? TokensValidAfter = null);

    /// <summary>
    /// The per-user "tokens valid after" stamp is kept in the existing app_settings table (one row per user),
    /// so no schema change is needed.
    /// </summary>
    public static string StampKey(Guid userId) => $"tokens_valid_after:{userId}";

    /// <summary>
    /// Marks every access token issued to this user until now as no longer valid. The row is added or changed on
    /// the given context; the caller saves. Call <see cref="Evict(IMemoryCache?, Guid)"/> after saving.
    /// </summary>
    public static async Task RevokeIssuedTokensAsync(ApplicationDbContext db, Guid userId, CancellationToken ct = default)
    {
        var key = StampKey(userId);
        var now = DateTime.UtcNow;
        var value = now.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var row = db.AppSettings.Local.FirstOrDefault(s => s.Key == key)
                  ?? await db.AppSettings.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
        {
            db.AppSettings.Add(new InstitutionErp.Domain.Entities.AppSetting
            {
                Key = key,
                Value = value,
                Category = "Security",
                Description = "Access tokens issued before this time are refused."
            });
        }
        else
        {
            row.Value = value;
            row.IsDeleted = false;
        }
    }

    private static DateTime? ParseStamp(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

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

        var key = StampKey(userId);
        var stamp = user == null ? null : await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);

        var snapshot = user == null
            ? new Snapshot(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            : new Snapshot(user.IsActive && !user.IsDeleted, new HashSet<string>(user.Roles, StringComparer.OrdinalIgnoreCase), ParseStamp(stamp));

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

        if (snapshot.TokensValidAfter is { } validAfter)
        {
            var stampMillis = new DateTimeOffset(DateTime.SpecifyKind(validAfter, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            // Tokens carry their issue time in milliseconds: one issued earlier in the same second as the stamp
            // is refused, one issued after it (e.g. by change-password) keeps working.
            if (long.TryParse(principal!.FindFirstValue("iat_ms"), out var issuedAtMillis))
                return issuedAtMillis < stampMillis ? StaleTokenMessage : null;

            // Older tokens only have iat, which has whole-second precision: a token from the same second
            // as the stamp is still accepted.
            var iat = principal!.FindFirstValue("iat");
            if (!long.TryParse(iat, out var issuedAtSeconds)) return StaleTokenMessage;
            var stampSeconds = new DateTimeOffset(DateTime.SpecifyKind(validAfter, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (issuedAtSeconds < stampSeconds) return StaleTokenMessage;
        }

        return null;
    }
}
