using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;
using InstitutionErp.Api.Services;

namespace InstitutionErp.Api.Controllers;

[ApiController]
[Route("api/v1/fee-structures")]
[Authorize]
public class FeeStructuresController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditLogService _auditLogService;

    public FeeStructuresController(ApplicationDbContext db, IAuditLogService auditLogService)
    {
        _db = db;
        _auditLogService = auditLogService;
    }

    [HttpGet]
    public async Task<ActionResult<List<FeeStructureDto>>> GetStructures([FromQuery] Guid? classId)
    {
        var query = _db.FeeStructures
            .Include(f => f.AcademicYear)
            .Include(f => f.ClassRoom)
            .Include(f => f.Items).ThenInclude(i => i.FeeHead)
            .AsNoTracking();

        if (classId.HasValue) query = query.Where(f => f.ClassRoomId == classId.Value);
        query = query.Where(f => f.Name != FeeAssignment.AdHocPlanName);

        var list = await query
            .OrderBy(f => f.ClassRoom.Name).ThenBy(f => f.Name)
            .Select(f => new FeeStructureDto
            {
                Id = f.Id,
                Name = f.Name,
                AcademicYearId = f.AcademicYearId,
                AcademicYearName = f.AcademicYear.Name,
                ClassRoomId = f.ClassRoomId,
                ClassName = f.ClassRoom.FullName,
                Frequency = f.Frequency,
                TotalAmount = f.TotalAmount,
                Items = f.Items.Where(i => !i.IsDeleted).Select(i => new FeeStructureItemDto
                {
                    Id = i.Id,
                    FeeHeadId = i.FeeHeadId,
                    FeeHeadName = i.FeeHead.Name,
                    Amount = i.Amount,
                    DueDate = i.DueDate
                }).ToList()
            })
            .ToListAsync();

        return Ok(list);
    }

    private const string PlanExistsMessage = "This class already has a fee plan for that academic year. Edit that plan instead of adding another.";
    private const string ClassYearMismatchMessage = "That class belongs to a different academic year. Pick a class from the plan's academic year, or change the year.";

    /// <summary>The requested year, or the current one when none was given. Guid.Empty when it does not exist.</summary>
    private async Task<Guid> ResolveYearIdAsync(Guid requested)
    {
        var yearId = requested;
        if (yearId == Guid.Empty) yearId = (await AcademicCalendar.CurrentYearAsync(_db))?.Id ?? Guid.Empty;
        if (yearId == Guid.Empty || !await _db.AcademicYears.AnyAsync(y => y.Id == yearId)) return Guid.Empty;
        return yearId;
    }

    /// <summary>The saved plan as the list endpoint shows it (class, year, frequency, items).</summary>
    private async Task<FeeStructureDto> LoadPlanDtoAsync(Guid id)
    {
        var f = await _db.FeeStructures
            .Include(x => x.AcademicYear)
            .Include(x => x.ClassRoom)
            .Include(x => x.Items).ThenInclude(i => i.FeeHead)
            .AsNoTracking()
            .FirstAsync(x => x.Id == id);
        return new FeeStructureDto
        {
            Id = f.Id,
            Name = f.Name,
            AcademicYearId = f.AcademicYearId,
            AcademicYearName = f.AcademicYear?.Name ?? string.Empty,
            ClassRoomId = f.ClassRoomId,
            ClassName = f.ClassRoom?.FullName ?? string.Empty,
            Frequency = f.Frequency,
            TotalAmount = f.TotalAmount,
            Items = f.Items.Where(i => !i.IsDeleted).Select(i => new FeeStructureItemDto
            {
                Id = i.Id,
                FeeHeadId = i.FeeHeadId,
                FeeHeadName = i.FeeHead?.Name ?? string.Empty,
                Amount = i.Amount,
                DueDate = i.DueDate
            }).ToList()
        };
    }

    private static FeeStructure NewPlan(CreateFeeStructureRequest request, Guid yearId)
    {
        var fs = new FeeStructure
        {
            Name = request.Name.Trim(),
            AcademicYearId = yearId,
            ClassRoomId = request.ClassRoomId,
            Frequency = request.Frequency,
            TotalAmount = request.Items.Sum(i => i.Amount)
        };

        foreach (var it in request.Items)
        {
            fs.Items.Add(new FeeStructureItem
            {
                FeeHeadId = it.FeeHeadId,
                Amount = it.Amount,
                DueDate = DateTime.SpecifyKind(it.DueDate, DateTimeKind.Utc)
            });
        }

        return fs;
    }

    /// <summary>Checks a plan request. Returns an error message, or null when it is valid.</summary>
    private async Task<(string? Error, Guid YearId)> ValidatePlanAsync(CreateFeeStructureRequest request, Guid? editingId)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return ("Give the fee plan a name.", Guid.Empty);
        if (string.Equals(request.Name.Trim(), FeeAssignment.AdHocPlanName, StringComparison.OrdinalIgnoreCase))
            return ("That name is reserved for one-off charges. Choose another name.", Guid.Empty);
        if (request.Items == null || request.Items.Count == 0) return ("Add at least one fee item.", Guid.Empty);
        if (request.Items.Any(i => i.Amount < 0)) return ("Fee amounts cannot be negative.", Guid.Empty);
        if (request.Items.GroupBy(i => i.FeeHeadId).Any(g => g.Count() > 1)) return ("Each fee head can appear only once in a plan.", Guid.Empty);

        var cls = request.ClassRoomId == Guid.Empty ? null : await _db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == request.ClassRoomId);
        if (cls == null) return ("Choose the class this fee plan is for.", Guid.Empty);

        var yearId = await ResolveYearIdAsync(request.AcademicYearId);
        if (yearId == Guid.Empty) return ("Choose the academic year for this fee plan.", Guid.Empty);
        if (cls.AcademicYearId != yearId)
            return (ClassYearMismatchMessage, Guid.Empty);

        var headIds = request.Items.Select(i => i.FeeHeadId).Distinct().ToList();
        var knownHeads = await _db.FeeHeads.CountAsync(h => headIds.Contains(h.Id));
        if (knownHeads != headIds.Count) return ("One of the fee heads no longer exists. Pick it again from the list.", Guid.Empty);

        var clash = await _db.FeeStructures.AnyAsync(f =>
            f.ClassRoomId == request.ClassRoomId && f.AcademicYearId == yearId && f.Name != FeeAssignment.AdHocPlanName && (editingId == null || f.Id != editingId));
        if (clash) return (PlanExistsMessage, Guid.Empty);

        return (null, yearId);
    }

    [HttpPost]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeeStructureDto>> Create([FromBody] CreateFeeStructureRequest request)
    {
        var (error, yearId) = await ValidatePlanAsync(request, null);
        if (error != null) return BadRequest(new { message = error });

        var fs = NewPlan(request, yearId);
        _db.FeeStructures.Add(fs);
        await _db.SaveChangesAsync();

        var assigned = await FeeAssignment.SyncClassAsync(_db, fs.ClassRoomId);
        await _auditLogService.LogAsync("CreateFeeStructure", "FeeStructure", fs.Id.ToString(), null, new { request.Name, request.ClassRoomId, assigned });
        DashboardCache.Invalidate(HttpContext);

        return Ok(await LoadPlanDtoAsync(fs.Id));
    }

    /// <summary>
    /// Creates the same fee plan for every class of the chosen academic year and bills their students.
    /// A class that already has a plan for that year is skipped (never overwritten) and reported back.
    /// All plans and their student fee rows are saved together: either every class gets its plan or none does.
    /// </summary>
    [HttpPost("all-classes")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<AllClassesFeePlanResultDto>> CreateForAllClasses([FromBody] CreateFeeStructureForAllClassesRequest request)
    {
        var yearId = await ResolveYearIdAsync(request.AcademicYearId);
        if (yearId == Guid.Empty) return BadRequest(new { message = "Choose the academic year for this fee plan." });

        var classes = await _db.Classes
            .Where(c => c.AcademicYearId == yearId)
            .OrderBy(c => c.Name).ThenBy(c => c.Section)
            .AsNoTracking()
            .ToListAsync();
        if (classes.Count == 0) return BadRequest(new { message = "There are no classes in that academic year yet. Add a class first." });

        var result = new AllClassesFeePlanResultDto();
        var toCreate = new List<FeeStructure>();

        foreach (var cls in classes)
        {
            var perClass = new CreateFeeStructureRequest(request.Name, yearId, cls.Id, request.Frequency, request.Items);
            var (error, _) = await ValidatePlanAsync(perClass, null);
            if (error == PlanExistsMessage)
            {
                result.Skipped.Add(new SkippedClassDto { Class = cls.FullName, Reason = "Already has a fee plan for this academic year." });
                continue;
            }
            // Anything else is wrong with the plan itself, so it would fail for every class.
            if (error != null) return BadRequest(new { message = error });

            toCreate.Add(NewPlan(perClass, yearId));
            result.Created.Add(cls.FullName);
        }

        if (toCreate.Count > 0)
        {
            var strategy = _db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                // InMemory (tests/local) has no transactions; a relational database gets one for the whole batch.
                await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync() : null;
                try
                {
                    _db.FeeStructures.AddRange(toCreate);
                    await _db.SaveChangesAsync();

                    var rowsChanged = 0;
                    var students = 0;
                    foreach (var fs in toCreate)
                    {
                        rowsChanged += await FeeAssignment.SyncClassAsync(_db, fs.ClassRoomId);
                        students += await _db.Students.CountAsync(s => s.ClassRoomId == fs.ClassRoomId && s.Status == StudentStatus.Active);
                    }
                    result.FeeRowsChanged = rowsChanged;
                    result.StudentFeesAssigned = rowsChanged;
                    result.StudentsBilled = students;

                    if (transaction != null) await transaction.CommitAsync();
                }
                catch
                {
                    if (transaction != null) await transaction.RollbackAsync();
                    _db.ChangeTracker.Clear();
                    throw;
                }
            });
            DashboardCache.Invalidate(HttpContext);
        }

        await _auditLogService.LogAsync("CreateFeeStructureForAllClasses", "FeeStructure", null, null,
            new { request.Name, AcademicYearId = yearId, created = result.Created, skipped = result.Skipped.Select(x => x.Class), result.FeeRowsChanged, result.StudentsBilled });

        return Ok(result);
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeeStructureDto>> Update(Guid id, [FromBody] CreateFeeStructureRequest request)
    {
        var fs = await _db.FeeStructures
            .Include(f => f.Items)
            .FirstOrDefaultAsync(f => f.Id == id);
        if (fs == null) return NotFound(new { message = "Fee plan not found." });

        var (error, yearId) = await ValidatePlanAsync(request, id);
        if (error != null) return BadRequest(new { message = error });

        var oldClassId = fs.ClassRoomId;
        fs.Name = request.Name.Trim();
        fs.AcademicYearId = yearId;
        fs.ClassRoomId = request.ClassRoomId;
        fs.Frequency = request.Frequency;
        fs.TotalAmount = request.Items.Sum(i => i.Amount);

        var existingItemMap = fs.Items.GroupBy(i => i.FeeHeadId).ToDictionary(g => g.Key, g => g.First());
        var requestedHeadIds = request.Items.Select(i => i.FeeHeadId).ToHashSet();

        foreach (var it in request.Items)
        {
            if (existingItemMap.TryGetValue(it.FeeHeadId, out var existingItem))
            {
                existingItem.Amount = it.Amount;
                existingItem.DueDate = DateTime.SpecifyKind(it.DueDate, DateTimeKind.Utc);
                existingItem.IsDeleted = false;
            }
            else
            {
                _db.FeeStructureItems.Add(new FeeStructureItem
                {
                    FeeStructureId = fs.Id,
                    FeeHeadId = it.FeeHeadId,
                    Amount = it.Amount,
                    DueDate = DateTime.SpecifyKind(it.DueDate, DateTimeKind.Utc)
                });
            }
        }

        foreach (var item in fs.Items.Where(i => !i.IsDeleted && !requestedHeadIds.Contains(i.FeeHeadId)).ToList())
        {
            await FeeAssignment.RetireItemAsync(_db, fs, item);
        }

        await _db.SaveChangesAsync();

        var changed = await FeeAssignment.SyncClassAsync(_db, fs.ClassRoomId);
        if (oldClassId != fs.ClassRoomId) changed += await FeeAssignment.SyncClassAsync(_db, oldClassId);
        await _auditLogService.LogAsync("UpdateFeeStructure", "FeeStructure", fs.Id.ToString(), null, new { request.Name, request.ClassRoomId, changed });
        DashboardCache.Invalidate(HttpContext);

        return Ok(await LoadPlanDtoAsync(fs.Id));
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var fs = await _db.FeeStructures
            .Include(f => f.Items)
            .FirstOrDefaultAsync(f => f.Id == id);

        if (fs == null) return NotFound(new { message = "Fee structure not found." });

        var itemIds = fs.Items.Select(i => i.Id).ToList();
        var hasPaidStudentFees = await _db.StudentFees
            .AnyAsync(sf => itemIds.Contains(sf.FeeStructureItemId) && sf.PaidAmount > 0 && !sf.IsDeleted);

        if (hasPaidStudentFees)
        {
            return BadRequest(new { message = "Cannot delete fee structure with recorded student fee payments." });
        }

        // Soft delete assigned student fees that are unpaid
        var unpaidStudentFees = await _db.StudentFees
            .Where(sf => itemIds.Contains(sf.FeeStructureItemId) && sf.PaidAmount == 0)
            .ToListAsync();
        foreach (var sf in unpaidStudentFees) sf.IsDeleted = true;

        foreach (var it in fs.Items) it.IsDeleted = true;
        fs.IsDeleted = true;

        await _db.SaveChangesAsync();
        // If the class still has another plan, its students get that plan's rows.
        await FeeAssignment.SyncClassAsync(_db, fs.ClassRoomId);
        await _auditLogService.LogAsync("DeleteFeeStructure", "FeeStructure", id.ToString());
        DashboardCache.Invalidate(HttpContext);

        return Ok(new { message = "Fee structure deleted successfully." });
    }
}

