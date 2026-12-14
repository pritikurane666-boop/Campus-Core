using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.Common.Models;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;
using InstitutionErp.Api.Services;

namespace InstitutionErp.Api.Controllers;

[ApiController]
[Route("api/v1/notices")]
[Authorize]
public class NoticesController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditLogService _auditLogService;
    private readonly ICurrentUserService _currentUserService;

    public NoticesController(ApplicationDbContext db, IAuditLogService auditLogService, ICurrentUserService currentUserService)
    {
        _db = db;
        _auditLogService = auditLogService;
        _currentUserService = currentUserService;
    }

    [HttpGet]
    public async Task<ActionResult<List<NoticeDto>>> GetNotices()
    {
        var query = _db.Notices
            .Where(n => n.ExpiryDate == null || n.ExpiryDate >= DateTime.UtcNow)
            .AsNoTracking();

        var isAdmin = _currentUserService.IsInRole("HOD");

        if (!isAdmin)
        {
            var isTeacher = _currentUserService.IsInRole("Teacher");
            var isStudent = _currentUserService.IsInRole("Student");

            List<Guid> teacherClassIds = new();
            Guid? studentClassId = null;

            if (isTeacher)
            {
                var teacher = await _db.Teachers.Include(t => t.Allocations).FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
                if (teacher != null)
                {
                    teacherClassIds = teacher.Allocations.Where(a => !a.IsDeleted).Select(a => a.ClassRoomId).Distinct().ToList();
                }
            }
            else if (isStudent)
            {
                var userEmail = _currentUserService.Email;
                var student = await _db.Students.FirstOrDefaultAsync(s => s.UserId == _currentUserService.UserId || (!string.IsNullOrEmpty(userEmail) && s.User != null && s.User.Email.ToLower() == userEmail.ToLower()));
                if (student != null)
                {
                    studentClassId = student.ClassRoomId;
                }
            }

            query = query.Where(n => n.Audience == NoticeAudience.All ||
                                     (isTeacher && (n.Audience == NoticeAudience.Teacher || (n.TargetClassRoomId.HasValue && teacherClassIds.Contains(n.TargetClassRoomId.Value)))) ||
                                     (isStudent && (n.Audience == NoticeAudience.Student || (studentClassId.HasValue && n.TargetClassRoomId.HasValue && n.TargetClassRoomId.Value == studentClassId.Value))));
        }

        // ClassRoom.FullName is a C# property, not a column: project the mapped Name/Section and build the
        // label in memory. (Projecting n.TargetClassRoom.FullName threw a NullReferenceException for notices
        // without a target class, so GET /notices returned 500.)
        var rows = await query
            .OrderByDescending(n => n.IsPinned)
            .ThenByDescending(n => n.CreatedAt)
            .Select(n => new
            {
                n.Id,
                n.Title,
                n.Content,
                n.Audience,
                n.TargetClassRoomId,
                ClassName = n.TargetClassRoom != null ? n.TargetClassRoom.Name : null,
                ClassSection = n.TargetClassRoom != null ? n.TargetClassRoom.Section : null,
                ClassDepartment = n.TargetClassRoom != null && n.TargetClassRoom.Department != null ? n.TargetClassRoom.Department.Name : null,
                n.ExpiryDate,
                n.AttachmentUrl,
                n.IsPinned,
                n.PostedBy,
                n.CreatedAt
            })
            .ToListAsync();

        var posterEmails = rows.Select(r => r.PostedBy).Where(e => !string.IsNullOrEmpty(e)).Select(e => e.ToLower()).Distinct().ToList();
        var posters = posterEmails.Count == 0 ? new Dictionary<string, string>() : (await _db.Users.AsNoTracking()
            .Where(u => posterEmails.Contains(u.Email.ToLower()))
            .Select(u => new { u.Email, u.FirstName, u.LastName }).ToListAsync())
            .GroupBy(u => u.Email.ToLower())
            .ToDictionary(g => g.Key, g => $"{g.First().FirstName} {g.First().LastName}".Trim());

        var notices = rows.Select(n => new NoticeDto
        {
            Id = n.Id,
            Title = n.Title,
            Content = n.Content,
            Audience = n.Audience,
            TargetClassRoomId = n.TargetClassRoomId,
            TargetClassName = n.ClassName == null ? null
                : string.IsNullOrWhiteSpace(n.ClassSection) ? n.ClassName : $"{n.ClassName} - {n.ClassSection}",
            TargetClassDepartmentName = n.ClassDepartment,
            ExpiryDate = n.ExpiryDate,
            AttachmentUrl = n.AttachmentUrl,
            IsPinned = n.IsPinned,
            PostedBy = n.PostedBy,
            PostedByName = posters.GetValueOrDefault((n.PostedBy ?? "").ToLower(), n.PostedBy ?? ""),
            CreatedAt = n.CreatedAt
        }).ToList();

        return Ok(notices);
    }

    [HttpPost]
    [Authorize(Roles = "HOD,Teacher")]
    public async Task<ActionResult<NoticeDto>> Create([FromBody] CreateNoticeRequest request)
    {
        var isAdmin = _currentUserService.IsInRole("HOD");
        var isTeacher = _currentUserService.IsInRole("Teacher") && !isAdmin;

        var resolvedAudience = isTeacher ? NoticeAudience.SpecificClass : request.Audience;

        if (isTeacher)
        {
            if (!request.TargetClassRoomId.HasValue)
            {
                return BadRequest(new { message = "Teachers can only publish notices for their allocated class. Please select a classroom." });
            }

            var teacher = await _db.Teachers.Include(t => t.Allocations).FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
            if (teacher == null) return TeacherScope.NoProfile();
            if (!teacher.Allocations.Any(a => !a.IsDeleted && a.ClassRoomId == request.TargetClassRoomId.Value))
            {
                return StatusCode(403, new { message = "You can only broadcast notices to your allocated class." });
            }
        }

        ClassRoom? targetClass = null;
        if (resolvedAudience == NoticeAudience.SpecificClass)
        {
            targetClass = request.TargetClassRoomId is { } classId && classId != Guid.Empty
                ? await _db.Classes.AsNoTracking().Include(c => c.Department).FirstOrDefaultAsync(c => c.Id == classId)
                : null;
            if (targetClass == null)
            {
                return BadRequest(new { message = "Choose an existing class for a class notice." });
            }
        }

        if (request.ExpiryDate.HasValue && request.ExpiryDate.Value.Date < DateTime.UtcNow.Date)
        {
            return BadRequest(new { message = "The expiry date cannot be in the past." });
        }

        var notice = new Notice
        {
            Title = request.Title,
            Content = request.Content,
            Audience = resolvedAudience,
            TargetClassRoomId = targetClass?.Id,
            ExpiryDate = request.ExpiryDate.HasValue ? DateTime.SpecifyKind(request.ExpiryDate.Value, DateTimeKind.Utc) : null,
            AttachmentUrl = request.AttachmentUrl,
            IsPinned = request.IsPinned,
            PostedBy = _currentUserService.Email ?? "Teacher"
        };

        _db.Notices.Add(notice);
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("CreateNotice", "Notice", notice.Id.ToString(), null, request);

        return Ok(new NoticeDto
        {
            Id = notice.Id,
            Title = notice.Title,
            Content = notice.Content,
            Audience = notice.Audience,
            TargetClassRoomId = notice.TargetClassRoomId,
            TargetClassName = targetClass?.FullName,
            TargetClassDepartmentName = targetClass?.Department?.Name,
            ExpiryDate = notice.ExpiryDate,
            AttachmentUrl = notice.AttachmentUrl,
            IsPinned = notice.IsPinned,
            PostedBy = notice.PostedBy,
            PostedByName = (await _db.Users.AsNoTracking().Where(u => u.Id == _currentUserService.UserId)
                .Select(u => u.FirstName + " " + u.LastName).FirstOrDefaultAsync())?.Trim() is { Length: > 0 } posterName ? posterName : notice.PostedBy,
            CreatedAt = notice.CreatedAt
        });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "HOD,Teacher")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var notice = await _db.Notices.FindAsync(id);
        if (notice == null) return NotFound();

        var isAdmin = _currentUserService.IsInRole("HOD");
        var isTeacher = _currentUserService.IsInRole("Teacher") && !isAdmin;

        if (isTeacher && notice.PostedBy != _currentUserService.Email)
        {
            return StatusCode(403, new { message = "You can only remove notices you posted yourself." });
        }

        _db.Notices.Remove(notice);
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("DeleteNotice", "Notice", id.ToString());
        return Ok(new { message = "Notice removed." });
    }
}

