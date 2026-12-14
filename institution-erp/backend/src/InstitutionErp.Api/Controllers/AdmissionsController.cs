using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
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
public class AdmissionsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IFileStorage _fileStorage;
    private readonly IPasswordHasher _passwordHasher;
    private readonly INotificationSender _notificationSender;
    private readonly IAuditLogService _auditLogService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISequenceGenerator _sequenceGenerator;

    public AdmissionsController(
        ApplicationDbContext db,
        IFileStorage fileStorage,
        IPasswordHasher passwordHasher,
        INotificationSender notificationSender,
        IAuditLogService auditLogService,
        ICurrentUserService currentUserService,
        ISequenceGenerator sequenceGenerator)
    {
        _db = db;
        _fileStorage = fileStorage;
        _passwordHasher = passwordHasher;
        _notificationSender = notificationSender;
        _auditLogService = auditLogService;
        _currentUserService = currentUserService;
        _sequenceGenerator = sequenceGenerator;
    }

    [HttpPost("apply")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-limit")]
    public async Task<ActionResult<AdmissionDto>> Apply([FromBody] ApplyAdmissionRequest request)
    {
        var desiredClass = request.DesiredClassRoomId == Guid.Empty
            ? null
            : await _db.Classes.AsNoTracking().Include(c => c.AcademicYear).FirstOrDefaultAsync(c => c.Id == request.DesiredClassRoomId);
        if (desiredClass == null)
        {
            return BadRequest(new { message = "Choose a class from the list. The selected class does not exist." });
        }
        if (desiredClass.AcademicYear == null || !desiredClass.AcademicYear.IsActive)
        {
            return BadRequest(new { message = "Admissions for this class are closed: its academic year is not active. Choose a class of the current year." });
        }

        if (request.DateOfBirth.Date >= DateTime.UtcNow.Date)
        {
            return BadRequest(new { message = "Date of birth cannot be today or in the future." });
        }
        if (request.DateOfBirth.Date < SchoolRules.EarliestBirthDate)
        {
            return BadRequest(new { message = "Enter a valid date of birth (not before 1950)." });
        }

        var email = (request.Email ?? string.Empty).Trim();
        var lowerEmail = email.ToLower();
        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == lowerEmail))
        {
            return BadRequest(new { message = "This email already belongs to an account. Use a different email, or sign in if you are already enrolled." });
        }
        // Only applications the HOD can actually see count: one whose class was deleted is hidden from
        // the admissions list, so it must not block a new application either.
        var hasPending = await _db.Admissions.AnyAsync(a =>
            a.Email.ToLower() == lowerEmail &&
            _db.Classes.Any(c => c.Id == a.DesiredClassRoomId) &&
            (a.Status == AdmissionStatus.Submitted || a.Status == AdmissionStatus.UnderReview || a.Status == AdmissionStatus.Waitlisted));
        if (hasPending)
        {
            return BadRequest(new { message = "An application with this email is already being processed. Check its status with your reference number instead of applying again." });
        }

        var refNumber = await _sequenceGenerator.NextAdmissionReferenceNumberAsync();

        var admission = new Admission
        {
            ReferenceNumber = refNumber,
            FirstName = request.FirstName,
            LastName = request.LastName,
            Email = email,
            PhoneNumber = request.PhoneNumber,
            DateOfBirth = DateTime.SpecifyKind(request.DateOfBirth, DateTimeKind.Utc),
            Gender = request.Gender,
            BloodGroup = request.BloodGroup?.Trim().ToUpperInvariant(),
            Address = request.Address,
            GuardianName = request.GuardianName,
            GuardianPhone = request.GuardianPhone,
            GuardianEmail = request.GuardianEmail,
            GuardianRelation = request.GuardianRelation,
            DesiredClassRoomId = request.DesiredClassRoomId,
            PreviousSchoolName = request.PreviousSchoolName,
            PreviousSchoolPercentage = request.PreviousSchoolPercentage,
            Status = AdmissionStatus.Submitted
        };

        admission.StatusHistory.Add(new AdmissionStatusHistory
        {
            FromStatus = AdmissionStatus.Submitted,
            ToStatus = AdmissionStatus.Submitted,
            Remarks = "Application submitted online.",
            ChangedBy = "Applicant"
        });

        _db.Admissions.Add(admission);
        await _db.SaveChangesAsync();

        // Queue notification to applicant
        await _notificationSender.QueueOutboxAsync(
            NotificationChannelType.Email,
            admission.Email,
            $"Admission Application Received - {refNumber}",
            $"<p>Dear {admission.FirstName},</p><p>Your application <strong>{refNumber}</strong> has been received and is currently under review.</p>"
        );

        return Ok(new AdmissionDto
        {
            Id = admission.Id,
            ReferenceNumber = admission.ReferenceNumber,
            FirstName = admission.FirstName,
            LastName = admission.LastName,
            FullName = admission.FullName,
            Email = admission.Email,
            PhoneNumber = admission.PhoneNumber,
            DateOfBirth = admission.DateOfBirth,
            Gender = admission.Gender,
            BloodGroup = admission.BloodGroup,
            Address = admission.Address,
            GuardianName = admission.GuardianName,
            GuardianPhone = admission.GuardianPhone,
            GuardianEmail = admission.GuardianEmail,
            GuardianRelation = admission.GuardianRelation,
            DesiredClassRoomId = admission.DesiredClassRoomId,
            DesiredClassName = desiredClass.FullName,
            PreviousSchoolName = admission.PreviousSchoolName,
            PreviousSchoolPercentage = admission.PreviousSchoolPercentage,
            Status = admission.Status,
            CreatedAt = admission.CreatedAt
        });
    }

    public const string StatusNotFoundMessage =
        "No application matches that reference number and date of birth (or email). Check both and try again.";

    /// <summary>Anonymous applicants may add documents only while their application is new, and only for a week.</summary>
    public static readonly TimeSpan UploadWindow = TimeSpan.FromDays(7);
    public const long MaxDocumentBytes = 2 * 1024 * 1024;
    public const int MaxDocumentsPerApplication = 10;

    private static bool OpenForUploads(Admission a) =>
        (a.Status == AdmissionStatus.Submitted || a.Status == AdmissionStatus.UnderReview) &&
        DateTime.UtcNow - a.CreatedAt <= UploadWindow;

    /// <summary>The second thing only the applicant knows: their date of birth, or the email they applied with.</summary>
    private static bool ApplicantProved(Admission a, DateTime? dateOfBirth, string? email)
    {
        if (dateOfBirth.HasValue && dateOfBirth.Value.Date == a.DateOfBirth.Date) return true;
        return !string.IsNullOrWhiteSpace(email) && string.Equals(email.Trim(), a.Email.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Public status check. Needs the reference number and the applicant's date of birth (yyyy-MM-dd) or email;
    /// a wrong pair answers the same as an unknown reference so nothing can be guessed.
    /// </summary>
    [HttpGet("status/{referenceNumber}")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-limit")]
    public async Task<ActionResult<AdmissionPublicStatusDto>> GetStatus(string referenceNumber, [FromQuery] DateTime? dateOfBirth = null, [FromQuery] string? email = null)
    {
        if (!dateOfBirth.HasValue && string.IsNullOrWhiteSpace(email))
        {
            return BadRequest(new { message = "Enter your date of birth (or the email you applied with) together with the reference number." });
        }

        var reference = (referenceNumber ?? string.Empty).Trim().ToUpper();
        var adm = await _db.Admissions
            .Include(a => a.DesiredClassRoom)
            .Include(a => a.StatusHistory)
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.ReferenceNumber.ToUpper() == reference);

        if (adm == null || !ApplicantProved(adm, dateOfBirth, email))
            return NotFound(new { message = StatusNotFoundMessage });

        return Ok(new AdmissionPublicStatusDto
        {
            ReferenceNumber = adm.ReferenceNumber,
            FirstName = adm.FirstName,
            LastName = adm.LastName,
            FullName = adm.FullName,
            // Contact details stay masked and the address and guardian details are left out.
            Email = ContactMask.Email(adm.Email),
            PhoneNumber = ContactMask.Phone(adm.PhoneNumber),
            Gender = adm.Gender,
            BloodGroup = adm.BloodGroup,
            DesiredClassName = adm.DesiredClassRoom?.FullName ?? "N/A",
            Status = adm.Status,
            ReviewRemarks = adm.ReviewRemarks,
            ReviewedAt = adm.ReviewedAt,
            CreatedAt = adm.CreatedAt,
            CanUploadDocuments = OpenForUploads(adm),
            StatusHistory = adm.StatusHistory.OrderBy(h => h.ChangedAt).Select(h => new AdmissionStatusHistoryDto
            {
                Id = h.Id,
                FromStatus = h.FromStatus,
                ToStatus = h.ToStatus,
                Remarks = h.Remarks,
                ChangedBy = h.ChangedBy,
                ChangedAt = h.ChangedAt
            }).ToList()
        });
    }

    /// <summary>
    /// Anonymous document upload for an application. The applicant proves who they are with their date of birth
    /// (or email); uploads are accepted only while the application is Submitted / Under review and within
    /// <see cref="UploadWindow"/> of applying; only real PDF, JPEG or PNG files up to 2 MB are kept.
    /// </summary>
    [HttpPost("{id}/documents")]
    [Consumes("multipart/form-data")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-limit")]
    [RequestSizeLimit(MaxDocumentBytes + 64 * 1024)]
    public async Task<IActionResult> UploadDocument(Guid id, [FromForm] AdmissionDocumentUploadRequest request)
    {
        var admission = await _db.Admissions.FindAsync(id);
        if (admission == null || !ApplicantProved(admission, request.DateOfBirth, request.Email))
            return NotFound(new { message = "Application not found. Give the applicant's date of birth (or email) with the upload." });

        if (!OpenForUploads(admission))
            return BadRequest(new { message = "Documents can only be added within 7 days of applying, while the application is still being reviewed." });

        if (await _db.AdmissionDocuments.CountAsync(d => d.AdmissionId == id) >= MaxDocumentsPerApplication)
            return BadRequest(new { message = $"An application can hold at most {MaxDocumentsPerApplication} documents." });

        if (request.File == null || request.File.Length == 0) return BadRequest(new { message = "The file is empty." });
        if (request.File.Length > MaxDocumentBytes) return BadRequest(new { message = "File size must not exceed 2 MB." });

        var ext = Path.GetExtension(request.File.FileName).ToLowerInvariant();
        var declared = (request.File.ContentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();

        using var buffer = new MemoryStream();
        await request.File.CopyToAsync(buffer);
        var detected = UploadSniffer.Detect(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        if (detected == null || !UploadSniffer.ExtensionMatches(detected, ext) ||
            (declared.Length > 0 && declared != "application/octet-stream" && declared != detected && !(detected == "image/jpeg" && declared == "image/jpg")))
        {
            return BadRequest(new { message = "Only PDF, JPG or PNG files are accepted, and the file must really be that type." });
        }

        buffer.Position = 0;
        var safeName = Path.GetFileName(request.File.FileName);
        var storagePath = await _fileStorage.SaveFileAsync(buffer, safeName, "admissions");

        var doc = new AdmissionDocument
        {
            AdmissionId = id,
            DocumentType = string.IsNullOrWhiteSpace(request.DocumentType) ? "Document" : request.DocumentType.Trim(),
            FileName = safeName,
            FilePath = storagePath,
            FileSize = buffer.Length,
            ContentType = detected
        };

        _db.AdmissionDocuments.Add(doc);
        await _db.SaveChangesAsync();

        return Ok(new { message = "Document uploaded successfully.", documentId = doc.Id, fileName = doc.FileName });
    }

    [HttpGet("{id}/documents/{documentId}")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> DownloadDocument(Guid id, Guid documentId)
    {
        var doc = await _db.AdmissionDocuments.FirstOrDefaultAsync(d => d.Id == documentId && d.AdmissionId == id);
        if (doc == null) return NotFound(new { message = "Document not found." });

        try
        {
            var stream = await _fileStorage.GetFileStreamAsync(doc.FilePath);
            return File(stream, doc.ContentType ?? "application/pdf", doc.FileName);
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { message = "File not found on storage." });
        }
    }

    [HttpGet]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<PagedResult<AdmissionDto>>> GetAdmissions(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string? search = null,
        [FromQuery] AdmissionStatus? status = null,
        [FromQuery] Guid? classId = null)
    {
        var query = _db.Admissions
            .Include(a => a.DesiredClassRoom)
            .Include(a => a.Documents)
            .AsNoTracking();

        if (status.HasValue)
        {
            query = query.Where(a => a.Status == status.Value);
        }

        if (classId.HasValue)
        {
            query = query.Where(a => a.DesiredClassRoomId == classId.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.ToLower();
            query = query.Where(a => a.FirstName.ToLower().Contains(s) ||
                                     a.LastName.ToLower().Contains(s) ||
                                     a.ReferenceNumber.ToLower().Contains(s) ||
                                     a.Email.ToLower().Contains(s));
        }

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(a => a.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(a => new AdmissionDto
            {
                Id = a.Id,
                ReferenceNumber = a.ReferenceNumber,
                FirstName = a.FirstName,
                LastName = a.LastName,
                FullName = a.FullName,
                Email = a.Email,
                PhoneNumber = a.PhoneNumber,
                DateOfBirth = a.DateOfBirth,
                Gender = a.Gender,
                BloodGroup = a.BloodGroup,
                Address = a.Address,
                GuardianName = a.GuardianName,
                GuardianPhone = a.GuardianPhone,
                GuardianEmail = a.GuardianEmail,
                GuardianRelation = a.GuardianRelation,
                DesiredClassRoomId = a.DesiredClassRoomId,
                DesiredClassName = a.DesiredClassRoom.FullName,
                PreviousSchoolName = a.PreviousSchoolName,
                PreviousSchoolPercentage = a.PreviousSchoolPercentage,
                Status = a.Status,
                ReviewRemarks = a.ReviewRemarks,
                ReviewedAt = a.ReviewedAt,
                ReviewedBy = a.ReviewedBy,
                CreatedAt = a.CreatedAt,
                CreatedStudentId = a.CreatedStudentId,
                Documents = a.Documents.Select(d => new AdmissionDocumentDto
                {
                    Id = d.Id,
                    DocumentType = d.DocumentType,
                    FileName = d.FileName,
                    FileSize = d.FileSize,
                    ContentType = d.ContentType,
                    DownloadUrl = $"/api/v1/admissions/documents/{d.Id}/download"
                }).ToList()
            })
            .ToListAsync();

        return Ok(PagedResult<AdmissionDto>.Create(items, total, page, pageSize));
    }

    [HttpGet("documents/{id}/download")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> DownloadDocument(Guid id)
    {
        var doc = await _db.AdmissionDocuments.FindAsync(id);
        if (doc == null) return NotFound();

        var stream = await _fileStorage.GetFileStreamAsync(doc.FilePath);
        return File(stream, doc.ContentType, doc.FileName);
    }

    [HttpGet("export")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> ExportToCsv([FromQuery] AdmissionStatus? status, [FromQuery] Guid? classId)
    {
        var query = _db.Admissions
            .Include(a => a.DesiredClassRoom)
            .AsNoTracking();

        if (status.HasValue) query = query.Where(a => a.Status == status.Value);
        if (classId.HasValue) query = query.Where(a => a.DesiredClassRoomId == classId.Value);

        var list = await query.ToListAsync();
        var sb = new StringBuilder();
        sb.AppendLine("ReferenceNumber,FirstName,LastName,Email,Phone,AppliedClass,GuardianName,GuardianPhone,Status,SubmissionDate");

        foreach (var a in list)
        {
            sb.AppendLine($"\"{a.ReferenceNumber}\",\"{a.FirstName}\",\"{a.LastName}\",\"{a.Email}\",\"{a.PhoneNumber}\",\"{a.DesiredClassRoom?.FullName}\",\"{a.GuardianName}\",\"{a.GuardianPhone}\",\"{a.Status}\",\"{a.CreatedAt:yyyy-MM-dd}\"");
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        return File(bytes, "text/csv", $"admissions_export_{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpPut("{id}/status")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] UpdateAdmissionStatusRequest request)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<IActionResult>(async () =>
        {
            var admission = await _db.Admissions
                .Include(a => a.DesiredClassRoom)
                .Include(a => a.Documents)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (admission == null) return NotFound();

            var isRelational = _db.Database.IsRelational();
            await using var transaction = isRelational ? await _db.Database.BeginTransactionAsync() : null;
            try
        {
            var oldStatus = admission.Status;
            admission.Status = request.NewStatus;
            admission.ReviewRemarks = request.Remarks;
            admission.ReviewedAt = DateTime.UtcNow;
            admission.ReviewedBy = _currentUserService.Email ?? "HOD";

            _db.AdmissionStatusHistories.Add(new AdmissionStatusHistory
            {
                AdmissionId = admission.Id,
                FromStatus = oldStatus,
                ToStatus = request.NewStatus,
                Remarks = request.Remarks,
                ChangedBy = admission.ReviewedBy
            });

            string? generatedPassword = null;
            string? enrolledRegNo = null;
            Guid? createdUserId = null;

            // 1. If Rejected or Waitlisted: revoke student access, remove from class roster & portal
            if (request.NewStatus == AdmissionStatus.Rejected || request.NewStatus == AdmissionStatus.Waitlisted)
            {
                if (admission.CreatedStudentId.HasValue)
                {
                    var student = await _db.Students
                        .IgnoreQueryFilters()
                        .Include(s => s.User)
                        .FirstOrDefaultAsync(s => s.Id == admission.CreatedStudentId.Value);

                    if (student != null)
                    {
                        student.Status = StudentStatus.Inactive;
                        student.IsDeleted = true; // Soft-delete so EF Core filters automatically exclude from class & directory

                        if (student.User != null)
                        {
                            student.User.IsActive = false;
                            student.User.IsDeleted = true;

                            // Revoke any active refresh tokens
                            var refreshTokens = await _db.RefreshTokens
                                .Where(rt => rt.UserId == student.UserId)
                                .ToListAsync();
                            foreach (var rt in refreshTokens)
                            {
                                rt.IsRevoked = true;
                            }
                        }

                        // Soft-delete any pending fees
                        var pendingFees = await _db.StudentFees
                            .Where(sf => sf.StudentId == student.Id && sf.Status == PaymentStatus.Pending)
                            .ToListAsync();
                        foreach (var pf in pendingFees)
                        {
                            pf.IsDeleted = true;
                        }
                    }
                }
            }
            // 2. If Approved: restore existing student or create new student account & fees
            else if (request.NewStatus == AdmissionStatus.Approved)
            {
                var hasIdentity = admission.Documents.Any(d => d.DocumentType.Equals("IdentityProof", StringComparison.OrdinalIgnoreCase) || d.DocumentType.Equals("BirthCertificate", StringComparison.OrdinalIgnoreCase));
                var hasMarksheet = admission.Documents.Any(d => d.DocumentType.Equals("PreviousMarksheet", StringComparison.OrdinalIgnoreCase));
                if (!hasIdentity || !hasMarksheet)
                {
                    return BadRequest(new { message = "Cannot approve admission: required documents (Birth Certificate / Identity Proof and Previous School Marksheet) are missing." });
                }

                if (admission.CreatedStudentId.HasValue)
                {
                    var existingStudent = await _db.Students
                        .IgnoreQueryFilters()
                        .Include(s => s.User)
                        .FirstOrDefaultAsync(s => s.Id == admission.CreatedStudentId.Value);

                    if (existingStudent != null)
                    {
                        // Restore previously created student
                        existingStudent.Status = StudentStatus.Active;
                        existingStudent.IsDeleted = false;
                        existingStudent.ClassRoomId = admission.DesiredClassRoomId;
                        if (!string.IsNullOrEmpty(admission.BloodGroup))
                        {
                            existingStudent.BloodGroup = admission.BloodGroup;
                        }
                        enrolledRegNo = existingStudent.StudentRegistrationNumber;

                        var newStudentPass = PasswordGenerator.GenerateStudentPassword(admission.FirstName);
                        generatedPassword = newStudentPass;

                        if (existingStudent.User != null)
                        {
                            existingStudent.User.IsActive = true;
                            existingStudent.User.IsDeleted = false;
                            existingStudent.User.MustChangePassword = true;
                            existingStudent.User.PasswordHash = _passwordHasher.HashPassword(newStudentPass);
                            existingStudent.User.DefaultPassword = newStudentPass;
                            existingStudent.User.LockoutEnd = null;
                            existingStudent.User.AccessFailedCount = 0;
                            createdUserId = existingStudent.UserId;
                        }

                        // Restore fees or re-assign
                        var restoredFees = await _db.StudentFees
                            .IgnoreQueryFilters()
                            .Where(sf => sf.StudentId == existingStudent.Id)
                            .ToListAsync();

                        foreach (var rf in restoredFees)
                        {
                            rf.IsDeleted = false;
                        }
                        await _db.SaveChangesAsync();
                        // Line the restored fees up with the class's current fee plan (paid rows are kept).
                        await FeeAssignment.SyncStudentsAsync(_db, new[] { existingStudent.Id });

                        // Send the enrolment email with the login details
                        try
                        {
                            var className = admission.DesiredClassRoom?.FullName ?? "Enrolled Class";
                            var emailBody = $@"
                                <div style=""font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; color: #1e293b; line-height: 1.6;"">
                                    <div style=""background: linear-gradient(135deg, #4f46e5, #6366f1); padding: 24px; border-radius: 12px 12px 0 0; text-align: center; color: #ffffff;"">
                                        <h1 style=""margin: 0; font-size: 22px; font-weight: bold;"">CampusCore Institution ERP</h1>
                                        <p style=""margin: 6px 0 0; font-size: 14px; opacity: 0.9;"">Admission Approved & Enrollment Confirmed</p>
                                    </div>
                                    <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-top: none; border-radius: 0 0 12px 12px; padding: 24px;"">
                                        <p style=""font-size: 15px;"">Dear <strong>{admission.FirstName} {admission.LastName}</strong>,</p>
                                        <p>Congratulations! Your admission application (<strong>{admission.ReferenceNumber}</strong>) has been formally approved and you have been officially enrolled into <strong>{className}</strong>.</p>
                                        <p>Your student ID is <strong>{existingStudent.StudentRegistrationNumber}</strong>.</p>
<div style=""background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 8px; padding: 14px 18px; margin: 16px 0;""><p style=""margin: 0 0 6px; font-size: 13px; color: #64748b;"">Your login details</p><p style=""margin: 0;"">Email: <strong>{System.Net.WebUtility.HtmlEncode(admission.Email)}</strong></p><p style=""margin: 4px 0 0;"">Password: <strong>{System.Net.WebUtility.HtmlEncode(newStudentPass)}</strong></p></div><p style=""font-size: 13px; color: #64748b;"">Please change your password after you sign in, and don't share it with anyone.</p>
                                        <div style=""text-align: center; margin: 28px 0;"">
                                            <a href=""/login"" style=""background: #4f46e5; color: #ffffff; padding: 12px 28px; text-decoration: none; border-radius: 8px; font-weight: 600; font-size: 14px; display: inline-block;"">Sign In to Student Portal</a>
                                        </div>
                                    </div>
                                </div>";

                            await _notificationSender.QueueOutboxAsync(
                                NotificationChannelType.Email,
                                admission.Email,
                                $"Admission Approved & Enrolled - Your Student Portal Account ({existingStudent.StudentRegistrationNumber})",
                                emailBody
                            );
                        }
                        catch
                        {
                            // Silently ignore notification failure so transaction completes successfully
                        }
                    }
                    else
                    {
                        admission.CreatedStudentId = null;
                    }
                }

                if (admission.CreatedStudentId == null)
                {
                    var regNo = await _sequenceGenerator.NextStudentRegistrationNumberAsync();
                    enrolledRegNo = regNo;

                    // Determine next roll number in target classroom
                    var existingRolls = await _db.Students
                        .IgnoreQueryFilters()
                        .Where(s => s.ClassRoomId == admission.DesiredClassRoomId)
                        .Select(s => s.RollNumber)
                        .ToListAsync();

                    int maxRoll = 100;
                    foreach (var r in existingRolls)
                    {
                        if (int.TryParse(r, out var rNum) && rNum > maxRoll)
                        {
                            maxRoll = rNum;
                        }
                    }
                    var rollNo = (maxRoll + 1).ToString();

                    var newStudentPass = PasswordGenerator.GenerateStudentPassword(admission.FirstName);
                    generatedPassword = newStudentPass;

                    // 1. Student User account (find existing or create new to prevent duplicate email constraint violations)
                    var studentRole = await _db.Roles.FirstOrDefaultAsync(r => r.Name == UserRoleType.Student.ToString());
                    var sUser = await _db.Users
                        .IgnoreQueryFilters()
                        .Include(u => u.UserRoles)
                        .FirstOrDefaultAsync(u => u.Email.ToLower() == admission.Email.ToLower());

                    if (sUser == null)
                    {
                        sUser = new User
                        {
                            Email = admission.Email,
                            FirstName = admission.FirstName,
                            LastName = admission.LastName,
                            PhoneNumber = admission.PhoneNumber,
                            PasswordHash = _passwordHasher.HashPassword(newStudentPass),
                            DefaultPassword = newStudentPass,
                            MustChangePassword = true,
                            IsActive = true
                        };
                        if (studentRole != null)
                        {
                            sUser.UserRoles.Add(new UserRole { RoleId = studentRole.Id });
                        }
                        _db.Users.Add(sUser);
                        await _db.SaveChangesAsync();
                    }
                    else
                    {
                        sUser.IsActive = true;
                        sUser.IsDeleted = false;
                        sUser.FirstName = admission.FirstName;
                        sUser.LastName = admission.LastName;
                        sUser.MustChangePassword = true;
                        sUser.PasswordHash = _passwordHasher.HashPassword(newStudentPass);
                        sUser.DefaultPassword = newStudentPass;
                        sUser.LockoutEnd = null;
                        sUser.AccessFailedCount = 0;
                        if (!string.IsNullOrWhiteSpace(admission.PhoneNumber))
                        {
                            sUser.PhoneNumber = admission.PhoneNumber;
                        }
                        if (studentRole != null && !sUser.UserRoles.Any(ur => ur.RoleId == studentRole.Id))
                        {
                            sUser.UserRoles.Add(new UserRole { RoleId = studentRole.Id });
                        }
                        await _db.SaveChangesAsync();
                    }

                    createdUserId = sUser.Id;

                    // 2. Student record
                    var student = new Student
                    {
                        UserId = sUser.Id,
                        StudentRegistrationNumber = regNo,
                        RollNumber = rollNo,
                        DateOfBirth = DateTime.SpecifyKind(admission.DateOfBirth, DateTimeKind.Utc),
                        Gender = admission.Gender,
                        BloodGroup = admission.BloodGroup ?? "O+",
                        Address = admission.Address,
                        ClassRoomId = admission.DesiredClassRoomId,
                        AdmissionDate = DateTime.UtcNow,
                        Status = StudentStatus.Active,
                        GuardianName = admission.GuardianName,
                        GuardianPhone = admission.GuardianPhone,
                        GuardianEmail = admission.GuardianEmail,
                        GuardianRelation = string.IsNullOrWhiteSpace(admission.GuardianRelation) ? "Parent" : admission.GuardianRelation
                    };
                    _db.Students.Add(student);
                    await _db.SaveChangesAsync();

                    admission.CreatedStudentId = student.Id;

                    // 3. Assign the class's fee plan
                    await _db.SaveChangesAsync();
                    await FeeAssignment.SyncStudentsAsync(_db, new[] { student.Id });

                    // 4. Send credentials notification to student (fault-tolerant)
                    try
                    {
                        var className = admission.DesiredClassRoom?.FullName ?? "Enrolled Class";
                        var emailBody = $@"
                            <div style=""font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; color: #1e293b; line-height: 1.6;"">
                                <div style=""background: linear-gradient(135deg, #4f46e5, #6366f1); padding: 24px; border-radius: 12px 12px 0 0; text-align: center; color: #ffffff;"">
                                    <h1 style=""margin: 0; font-size: 22px; font-weight: bold;"">CampusCore Institution ERP</h1>
                                    <p style=""margin: 6px 0 0; font-size: 14px; opacity: 0.9;"">Admission Approved & Enrollment Confirmed</p>
                                </div>
                                <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-top: none; border-radius: 0 0 12px 12px; padding: 24px;"">
                                    <p style=""font-size: 15px;"">Dear <strong>{admission.FirstName} {admission.LastName}</strong>,</p>
                                    <p>Congratulations! Your admission application (<strong>{admission.ReferenceNumber}</strong>) has been formally approved and you have been officially enrolled into <strong>{className}</strong>.</p>
                                    <p>Your student ID is <strong>{regNo}</strong>.</p>
<div style=""background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 8px; padding: 14px 18px; margin: 16px 0;""><p style=""margin: 0 0 6px; font-size: 13px; color: #64748b;"">Your login details</p><p style=""margin: 0;"">Email: <strong>{System.Net.WebUtility.HtmlEncode(admission.Email)}</strong></p><p style=""margin: 4px 0 0;"">Password: <strong>{System.Net.WebUtility.HtmlEncode(newStudentPass)}</strong></p></div><p style=""font-size: 13px; color: #64748b;"">Please change your password after you sign in, and don't share it with anyone.</p>
                                    <div style=""text-align: center; margin: 28px 0;"">
                                        <a href=""/login"" style=""background: #4f46e5; color: #ffffff; padding: 12px 28px; text-decoration: none; border-radius: 8px; font-weight: 600; font-size: 14px; display: inline-block;"">Sign In to Student Portal</a>
                                    </div>
                                </div>
                            </div>";

                        await _notificationSender.QueueOutboxAsync(
                            NotificationChannelType.Email,
                            admission.Email,
                            $"Admission Approved & Enrolled - Your Student Portal Account ({regNo})",
                            emailBody
                        );
                    }
                    catch
                    {
                        // Silently ignore notification failure so transaction completes successfully
                    }
                }
            }

            await _db.SaveChangesAsync();
            await _auditLogService.LogAsync("UpdateAdmissionStatus", "Admission", admission.Id.ToString(), new { oldStatus }, new { newStatus = request.NewStatus });

            if (transaction != null)
            {
                await transaction.CommitAsync();
            }
            DashboardCache.Invalidate(HttpContext);

            CredentialSlipDto? credentialSlip = null;
            if (generatedPassword != null && createdUserId.HasValue)
            {
                credentialSlip = new CredentialSlipDto
                {
                    UserId = createdUserId.Value,
                    Email = admission.Email,
                    FullName = $"{admission.FirstName} {admission.LastName}",
                    Role = "Student",
                    TemporaryPassword = generatedPassword,
                    MustChangePassword = true,
                    Identifier = enrolledRegNo,
                    GeneratedAtUtc = DateTime.UtcNow
                };
            }

            return Ok(new
            {
                message = $"Admission status transitioned to {request.NewStatus}.",
                generatedPassword,
                credentialSlip,
                email = admission.Email,
                studentRegistrationNumber = enrolledRegNo
            });
        }
        catch
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync();
            }
            throw;
        }
        });
    }


    [HttpDelete("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> DeleteAdmission(Guid id)
    {
        var admission = await _db.Admissions
            .Include(a => a.Documents)
            .Include(a => a.StatusHistory)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (admission == null) return NotFound(new { message = "Admission application not found." });

        // Delete associated uploaded physical files
        foreach (var doc in admission.Documents)
        {
            if (!string.IsNullOrEmpty(doc.FilePath))
            {
                try
                {
                    await _fileStorage.DeleteFileAsync(doc.FilePath);
                }
                catch
                {
                    // Continue cleanup even if physical file is missing
                }
            }
        }

        var refNumber = admission.ReferenceNumber;
        var fullName = admission.FullName;

        _db.AdmissionDocuments.RemoveRange(admission.Documents);
        _db.AdmissionStatusHistories.RemoveRange(admission.StatusHistory);
        _db.Admissions.Remove(admission);
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync(
            "DeleteAdmission",
            "Admission",
            id.ToString(),
            new { ReferenceNumber = refNumber, FullName = fullName, admission.Email, admission.Status },
            null
        );
        DashboardCache.Invalidate(HttpContext);

        return Ok(new { message = $"Admission application {refNumber} ({fullName}) deleted successfully." });
    }
}

public class AdmissionDocumentUploadRequest
{
    public IFormFile File { get; set; } = null!;
    public string DocumentType { get; set; } = string.Empty;
    /// <summary>The applicant's date of birth (yyyy-MM-dd); proves the upload comes from the applicant.</summary>
    public DateTime? DateOfBirth { get; set; }
    /// <summary>Alternative to <see cref="DateOfBirth"/>: the email used on the application.</summary>
    public string? Email { get; set; }
}

/// <summary>Works out a file's real type from its first bytes instead of trusting its name or declared type.</summary>
public static class UploadSniffer
{
    public static string? Detect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 5 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46 && bytes[4] == 0x2D)
            return "application/pdf"; // %PDF-
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        return null;
    }

    public static bool ExtensionMatches(string contentType, string extension) => contentType switch
    {
        "application/pdf" => extension == ".pdf",
        "image/png" => extension == ".png",
        "image/jpeg" => extension is ".jpg" or ".jpeg",
        _ => false
    };
}

/// <summary>Hides most of an email or phone number for pages anyone can open.</summary>
public static class ContactMask
{
    /// <summary>"priya.k@gmail.com" becomes "pr***@gmail.com".</summary>
    public static string Email(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return string.Empty;
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        var local = email[..at];
        var keep = local.Length <= 2 ? local[..1] : local[..2];
        return keep + "***" + email[at..];
    }

    /// <summary>"9876541234" becomes "******1234".</summary>
    public static string Phone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return string.Empty;
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length <= 4) return new string('*', digits.Length);
        return new string('*', digits.Length - 4) + digits[^4..];
    }
}
