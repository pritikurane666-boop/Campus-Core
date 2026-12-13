namespace InstitutionErp.Application.DTOs;

public class AuditLogDto
{
    public Guid Id { get; set; }
    public Guid? UserId { get; set; }
    public string? UserEmail { get; set; }
    /// <summary>Full name of the person who did it, when the account is known.</summary>
    public string? ActorName { get; set; }
    /// <summary>Readable name of the record acted on (a person, class, exam, notice...), when it can be found.</summary>
    public string? RecordLabel { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityName { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? OldValuesJson { get; set; }
    public string? NewValuesJson { get; set; }
    public string? IpAddress { get; set; }
    public DateTime CreatedAt { get; set; }
}