[ApiController]
[Route("api/v1/notifications")]
[Authorize]
public class NotificationsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ICurrentUserService _currentUserService;

    public NotificationsController(ApplicationDbContext db, ICurrentUserService currentUserService)
    {
        _db = db;
        _currentUserService = currentUserService;
    }

    [HttpGet]
    public async Task<ActionResult<List<NotificationDto>>> GetNotifications()
    {
        if (!_currentUserService.UserId.HasValue) return Unauthorized();

        var notifs = await _db.Notifications
            .Where(n => n.UserId == _currentUserService.UserId.Value)
            .OrderByDescending(n => n.CreatedAt)
            .Take(50)
            .Select(n => new NotificationDto
            {
                Id = n.Id,
                Title = n.Title,
                Message = n.Message,
                Channel = n.Channel,
                IsRead = n.IsRead,
                ReadAt = n.ReadAt,
                ReferenceType = n.ReferenceType,
                ReferenceId = n.ReferenceId,
                CreatedAt = n.CreatedAt
            })
            .ToListAsync();

        return Ok(notifs);
    }

    [HttpGet("unread-count")]
    public async Task<ActionResult<NotificationCountDto>> GetUnreadCount()
    {
        if (!_currentUserService.UserId.HasValue) return Unauthorized();

        var count = await _db.Notifications
            .CountAsync(n => n.UserId == _currentUserService.UserId.Value && !n.IsRead);

        return Ok(new NotificationCountDto { UnreadCount = count });
    }

    [HttpPut("{id}/read")]
    public async Task<IActionResult> MarkRead(Guid id)
    {
        if (!_currentUserService.UserId.HasValue) return Unauthorized();

        var notif = await _db.Notifications
            .FirstOrDefaultAsync(n => n.Id == id && n.UserId == _currentUserService.UserId.Value);

        if (notif != null)
        {
            notif.IsRead = true;
            notif.ReadAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }

        return Ok(new { message = "Notification marked as read." });
    }

    [HttpPut("read-all")]
    public async Task<IActionResult> MarkAllRead()
    {
        if (!_currentUserService.UserId.HasValue) return Unauthorized();

        var notifs = await _db.Notifications
            .Where(n => n.UserId == _currentUserService.UserId.Value && !n.IsRead)
            .ToListAsync();

        foreach (var n in notifs)
        {
            n.IsRead = true;
            n.ReadAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        return Ok(new { message = "All notifications marked as read." });
    }
}

