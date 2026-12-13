namespace InstitutionErp.Api.Services;

/// <summary>
/// A soft-deleted account keeps its row, so its email would still hold the unique index on users.email
/// and block re-creating the same person. On delete the stored email is rewritten to a unique placeholder;
/// the original address is kept in the audit log entry for the delete.
/// </summary>
public static class DeletedAccount
{
    public const string Domain = "deleted.local";

    public static string EmailFor(Guid userId) => $"deleted-{userId:N}@{Domain}";

    public static bool IsPlaceholder(string? email) =>
        email != null && email.EndsWith("@" + Domain, StringComparison.OrdinalIgnoreCase);
}
