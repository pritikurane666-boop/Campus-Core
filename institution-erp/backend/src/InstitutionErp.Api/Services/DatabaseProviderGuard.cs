namespace InstitutionErp.Api.Services;

/// <summary>
/// The in-memory database is for local runs and tests only. Starting Production on it would silently
/// lose every record on restart, so startup refuses it.
/// </summary>
public static class DatabaseProviderGuard
{
    public static void EnsureAllowed(string? provider, string environmentName)
    {
        if (string.Equals(provider, "InMemory", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Database:Provider is 'InMemory' in Production. Remove it (or set it to 'Postgres') so the API uses the real database.");
        }
    }
}