[ApiController]
[Route("api/v1/dashboard")]
[Authorize]
public class DashboardController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ICurrentUserService _currentUserService;
    private readonly IMemoryCache _cache;

    public DashboardController(ApplicationDbContext db, ICurrentUserService currentUserService, IMemoryCache cache)
    {
        _db = db;
        _currentUserService = currentUserService;
        _cache = cache;
    }

    [HttpGet("admin")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<AdminDashboardDto>> GetAdminDashboard()
    {
        const string cacheKey = DashboardCache.AdminKey;
        if (_cache.TryGetValue(cacheKey, out AdminDashboardDto? cached) && cached != null)
        {
            return Ok(cached);
        }

        // Same rows as the default Students / Teachers lists: profile and login account not deleted, any status.
        var totalStudents = await _db.Students.CountAsync(Headcount.IsCountedStudent);
        var totalTeachers = await _db.Teachers.CountAsync(Headcount.IsCountedTeacher);
        var totalClasses = await _db.Classes.CountAsync();

        var today = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
        var tomorrow = today.AddDays(1);
        var thirtyDaysAgo = today.AddDays(-29);

        // Attendance figures only count students who are still enrolled: active profile, login not deleted and active.
        var attendingStudentIds = (await _db.Students.AsNoTracking()
            .Where(Headcount.IsAttendingStudent)
            .Select(s => s.Id)
            .ToListAsync()).ToHashSet();

        // Fetch last 30 days attendance in ONE lightweight projection
        var last30DaysAttendances = (await _db.Attendances
            .Where(a => a.Date >= thirtyDaysAgo && a.Date < tomorrow)
            .Select(a => new { a.Date, a.Status, a.StudentId })
            .AsNoTracking()
            .ToListAsync())
            .Where(a => attendingStudentIds.Contains(a.StudentId))
            .ToList();

        var todayAttendances = last30DaysAttendances.Where(a => a.Date >= today && a.Date < tomorrow).ToList();
        var todayPct = todayAttendances.Count > 0
            ? Math.Round((decimal)todayAttendances.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late) / todayAttendances.Count * 100, 1)
            : 0m;

        var startOfMonth = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var sixMonthsAgo = startOfMonth.AddMonths(-5);

        // Fetch last 6 months fee payments in ONE query instead of 6 separate loops
        var feePayments = await _db.FeePayments
            .Where(p => p.PaymentDate >= sixMonthsAgo)
            .Select(p => new { p.PaymentDate, p.Amount })
            .AsNoTracking()
            .ToListAsync();

        var monthCollected = feePayments.Where(p => p.PaymentDate >= startOfMonth).Sum(p => (decimal?)p.Amount) ?? 0m;
        var pendingFees = await _db.StudentFees.Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active).SumAsync(sf => (decimal?)(sf.BaseAmount - sf.DiscountAmount + sf.LateFeeAmount - sf.PaidAmount)) ?? 0m;

        // Attendance trend last 30 days
        var attendanceTrend = new List<ChartDataPoint>();
        for (int i = 29; i >= 0; i--)
        {
            var dStart = today.AddDays(-i);
            var dEnd = dStart.AddDays(1);
            var dayAtt = last30DaysAttendances.Where(a => a.Date >= dStart && a.Date < dEnd).ToList();
            var dayPct = dayAtt.Count > 0
                ? Math.Round((decimal)dayAtt.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late) / dayAtt.Count * 100, 1)
                : 0m;
            attendanceTrend.Add(new ChartDataPoint(dStart.ToString("dd MMM"), dayPct));
        }

        // Monthly fee collection trend (computed from single batch)
        var feeTrend = new List<ChartDataPoint>();
        for (int i = 5; i >= 0; i--)
        {
            var mDate = today.AddMonths(-i);
            var mStart = new DateTime(mDate.Year, mDate.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var mEnd = mStart.AddMonths(1);
            var sum = feePayments.Where(p => p.PaymentDate >= mStart && p.PaymentDate < mEnd).Sum(p => (decimal?)p.Amount) ?? 0m;
            feeTrend.Add(new ChartDataPoint(mDate.ToString("MMM yyyy"), sum));
        }

        // Class-wise strength
        var classStrength = await _db.Classes
            .Select(c => new ClassStrengthDataPoint(c.FullName, c.Students.AsQueryable().Count(Headcount.IsCountedStudent), c.Department != null ? c.Department.Name : null))
            .AsNoTracking()
            .ToListAsync();

        // Recent admissions
        var recentAdmissions = await _db.Admissions
            .Include(a => a.DesiredClassRoom)
            .OrderByDescending(a => a.CreatedAt)
            .Take(5)
            .Select(a => new AdmissionDto
            {
                Id = a.Id,
                ReferenceNumber = a.ReferenceNumber,
                FirstName = a.FirstName,
                LastName = a.LastName,
                FullName = a.FullName,
                Email = a.Email,
                DesiredClassName = a.DesiredClassRoom != null ? a.DesiredClassRoom.FullName : "N/A",
                Status = a.Status,
                CreatedAt = a.CreatedAt
            })
            .AsNoTracking()
            .ToListAsync();

        // Low attendance students (< 75%) computed efficiently from last 30 days
        var lowAttendanceStudents = new List<StudentAttendanceSummaryDto>();
        if (last30DaysAttendances.Count > 0)
        {
            var studentGroups = last30DaysAttendances.GroupBy(a => a.StudentId);
            // Same meaning as the overview: (Present + Late) out of the days recorded; a student with no recorded days never appears.
            var lowStudentIds = studentGroups
                .Where(g => g.Count() > 0 && ((decimal)g.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late) / g.Count() * 100m) < 75m)
                .OrderBy(g => (decimal)g.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late) / g.Count())
                .Select(g => g.Key)
                .Take(10)
                .ToList();

            if (lowStudentIds.Count > 0)
            {
                var lowStudents = await _db.Students
                    .Where(s => lowStudentIds.Contains(s.Id) && s.Status == StudentStatus.Active)
                    .Include(s => s.User)
                    .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
                    .AsNoTracking()
                    .ToListAsync();

                foreach (var s in lowStudents)
                {
                    var sAtt = last30DaysAttendances.Where(a => a.StudentId == s.Id).ToList();
                    var present = sAtt.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late);
                    var pct = Math.Round((decimal)present / sAtt.Count * 100, 1);
                    lowAttendanceStudents.Add(new StudentAttendanceSummaryDto
                    {
                        StudentId = s.Id,
                        StudentName = s.User?.FullName ?? "Student",
                        RollNumber = s.RollNumber,
                        ClassName = s.ClassRoom?.FullName ?? "N/A",
                        ClassDepartmentName = s.ClassRoom?.Department?.Name,
                        TotalDays = sAtt.Count,
                        PresentDays = present,
                        AbsentDays = sAtt.Count(a => a.Status == AttendanceStatus.Absent),
                        LateDays = sAtt.Count(a => a.Status == AttendanceStatus.Late),
                        LeaveDays = sAtt.Count(a => a.Status == AttendanceStatus.Leave),
                        AttendancePercentage = pct
                    });
                }
            }
        }

        var dto = new AdminDashboardDto
        {
            TotalStudents = totalStudents,
            TotalTeachers = totalTeachers,
            TotalClasses = totalClasses,
            TodayAttendancePercentage = todayPct,
            MonthlyFeeCollected = monthCollected,
            TotalPendingFees = pendingFees,
            AttendanceTrend30Days = attendanceTrend,
            MonthlyFeeCollectionTrend = feeTrend,
            ClassWiseStrength = classStrength,
            RecentAdmissions = recentAdmissions,
            LowAttendanceStudents = lowAttendanceStudents.OrderBy(x => x.AttendancePercentage).Take(10).ToList()
        };

        _cache.Set(cacheKey, dto, TimeSpan.FromSeconds(45));
        return Ok(dto);
    }

    [HttpGet("accountant")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<AccountantDashboardDto>> GetAccountantDashboard()
    {
        const string cacheKey = DashboardCache.AccountantKey;
        if (_cache.TryGetValue(cacheKey, out AccountantDashboardDto? cached) && cached != null)
        {
            return Ok(cached);
        }

        var todayStart = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
        var todayEnd = todayStart.AddDays(1);
        var startOfMonth = new DateTime(todayStart.Year, todayStart.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var sixMonthsAgo = startOfMonth.AddMonths(-5);

        // Batch 6 months of fee payments in ONE query
        var feePayments = await _db.FeePayments
            .Where(p => p.PaymentDate >= sixMonthsAgo)
            .Select(p => new { p.PaymentDate, p.Amount })
            .AsNoTracking()
            .ToListAsync();

        var todaySum = feePayments.Where(p => p.PaymentDate >= todayStart && p.PaymentDate < todayEnd).Sum(p => (decimal?)p.Amount) ?? 0m;
        var monthSum = feePayments.Where(p => p.PaymentDate >= startOfMonth).Sum(p => (decimal?)p.Amount) ?? 0m;
        var pendingSum = await _db.StudentFees.Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active).SumAsync(sf => (decimal?)(sf.BaseAmount - sf.DiscountAmount + sf.LateFeeAmount - sf.PaidAmount)) ?? 0m;

        var defaultersCount = await _db.StudentFees.Where(sf => sf.Status != PaymentStatus.Paid && sf.Student.Status == StudentStatus.Active && sf.DueDate < DateTime.UtcNow).Select(sf => sf.StudentId).Distinct().CountAsync();

        // Dues by class
        var duesByClass = await _db.Classes
            .Select(c => new ClassDuesDataPoint(
                c.FullName,
                c.Students.Where(s => s.Status == StudentStatus.Active)
                    .SelectMany(s => s.StudentFees.Where(sf => sf.Status != PaymentStatus.Paid))
                    .Sum(sf => (decimal?)(sf.BaseAmount - sf.DiscountAmount + sf.LateFeeAmount - sf.PaidAmount)) ?? 0m
            ))
            .AsNoTracking()
            .ToListAsync();

        var recentPayments = await _db.FeePayments
            .Include(p => p.Receipt)
            .Include(p => p.StudentFee).ThenInclude(sf => sf.Student).ThenInclude(s => s.User)
            .Include(p => p.StudentFee).ThenInclude(sf => sf.FeeStructureItem).ThenInclude(i => i.FeeHead)
            .OrderByDescending(p => p.PaymentDate)
            .Take(6)
            .Select(p => new FeePaymentDto
            {
                Id = p.Id,
                StudentName = p.StudentFee.Student.User.FullName,
                FeeHeadName = p.StudentFee.FeeStructureItem.FeeHead.Name,
                Amount = p.Amount,
                Mode = p.Mode,
                TransactionReference = p.TransactionReference,
                PaymentDate = p.PaymentDate,
                ReceivedBy = p.ReceivedBy,
                ReceiptNumber = p.Receipt != null ? p.Receipt.ReceiptNumber : null
            })
            .AsNoTracking()
            .ToListAsync();

        var feeTrend = new List<ChartDataPoint>();
        for (int i = 5; i >= 0; i--)
        {
            var mDate = todayStart.AddMonths(-i);
            var mStart = new DateTime(mDate.Year, mDate.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var mEnd = mStart.AddMonths(1);
            var sum = feePayments.Where(p => p.PaymentDate >= mStart && p.PaymentDate < mEnd).Sum(p => (decimal?)p.Amount) ?? 0m;
            feeTrend.Add(new ChartDataPoint(mDate.ToString("MMM yyyy"), sum));
        }

        var dto = new AccountantDashboardDto
        {
            CollectionToday = todaySum,
            CollectionThisMonth = monthSum,
            TotalPendingDues = pendingSum,
            DefaulterCount = defaultersCount,
            DuesByClass = duesByClass,
            RecentPayments = recentPayments,
            MonthlyFeeCollectionTrend = feeTrend
        };

        _cache.Set(cacheKey, dto, TimeSpan.FromSeconds(45));
        return Ok(dto);
    }

    [HttpGet("teacher")]
    [Authorize(Roles = "HOD,Teacher")]
    public async Task<ActionResult<TeacherDashboardDto>> GetTeacherDashboard()
    {
        var teacher = await _db.Teachers
            .Include(t => t.User)
            .Include(t => t.Allocations).ThenInclude(a => a.ClassRoom)
            .FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);

        // Only the HOD may preview the teacher dashboard; a teacher always sees their own.
        if (teacher == null && _currentUserService.IsInRole("HOD"))
        {
            teacher = await _db.Teachers.Include(t => t.User).Include(t => t.Allocations).ThenInclude(a => a.ClassRoom)
                .OrderBy(t => t.EmployeeCode).FirstOrDefaultAsync();
        }

        if (teacher == null && _currentUserService.IsInRole("Teacher") && !_currentUserService.IsInRole("HOD"))
            return TeacherScope.NoProfile();
        if (teacher == null) return NotFound(new { message = "No teacher profile is linked to this account." });

        var dayOfWeek = DateTime.UtcNow.DayOfWeek;
        var schedule = await _db.TimetableEntries
            .Where(t => t.TeacherId == teacher.Id && t.DayOfWeek == dayOfWeek)
            .Include(t => t.ClassRoom)
            .Include(t => t.Subject)
            .OrderBy(t => t.PeriodNumber)
            .Select(t => new TimetableEntryDto
            {
                Id = t.Id,
                ClassRoomId = t.ClassRoomId,
                ClassName = t.ClassRoom.FullName,
                SubjectId = t.SubjectId,
                SubjectName = t.Subject.Name,
                TeacherId = t.TeacherId,
                DayOfWeek = t.DayOfWeek,
                PeriodNumber = t.PeriodNumber,
                StartTime = t.StartTime.ToString(@"hh\:mm"),
                EndTime = t.EndTime.ToString(@"hh\:mm"),
                RoomNumber = t.RoomNumber
            })
            .ToListAsync();

        var allocatedClasses = teacher.Allocations
            .Where(a => !a.IsDeleted && a.ClassRoom != null && !a.ClassRoom.IsDeleted)
            .Select(a => new ClassRoomDto
            {
                Id = a.ClassRoomId,
                Name = a.ClassRoom.Name,
                Section = a.ClassRoom.Section,
                FullName = a.ClassRoom.FullName,
                ClassTeacherName = a.IsClassTeacher ? teacher.User.FullName : null
            }).DistinctBy(c => c.Id).ToList();

        var activeAllocations = teacher.Allocations
            .Where(a => !a.IsDeleted)
            .ToList();

        var allocatedClassIds = activeAllocations
            .Select(a => a.ClassRoomId)
            .Distinct()
            .ToList();

        var today = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
        var tomorrow = today.AddDays(1);
        // Attendance is lecture-wise: a lecture is marked when its class has marks for that period today.
        var scheduleClassIds = schedule.Select(t => t.ClassRoomId).Distinct().ToList();
        var markedToday = await _db.Attendances
            .Where(a => scheduleClassIds.Contains(a.ClassRoomId) && a.Date >= today && a.Date < tomorrow)
            .Select(a => new { a.ClassRoomId, a.PeriodNumber })
            .Distinct()
            .ToListAsync();
        foreach (var slot in schedule)
        {
            slot.IsAttendanceMarked = markedToday.Any(m => m.ClassRoomId == slot.ClassRoomId && m.PeriodNumber == slot.PeriodNumber);
        }

        // Classes to mark today are the ones the teacher has lectures in; a class is done when all those lectures are marked.
        var todaysClassIds = schedule.Select(t => t.ClassRoomId).ToHashSet();
        foreach (var cls in allocatedClasses)
        {
            cls.IsAttendanceMarkedToday = schedule.Where(t => t.ClassRoomId == cls.Id).All(t => t.IsAttendanceMarked == true);
        }
        var classesToMark = allocatedClasses.Where(c => todaysClassIds.Contains(c.Id)).ToList();

        var pendingExamsQuery = await _db.ExamSubjects
            .Include(es => es.Exam)
            .Include(es => es.Subject)
            .Where(es => !es.Exam.IsLocked && allocatedClassIds.Contains(es.Exam.ClassRoomId))
            .ToListAsync();

        var pendingExams = pendingExamsQuery
            .Where(es => activeAllocations.Any(a => a.SubjectId == es.SubjectId && (a.ClassRoomId == es.Exam.ClassRoomId || a.ClassRoomId == Guid.Empty)))
            .Select(es => new ExamSubjectDto
            {
                Id = es.Id,
                ExamId = es.ExamId,
                SubjectId = es.SubjectId,
                SubjectName = $"{es.Exam.Name} - {es.Subject.Name}",
                MaxMarks = es.MaxMarks,
                PassMarks = es.PassMarks,
                ExamDate = es.ExamDate,
                TeacherId = teacher.Id,
                TeacherName = teacher.User.FullName,
                CanCurrentUserEdit = true
            })
            .ToList();

        return Ok(new TeacherDashboardDto
        {
            TeacherId = teacher.Id,
            TeacherName = teacher.User.FullName,
            TotalAllocatedClasses = allocatedClasses.Count,
            TodayClassesCount = schedule.Count,
            TodaySchedule = schedule,
            ClassesToMarkAttendance = classesToMark,
            PendingMarksEntryExams = pendingExams
        });
    }

    [HttpGet("student")]
    [HttpGet("parent")]
    [Authorize(Roles = "HOD,Teacher,Student")]
    public async Task<ActionResult<ParentStudentDashboardDto>> GetStudentDashboard([FromQuery] Guid? studentId)
    {
        Student? student = null;

        if (studentId.HasValue)
        {
            student = await _db.Students
                .Include(s => s.User)
                .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
                .FirstOrDefaultAsync(s => s.Id == studentId.Value && s.Status == StudentStatus.Active);

            if (student == null)
            {
                return NotFound(new { message = "Student profile is inactive, rejected, or does not exist." });
            }

            // Teacher check: teacher can only inspect students enrolled in their allocated classes
            if (_currentUserService.IsInRole("Teacher") && !_currentUserService.IsInRole("HOD"))
            {
                var teacher = await _db.Teachers
                    .Include(t => t.Allocations)
                    .FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);

                var allocatedClassIds = teacher?.Allocations
                    .Where(a => !a.IsDeleted)
                    .Select(a => a.ClassRoomId)
                    .Distinct()
                    .ToList() ?? new List<Guid>();

                if (!allocatedClassIds.Contains(student.ClassRoomId))
                {
                    return StatusCode(403, new { message = "You can only inspect student profiles for your allocated class cohorts." });
                }
            }

            if (_currentUserService.IsInRole("Student"))
            {
                var userEmail = _currentUserService.Email;
                if (student.UserId != _currentUserService.UserId && (string.IsNullOrEmpty(userEmail) || student.User == null || student.User.Email.ToLower() != userEmail.ToLower()))
                {
                    return StatusCode(403, new { message = "You can only inspect your own student dashboard." });
                }
            }
        }
        else if (_currentUserService.IsInRole("Student"))
        {
            var userEmail = _currentUserService.Email;
            student = await _db.Students
                .Include(s => s.User)
                .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
                .FirstOrDefaultAsync(s => (s.UserId == _currentUserService.UserId || (!string.IsNullOrEmpty(userEmail) && s.User != null && s.User.Email.ToLower() == userEmail.ToLower())) && s.Status == StudentStatus.Active);
        }
        else if (_currentUserService.IsInRole("Parent"))
        {
            var userEmail = _currentUserService.Email;
            student = await _db.Students
                .Include(s => s.User)
                .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
                .FirstOrDefaultAsync(s => !string.IsNullOrEmpty(userEmail) && s.GuardianEmail != null && s.GuardianEmail.ToLower() == userEmail.ToLower() && s.Status == StudentStatus.Active);
        }

        // A student or parent sees only their own record. Staff without a chosen student get a preview of one they may see.
        var isStudentOrParent = _currentUserService.IsInRole("Student") || _currentUserService.IsInRole("Parent");
        if (student == null && !studentId.HasValue && !isStudentOrParent)
        {
            var query = _db.Students
                .Include(s => s.User)
                .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
                .Where(s => s.Status == StudentStatus.Active);

            if (_currentUserService.IsInRole("Teacher") && !_currentUserService.IsInRole("HOD"))
            {
                var teacher = await _db.Teachers
                    .Include(t => t.Allocations)
                    .FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);

                var allocatedClassIds = teacher?.Allocations
                    .Where(a => !a.IsDeleted)
                    .Select(a => a.ClassRoomId)
                    .Distinct()
                    .ToList() ?? new List<Guid>();

                query = query.Where(s => allocatedClassIds.Contains(s.ClassRoomId));
            }

            student = await query.OrderBy(s => s.ClassRoomId).ThenBy(s => s.RollNumber).FirstOrDefaultAsync();
        }

        if (student == null) return NotFound(new { message = "No active student profile is linked to this account." });

        var attendances = await _db.Attendances.Where(a => a.StudentId == student.Id).ToListAsync();
        var attPct = attendances.Count > 0
            ? Math.Round((decimal)attendances.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late) / attendances.Count * 100, 1)
            : 0m;

        var dues = await _db.StudentFees
            .Where(sf => sf.StudentId == student.Id && sf.Status != PaymentStatus.Paid)
            .SumAsync(sf => (decimal?)(sf.BaseAmount - sf.DiscountAmount + sf.LateFeeAmount - sf.PaidAmount)) ?? 0m;

        var notices = await _db.Notices
            .Where(n => n.Audience == NoticeAudience.All || n.Audience == NoticeAudience.Student)
            .OrderByDescending(n => n.CreatedAt)
            .Take(4)
            .Select(n => new NoticeDto
            {
                Id = n.Id,
                Title = n.Title,
                Content = n.Content,
                CreatedAt = n.CreatedAt
            })
            .ToListAsync();

        var timetable = await _db.TimetableEntries
            .Where(t => t.ClassRoomId == student.ClassRoomId)
            .Include(t => t.Subject)
            .Include(t => t.Teacher).ThenInclude(tc => tc.User)
            .OrderBy(t => t.DayOfWeek)
            .ThenBy(t => t.PeriodNumber)
            .Select(t => new TimetableEntryDto
            {
                Id = t.Id,
                SubjectName = t.Subject.Name,
                TeacherName = t.Teacher.User.FullName,
                DayOfWeek = t.DayOfWeek,
                PeriodNumber = t.PeriodNumber,
                StartTime = t.StartTime.ToString(@"hh\:mm"),
                EndTime = t.EndTime.ToString(@"hh\:mm"),
                RoomNumber = t.RoomNumber
            })
            .ToListAsync();

        string? latestExamSummary = null;
        var latestExam = await _db.Exams
            .Where(e => e.ClassRoomId == student.ClassRoomId && e.IsPublished)
            .Include(e => e.ExamSubjects)
            .OrderByDescending(e => e.StartDate)
            .FirstOrDefaultAsync();

        if (latestExam != null && latestExam.ExamSubjects.Count > 0)
        {
            var examSubIds = latestExam.ExamSubjects.Select(es => es.Id).ToList();
            var studentMarks = await _db.ExamMarks
                .Where(m => examSubIds.Contains(m.ExamSubjectId) && m.StudentId == student.Id)
                .ToListAsync();

            decimal totalObtained = studentMarks.Where(m => !m.IsAbsent).Sum(m => m.MarksObtained);
            decimal totalMax = latestExam.ExamSubjects.Sum(es => es.MaxMarks);

            if (totalMax > 0 && studentMarks.Count > 0)
            {
                var pct = Math.Round((totalObtained / totalMax) * 100, 1);
                var gradeScales = await _db.GradeScales.OrderByDescending(g => g.MinPercentage).ToListAsync();
                var grade = Grading.GradeFor(gradeScales, pct) ?? "-";
                var passedAll = latestExam.ExamSubjects.All(es =>
                {
                    var mk = studentMarks.FirstOrDefault(m => m.ExamSubjectId == es.Id);
                    return mk != null && !mk.IsAbsent && mk.MarksObtained >= es.PassMarks;
                });
                var status = passedAll ? "Passed" : "Needs Improvement";
                latestExamSummary = $"{latestExam.Name}: {status} with Grade {grade} ({pct}%)";
            }
        }
        latestExamSummary ??= "Evaluations in progress for current term";

        return Ok(new ParentStudentDashboardDto
        {
            StudentId = student.Id,
            StudentName = student.User?.FullName ?? "Student",
            RollNumber = student.RollNumber,
            ClassName = student.ClassRoom.FullName,
            ClassDepartmentName = student.ClassRoom.Department?.Name,
            ClassRoomId = student.ClassRoomId,
            PhoneNumber = student.User?.PhoneNumber,
            GuardianName = student.GuardianName,
            GuardianPhone = student.GuardianPhone,
            Email = student.User?.Email,
            AttendancePercentage = attPct,
            FeesDue = dues,
            LatestExamResultSummary = latestExamSummary,
            RecentNotices = notices,
            Timetable = timetable
        });
    }
}