[ApiController]
[Route("api/v1/fee-heads")]
[Authorize]
public class FeeHeadsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditLogService _auditLogService;

    public FeeHeadsController(ApplicationDbContext db, IAuditLogService auditLogService)
    {
        _db = db;
        _auditLogService = auditLogService;
    }

    /// <summary>Fee head names are unique, ignoring case and surrounding spaces.</summary>
    private Task<bool> NameTakenAsync(string name, Guid? exceptId)
    {
        var lower = name.Trim().ToLower();
        return _db.FeeHeads.AnyAsync(h => h.Name.Trim().ToLower() == lower && (exceptId == null || h.Id != exceptId));
    }

    [HttpGet]
    public async Task<ActionResult<List<FeeHeadDto>>> GetHeads()
    {
        var heads = await _db.FeeHeads
            .OrderBy(h => h.Name)
            .Select(h => new FeeHeadDto
            {
                Id = h.Id,
                Name = h.Name,
                Description = h.Description,
                IsMandatory = h.IsMandatory
            })
            .ToListAsync();

        return Ok(heads);
    }

    [HttpPost]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeeHeadDto>> Create([FromBody] CreateFeeHeadRequest request)
    {
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) return BadRequest(new { message = "Enter a fee head name." });
        if (await NameTakenAsync(name, null))
            return BadRequest(new { message = $"A fee head named \"{name}\" already exists." });

        var head = new FeeHead
        {
            Name = name,
            Description = request.Description,
            IsMandatory = request.IsMandatory
        };

        _db.FeeHeads.Add(head);
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("CreateFeeHead", "FeeHead", head.Id.ToString(), null, request);

        return Ok(new FeeHeadDto { Id = head.Id, Name = head.Name, IsMandatory = head.IsMandatory });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeeHeadDto>> Update(Guid id, [FromBody] CreateFeeHeadRequest request)
    {
        var head = await _db.FeeHeads.FirstOrDefaultAsync(h => h.Id == id);
        if (head == null) return NotFound(new { message = "Fee head not found." });

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) return BadRequest(new { message = "Enter a fee head name." });
        if (await NameTakenAsync(name, id))
            return BadRequest(new { message = $"A fee head named \"{name}\" already exists." });

        head.Name = name;
        head.Description = request.Description;
        head.IsMandatory = request.IsMandatory;

        await _db.SaveChangesAsync();
        await _auditLogService.LogAsync("UpdateFeeHead", "FeeHead", head.Id.ToString(), null, request);

        return Ok(new FeeHeadDto { Id = head.Id, Name = head.Name, Description = head.Description, IsMandatory = head.IsMandatory });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var head = await _db.FeeHeads.FirstOrDefaultAsync(h => h.Id == id);
        if (head == null) return NotFound(new { message = "Fee head not found." });

        var inUse = await _db.FeeStructureItems.AnyAsync(fsi => fsi.FeeHeadId == id && !fsi.IsDeleted);
        if (inUse)
        {
            return BadRequest(new { message = "Cannot delete fee head assigned to existing fee structures." });
        }

        head.IsDeleted = true;
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("DeleteFeeHead", "FeeHead", id.ToString());
        return Ok(new { message = "Fee head deleted successfully." });
    }
}