[ApiController]
[Route("api/v1/audit-logs")]
[Authorize(Roles = "HOD")]
public class AuditLogsController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    public AuditLogsController(ApplicationDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<AuditLogDto>>> GetAuditLogs(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 15,
        [FromQuery] string? action = null,
        [FromQuery] string? entity = null,
        [FromQuery] string? search = null)
    {
        var query = _db.AuditLogs.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(a => a.Action.ToLower() == action.ToLower());
        }

        if (!string.IsNullOrWhiteSpace(entity))
        {
            query = query.Where(a => a.EntityName.ToLower() == entity.ToLower());
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.ToLower();
            query = query.Where(a => (a.UserEmail != null && a.UserEmail.ToLower().Contains(s)) ||
                                     a.Action.ToLower().Contains(s) ||
                                     a.EntityName.ToLower().Contains(s) ||
                                     (a.EntityId != null && a.EntityId.ToLower().Contains(s)));
        }

        var total = await query.CountAsync();
        var logs = await query
            .OrderByDescending(a => a.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(a => new AuditLogDto
            {
                Id = a.Id,
                UserId = a.UserId,
                UserEmail = a.UserEmail,
                Action = a.Action,
                EntityName = a.EntityName,
                EntityId = a.EntityId,
                OldValuesJson = a.OldValuesJson,
                NewValuesJson = a.NewValuesJson,
                IpAddress = a.IpAddress,
                CreatedAt = a.CreatedAt
            })
            .ToListAsync();

        await FillReadableAsync(logs);

        return Ok(PagedResult<AuditLogDto>.Create(logs, total, page, pageSize));
    }

    /// <summary>Sign-in events happen before the request knows who is calling; the user they are about is the actor.</summary>
    private static readonly HashSet<string> SignInActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Login", "AccountLockout", "EmailOtpVerified", "TotpVerified", "TotpVerifyFailed", "TotpConfirmFailed",
        "TotpEnrolled", "TotpRecoveryCodeUsed", "TotpRecoveryCodesRegenerated", "KeepPassword", "ResetPassword", "ChangePassword"
    };

    private static bool IsGuid(string? s, out Guid id) => Guid.TryParse(s, out id);

    private async Task FillReadableAsync(List<AuditLogDto> logs)
    {
        if (logs.Count == 0) return;

        static bool Anonymous(string? e) => string.IsNullOrWhiteSpace(e) || e.Equals("Anonymous", StringComparison.OrdinalIgnoreCase);

        // 1. Who did it: by user id, else by email, else (sign-in events) the user the event is about.
        var userIds = new HashSet<Guid>();
        var emails = new HashSet<string>();
        foreach (var l in logs)
        {
            if (l.UserId.HasValue) userIds.Add(l.UserId.Value);
            else if (!Anonymous(l.UserEmail)) emails.Add(l.UserEmail!.ToLower());
            else if (l.EntityName == "User" && SignInActions.Contains(l.Action) && IsGuid(l.EntityId, out var uid)) userIds.Add(uid);
        }
        // Record labels for user-targeted rows need the same lookup.
        foreach (var l in logs.Where(x => x.EntityName == "User" && IsGuid(x.EntityId, out _)))
            userIds.Add(Guid.Parse(l.EntityId!));

        var emailList = emails.ToList();
        var users = await _db.Users.AsNoTracking().IgnoreQueryFilters()
            .Where(u => userIds.Contains(u.Id) || emailList.Contains(u.Email.ToLower()))
            .Select(u => new { u.Id, u.Email, u.FirstName, u.LastName })
            .ToListAsync();
        var byId = users.ToDictionary(u => u.Id, u => (Name: $"{u.FirstName} {u.LastName}".Trim(), u.Email));
        var byEmail = users.GroupBy(u => u.Email.ToLower()).ToDictionary(g => g.Key, g => $"{g.First().FirstName} {g.First().LastName}".Trim());

        foreach (var l in logs)
        {
            if (l.UserId.HasValue && byId.TryGetValue(l.UserId.Value, out var a))
            {
                l.ActorName = a.Name;
                if (Anonymous(l.UserEmail)) l.UserEmail = a.Email;
            }
            else if (!Anonymous(l.UserEmail) && byEmail.TryGetValue(l.UserEmail!.ToLower(), out var n))
            {
                l.ActorName = n;
            }
            else if (Anonymous(l.UserEmail) && l.EntityName == "User" && SignInActions.Contains(l.Action)
                     && IsGuid(l.EntityId, out var target) && byId.TryGetValue(target, out var t))
            {
                l.ActorName = t.Name;
                l.UserEmail = t.Email;
            }
        }

        // 2. What it was done to.
        List<Guid> Ids(string entity) => logs.Where(l => l.EntityName == entity && IsGuid(l.EntityId, out _))
            .Select(l => Guid.Parse(l.EntityId!)).Distinct().ToList();

        var students = Ids("Student");
        var studentNames = students.Count == 0 ? new() : (await _db.Students.AsNoTracking().IgnoreQueryFilters()
            .Where(s => students.Contains(s.Id)).Select(s => new { s.Id, s.User.FirstName, s.User.LastName }).ToListAsync())
            .ToDictionary(s => s.Id, s => $"{s.FirstName} {s.LastName}".Trim());
        var teachers = Ids("Teacher");
        var teacherNames = teachers.Count == 0 ? new() : (await _db.Teachers.AsNoTracking().IgnoreQueryFilters()
            .Where(t => teachers.Contains(t.Id)).Select(t => new { t.Id, t.User.FirstName, t.User.LastName }).ToListAsync())
            .ToDictionary(t => t.Id, t => $"{t.FirstName} {t.LastName}".Trim());
        var classIds = Ids("ClassRoom");
        var classNames = classIds.Count == 0 ? new() : (await _db.Classes.AsNoTracking().IgnoreQueryFilters()
            .Where(c => classIds.Contains(c.Id)).ToListAsync()).ToDictionary(c => c.Id, c => c.FullName);
        var examIds = Ids("Exam");
        var examNames = examIds.Count == 0 ? new() : await _db.Exams.AsNoTracking().IgnoreQueryFilters()
            .Where(e => examIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Name);
        var noticeIds = Ids("Notice");
        var noticeNames = noticeIds.Count == 0 ? new() : await _db.Notices.AsNoTracking().IgnoreQueryFilters()
            .Where(n => noticeIds.Contains(n.Id)).ToDictionaryAsync(n => n.Id, n => n.Title);
        var subjectIds = Ids("Subject");
        var subjectNames = subjectIds.Count == 0 ? new() : await _db.Subjects.AsNoTracking().IgnoreQueryFilters()
            .Where(s => subjectIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name);
        var yearIds = Ids("AcademicYear");
        var yearNames = yearIds.Count == 0 ? new() : await _db.AcademicYears.AsNoTracking().IgnoreQueryFilters()
            .Where(y => yearIds.Contains(y.Id)).ToDictionaryAsync(y => y.Id, y => y.Name);
        var deptIds = Ids("Department");
        var deptNames = deptIds.Count == 0 ? new() : await _db.Departments.AsNoTracking().IgnoreQueryFilters()
            .Where(d => deptIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name);
        var admissionIds = Ids("Admission");
        var admissionNames = admissionIds.Count == 0 ? new() : (await _db.Admissions.AsNoTracking().IgnoreQueryFilters()
            .Where(x => admissionIds.Contains(x.Id)).Select(x => new { x.Id, x.FirstName, x.LastName }).ToListAsync())
            .ToDictionary(x => x.Id, x => $"{x.FirstName} {x.LastName}".Trim());
        var classAtt = logs.Where(l => l.EntityName == "Attendance" && IsGuid(l.EntityId, out _)).Select(l => Guid.Parse(l.EntityId!)).Distinct().ToList();
        if (classAtt.Count > 0)
        {
            foreach (var c in await _db.Classes.AsNoTracking().IgnoreQueryFilters().Where(c => classAtt.Contains(c.Id)).ToListAsync())
                classNames[c.Id] = c.FullName;
        }

        foreach (var l in logs)
        {
            if (!IsGuid(l.EntityId, out var id)) continue;
            string? label = l.EntityName switch
            {
                "User" => byId.TryGetValue(id, out var u) ? u.Name : null,
                "Student" => studentNames.GetValueOrDefault(id),
                "Teacher" => teacherNames.GetValueOrDefault(id),
                "ClassRoom" or "Attendance" => classNames.GetValueOrDefault(id),
                "Exam" => examNames.GetValueOrDefault(id),
                "Notice" => noticeNames.GetValueOrDefault(id),
                "Subject" => subjectNames.GetValueOrDefault(id),
                "AcademicYear" => yearNames.GetValueOrDefault(id),
                "Department" => deptNames.GetValueOrDefault(id),
                "Admission" => admissionNames.GetValueOrDefault(id),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(label)) l.RecordLabel = label;
        }
    }
}