[ApiController]
[Route("api/v1/fees")]
[Authorize]
public class FeesController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IPdfService _pdfService;
    private readonly IPaymentGateway _paymentGateway;
    private readonly IAuditLogService _auditLogService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISequenceGenerator _sequenceGenerator;

    public FeesController(
        ApplicationDbContext db,
        IPdfService pdfService,
        IPaymentGateway paymentGateway,
        IAuditLogService auditLogService,
        ICurrentUserService currentUserService,
        ISequenceGenerator sequenceGenerator)
    {
        _db = db;
        _pdfService = pdfService;
        _paymentGateway = paymentGateway;
        _auditLogService = auditLogService;
        _currentUserService = currentUserService;
        _sequenceGenerator = sequenceGenerator;
    }

    [HttpGet("student/{studentId}")]
    public async Task<ActionResult<List<StudentFeeDto>>> GetStudentFees(Guid studentId)
    {
        // RBAC check: Only HOD or self-student/parent can view fees
        if (_currentUserService.IsInRole("HOD"))
        {
            // Allowed
        }
        else if (_currentUserService.IsInRole("Student"))
        {
            var isSelf = await _db.Students.AnyAsync(s => s.Id == studentId && s.UserId == _currentUserService.UserId);
            if (!isSelf) return Forbid();
        }
        else if (_currentUserService.IsInRole("Parent"))
        {
            var userEmail = _currentUserService.Email;
            var isChild = await _db.Students.AnyAsync(s => s.Id == studentId && !string.IsNullOrEmpty(userEmail) && s.GuardianEmail != null && s.GuardianEmail.ToLower() == userEmail.ToLower());
            if (!isChild) return Forbid();
        }
        else
        {
            return Forbid();
        }

        var fees = await _db.StudentFees
            .Where(f => f.StudentId == studentId)
            .Include(f => f.Student).ThenInclude(s => s.User)
            .Include(f => f.Student).ThenInclude(s => s.ClassRoom)
            .Include(f => f.FeeStructureItem).ThenInclude(i => i.FeeHead)
            .Include(f => f.Payments).ThenInclude(p => p.Receipt)
            .OrderBy(f => f.DueDate)
            .Select(f => new StudentFeeDto
            {
                Id = f.Id,
                StudentId = f.StudentId,
                StudentName = f.Student.User.FullName,
                RollNumber = f.Student.RollNumber,
                ClassName = f.Student.ClassRoom.FullName,
                FeeStructureItemId = f.FeeStructureItemId,
                FeeHeadName = f.FeeStructureItem.FeeHead.Name,
                BaseAmount = f.BaseAmount,
                DiscountAmount = f.DiscountAmount,
                LateFeeAmount = f.LateFeeAmount,
                TotalPayable = f.TotalPayable,
                PaidAmount = f.PaidAmount,
                BalanceAmount = f.BalanceAmount,
                DueDate = f.DueDate,
                Status = f.Status,
                Payments = f.Payments.Select(p => new FeePaymentDto
                {
                    Id = p.Id,
                    StudentFeeId = p.StudentFeeId,
                    StudentName = f.Student.User.FullName,
                    FeeHeadName = f.FeeStructureItem.FeeHead.Name,
                    Amount = p.Amount,
                    Mode = p.Mode,
                    TransactionReference = p.TransactionReference,
                    PaymentDate = p.PaymentDate,
                    ReceivedBy = p.ReceivedBy,
                    Remarks = p.Remarks,
                    ReceiptId = p.Receipt != null ? p.Receipt.Id : null,
                    ReceiptNumber = p.Receipt != null ? p.Receipt.ReceiptNumber : null
                }).ToList()
            })
            .ToListAsync();

        return Ok(fees);
    }

    [HttpPost("payments")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeePaymentDto>> RecordPayment([FromBody] CollectPaymentRequest request)
    {
        var studentFee = await _db.StudentFees
            .Include(sf => sf.Student).ThenInclude(s => s.User)
            .Include(sf => sf.Student).ThenInclude(s => s.ClassRoom)
            .Include(sf => sf.FeeStructureItem).ThenInclude(i => i.FeeHead)
            .FirstOrDefaultAsync(sf => sf.Id == request.StudentFeeId);

        if (studentFee == null) return NotFound(new { message = "This fee item was not found. Refresh the student's fees and try again." });

        if (request.Amount <= 0)
        {
            return BadRequest(new { message = "Payment amount must be greater than zero." });
        }

        if (studentFee.BalanceAmount <= 0)
        {
            return BadRequest(new { message = "Fee is already fully paid." });
        }

        if (request.Amount > studentFee.BalanceAmount)
        {
            return BadRequest(new { message = $"Payment amount ({request.Amount}) cannot exceed balance due ({studentFee.BalanceAmount})." });
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<ActionResult<FeePaymentDto>>(async () =>
        {
            var receiptNo = await _sequenceGenerator.NextFeeReceiptNumberAsync();

            var isRelational = _db.Database.IsRelational();
            await using var transaction = isRelational ? await _db.Database.BeginTransactionAsync() : null;
            try
            {
                var payment = new FeePayment
                {
                    StudentFeeId = studentFee.Id,
                    Amount = request.Amount,
                    Mode = request.Mode,
                    TransactionReference = request.TransactionReference,
                    PaymentDate = DateTime.UtcNow,
                    ReceivedBy = _currentUserService.Email ?? "HOD",
                    Remarks = request.Remarks
                };

                _db.FeePayments.Add(payment);
                await _db.SaveChangesAsync();

                var receipt = new FeeReceipt
                {
                    FeePaymentId = payment.Id,
                    ReceiptNumber = receiptNo,
                    IssueDate = payment.PaymentDate
                };
                _db.FeeReceipts.Add(receipt);

                // Update StudentFee paid amount & status
                studentFee.PaidAmount += request.Amount;
                if (studentFee.PaidAmount >= studentFee.TotalPayable)
                {
                    studentFee.Status = PaymentStatus.Paid;
                }
                else
                {
                    studentFee.Status = PaymentStatus.Partial;
                }

                await _db.SaveChangesAsync();

                await _auditLogService.LogAsync("RecordFeePayment", "FeePayment", payment.Id.ToString(), null, new { receiptNo, amount = request.Amount, student = studentFee.Student.User.FullName });

                if (transaction != null)
                {
                    await transaction.CommitAsync();
                }
                DashboardCache.Invalidate(HttpContext);

                return Ok(new FeePaymentDto
                {
                    Id = payment.Id,
                    StudentFeeId = studentFee.Id,
                    StudentName = studentFee.Student.User.FullName,
                    FeeHeadName = studentFee.FeeStructureItem?.FeeHead?.Name ?? "Fee",
                    Amount = payment.Amount,
                    Mode = payment.Mode,
                    TransactionReference = payment.TransactionReference,
                    PaymentDate = payment.PaymentDate,
                    ReceivedBy = payment.ReceivedBy,
                    Remarks = payment.Remarks,
                    ReceiptId = receipt.Id,
                    ReceiptNumber = receipt.ReceiptNumber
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

    [HttpPost("payments/bulk")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<BulkPaymentResponseDto>> RecordBulkPayment([FromBody] CollectBulkPaymentRequest request)
    {
        if (request.Items == null || request.Items.Count == 0)
        {
            return BadRequest(new { message = "At least one payment item must be provided." });
        }

        var student = await _db.Students
            .Include(s => s.User)
            .Include(s => s.ClassRoom)
            .FirstOrDefaultAsync(s => s.Id == request.StudentId);

        if (student == null)
        {
            return NotFound(new { message = "Student not found." });
        }

        // Check every line before anything is written, so a bad line never leaves half a payment behind.
        if (request.Items.Any(i => i.Amount > 0 && !i.StudentFeeId.HasValue && string.IsNullOrWhiteSpace(i.FeeHeadName)))
        {
            return BadRequest(new { message = "Give every one-off charge a name." });
        }

        foreach (var group in request.Items.Where(i => i.Amount > 0 && i.StudentFeeId.HasValue).GroupBy(i => i.StudentFeeId))
        {
            var fee = group.Key.HasValue
                ? await _db.StudentFees.Include(sf => sf.FeeStructureItem).ThenInclude(i => i.FeeHead).AsNoTracking()
                    .FirstOrDefaultAsync(sf => sf.Id == group.Key.Value && sf.StudentId == student.Id)
                : null;
            if (fee == null)
            {
                return BadRequest(new { message = $"\"{group.First().FeeHeadName ?? "Fee item"}\" is not one of this student's fees. Refresh and try again." });
            }
            var name = fee.FeeStructureItem?.FeeHead?.Name ?? "This fee";
            if (fee.BalanceAmount <= 0)
            {
                return BadRequest(new { message = $"{name} is already fully paid." });
            }
            var asked = group.Sum(i => i.Amount);
            if (asked > fee.BalanceAmount)
            {
                return BadRequest(new { message = $"{name}: payment {asked:N2} is more than the balance due {fee.BalanceAmount:N2}." });
            }
        }
        if (!request.Items.Any(i => i.Amount > 0))
        {
            return BadRequest(new { message = "Enter an amount to collect." });
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<ActionResult<BulkPaymentResponseDto>>(async () =>
        {
            var receiptNo = await _sequenceGenerator.NextFeeReceiptNumberAsync();
            var paymentsResult = new List<FeePaymentDto>();
            decimal grandTotal = 0;

            var isRelational = _db.Database.IsRelational();
            await using var transaction = isRelational ? await _db.Database.BeginTransactionAsync() : null;
            try
            {
                var items = request.Items.Where(i => i.Amount > 0).ToList();
                var lineNo = 0;
                foreach (var item in items)
                {
                    StudentFee? studentFee = item.StudentFeeId.HasValue
                        ? await _db.StudentFees
                            .Include(sf => sf.Student).ThenInclude(s => s.User)
                            .Include(sf => sf.FeeStructureItem).ThenInclude(i => i.FeeHead)
                            .FirstOrDefaultAsync(sf => sf.Id == item.StudentFeeId.Value && sf.StudentId == student.Id)
                        : await FeeAssignment.AddOneOffChargeAsync(_db, student, item.FeeHeadName!, item.Amount);

                    if (studentFee == null)
                    {
                        throw new FeeRuleException($"\"{item.FeeHeadName ?? "Fee item"}\" is not one of this student's fees. Refresh and try again.");
                    }
                    if (studentFee.BalanceAmount <= 0)
                    {
                        throw new FeeRuleException($"{studentFee.FeeStructureItem?.FeeHead?.Name ?? "This fee"} is already fully paid.");
                    }
                    if (item.Amount > studentFee.BalanceAmount)
                    {
                        throw new FeeRuleException($"{studentFee.FeeStructureItem?.FeeHead?.Name ?? "This fee"}: payment {item.Amount:N2} is more than the balance due {studentFee.BalanceAmount:N2}.");
                    }

                    var paymentAmt = item.Amount;
                    lineNo++;
                    // Receipt numbers are unique, so each line of a combined payment gets its own suffix.
                    var lineReceiptNo = items.Count == 1 ? receiptNo : $"{receiptNo}-{lineNo}";

                    var payment = new FeePayment
                    {
                        StudentFeeId = studentFee.Id,
                        Amount = paymentAmt,
                        Mode = request.Mode,
                        TransactionReference = request.TransactionReference,
                        PaymentDate = DateTime.UtcNow,
                        ReceivedBy = _currentUserService.Email ?? "Admin",
                        Remarks = request.Remarks
                    };
                    _db.FeePayments.Add(payment);
                    await _db.SaveChangesAsync();

                    var receipt = new FeeReceipt
                    {
                        FeePaymentId = payment.Id,
                        ReceiptNumber = lineReceiptNo,
                        IssueDate = payment.PaymentDate
                    };
                    _db.FeeReceipts.Add(receipt);

                    studentFee.PaidAmount += paymentAmt;
                    studentFee.Status = studentFee.PaidAmount >= studentFee.TotalPayable ? PaymentStatus.Paid : PaymentStatus.Partial;
                    await _db.SaveChangesAsync();

                    grandTotal += paymentAmt;

                    paymentsResult.Add(new FeePaymentDto
                    {
                        Id = payment.Id,
                        StudentFeeId = studentFee.Id,
                        StudentName = student.User.FullName,
                        FeeHeadName = studentFee.FeeStructureItem?.FeeHead?.Name ?? "Fee",
                        Amount = payment.Amount,
                        Mode = payment.Mode,
                        TransactionReference = payment.TransactionReference,
                        PaymentDate = payment.PaymentDate,
                        ReceivedBy = payment.ReceivedBy,
                        Remarks = payment.Remarks,
                        ReceiptId = receipt.Id,
                        ReceiptNumber = receipt.ReceiptNumber
                    });
                }

                await _auditLogService.LogAsync("RecordBulkFeePayment", "FeePayment", receiptNo, null, new { student = student.User?.FullName, grandTotal, count = paymentsResult.Count });

                if (transaction != null)
                {
                    await transaction.CommitAsync();
                }
                DashboardCache.Invalidate(HttpContext);

                return Ok(new BulkPaymentResponseDto
                {
                    TotalAmount = grandTotal,
                    ReceiptNumber = receiptNo,
                    PaymentDate = DateTime.UtcNow,
                    Payments = paymentsResult
                });
            }
            catch (FeeRuleException ex)
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync();
                }
                _db.ChangeTracker.Clear();
                return BadRequest(new { message = ex.Message });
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

    private sealed class FeeRuleException : Exception
    {
        public FeeRuleException(string message) : base(message) { }
    }

    [HttpGet("payments/{paymentId}/receipt")]
    public async Task<IActionResult> DownloadReceiptPdf(Guid paymentId)
    {
        var payment = await _db.FeePayments
            .Include(p => p.Receipt)
            .Include(p => p.StudentFee).ThenInclude(sf => sf.Student).ThenInclude(s => s.User)
            .Include(p => p.StudentFee).ThenInclude(sf => sf.Student).ThenInclude(s => s.ClassRoom)
            .Include(p => p.StudentFee).ThenInclude(sf => sf.FeeStructureItem).ThenInclude(i => i.FeeHead)
            .FirstOrDefaultAsync(p => p.Id == paymentId);

        if (payment == null || payment.Receipt == null) return NotFound("Payment or receipt record not found.");

        var student = payment.StudentFee.Student;

        // RBAC check: Only HOD or self-student/parent can view receipts
        if (_currentUserService.IsInRole("HOD"))
        {
            // Allowed
        }
        else if (_currentUserService.IsInRole("Student"))
        {
            if (student.UserId != _currentUserService.UserId) return Forbid();
        }
        else if (_currentUserService.IsInRole("Parent"))
        {
            var userEmail = _currentUserService.Email;
            if (string.IsNullOrEmpty(userEmail) || string.IsNullOrEmpty(student.GuardianEmail) || student.GuardianEmail.ToLower() != userEmail.ToLower()) return Forbid();
        }
        else
        {
            return Forbid();
        }

        var classRoom = student.ClassRoom;
        var item = payment.StudentFee.FeeStructureItem;

        var pdfBytes = await _pdfService.GenerateFeeReceiptPdfAsync(payment, payment.Receipt, student, classRoom, item);

        return File(pdfBytes, "application/pdf", $"Receipt_{payment.Receipt.ReceiptNumber}.pdf");
    }

    [HttpGet("reports/collection")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<FeeCollectionSummaryDto>> GetCollectionSummary()
    {
        var today = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
        var tomorrow = today.AddDays(1);
        var startOfMonth = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var todaySum = await _db.FeePayments
            .Where(p => p.PaymentDate >= today && p.PaymentDate < tomorrow)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;

        var monthSum = await _db.FeePayments
            .Where(p => p.PaymentDate >= startOfMonth)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;

        var pendingFees = await _db.StudentFees
            .Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active)
            .SumAsync(sf => (decimal?)(sf.BaseAmount - sf.DiscountAmount + sf.LateFeeAmount - sf.PaidAmount)) ?? 0m;


        var defaultersCount = await _db.StudentFees
            .Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active && sf.DueDate < DateTime.UtcNow)
            .Select(sf => sf.StudentId)
            .Distinct()
            .CountAsync();

        return Ok(new FeeCollectionSummaryDto
        {
            TodayCollection = todaySum,
            ThisMonthCollection = monthSum,
            TotalPendingDues = pendingFees,
            DefaulterCount = defaultersCount
        });
    }

    [HttpGet("reports/defaulters")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<List<FeeDefaulterDto>>> GetDefaulters([FromQuery] Guid? classId)
    {
        var now = DateTime.UtcNow;
        var query = _db.StudentFees
            .Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active && sf.DueDate < now)
            .Include(sf => sf.Student).ThenInclude(s => s.User)
            .Include(sf => sf.Student).ThenInclude(s => s.ClassRoom)
            .AsQueryable();

        if (classId.HasValue)
            query = query.Where(sf => sf.Student.ClassRoomId == classId.Value);

        var list = await query.ToListAsync();
        var grouped = list.GroupBy(sf => sf.StudentId).Select(g =>
        {
            var first = g.First();
            var totalDue = g.Sum(x => x.BalanceAmount);
            var earliestDue = g.Min(x => x.DueDate);
            var daysOverdue = (int)(now - earliestDue).TotalDays;
            var guardianName = first.Student.GuardianName ?? "N/A";
            var guardianPhone = first.Student.GuardianPhone ?? "N/A";

            return new FeeDefaulterDto
            {
                StudentId = first.StudentId,
                StudentName = first.Student.User.FullName,
                RollNumber = first.Student.RollNumber,
                ClassName = first.Student.ClassRoom.FullName,
                GuardianName = guardianName,
                GuardianPhone = guardianPhone,
                TotalDue = totalDue,
                EarliestDueDate = earliestDue,
                DaysOverdue = daysOverdue
            };
        }).OrderByDescending(d => d.DaysOverdue).ToList();

        return Ok(grouped);
    }

    [HttpGet("reports/defaulters/export")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> ExportDefaultersToCsv([FromQuery] Guid? classId)
    {
        var defaultersRes = await GetDefaulters(classId);
        var defaulters = (defaultersRes.Result as OkObjectResult)?.Value as List<FeeDefaulterDto> ?? new List<FeeDefaulterDto>();

        var sb = new StringBuilder();
        sb.AppendLine("RollNumber,StudentName,Class,GuardianName,GuardianPhone,TotalDue,DaysOverdue");

        foreach (var d in defaulters)
        {
            sb.AppendLine($"\"{d.RollNumber}\",\"{d.StudentName}\",\"{d.ClassName}\",\"{d.GuardianName}\",\"{d.GuardianPhone}\",{d.TotalDue},{d.DaysOverdue}");
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        return File(bytes, "text/csv", $"fee_defaulters_{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpPost("online/create-order")]
    [Authorize(Roles = "HOD,Student")]
    public async Task<IActionResult> CreateOnlineOrder([FromBody] decimal amount)
    {
        var (orderId, orderAmount, currency) = await _paymentGateway.CreateOrderAsync(amount, "receipt_online");
        return Ok(new { orderId, amount = orderAmount, currency });
    }
}
