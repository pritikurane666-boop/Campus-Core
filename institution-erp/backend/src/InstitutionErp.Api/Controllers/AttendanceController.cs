using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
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
[Route("api/v1/[controller]")]
[Authorize]
public class AttendanceController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly INotificationSender _notificationSender;
    private readonly IAuditLogService _auditLogService;
    private readonly ICurrentUserService _currentUserService;

    public AttendanceController(
        ApplicationDbContext db,
        INotificationSender notificationSender,
        IAuditLogService auditLogService,
        ICurrentUserService currentUserService)
    {
        _db = db;
        _notificationSender = notificationSender;
        _auditLogService = auditLogService;
        _currentUserService = currentUserService;
    }

    public const string HodCannotMarkMessage = "HOD can view attendance; only teachers mark it.";

    [HttpPost("mark")]
    [Authorize(Roles = "HOD,Teacher")]
    public async Task<IActionResult> MarkAttendance([FromBody] BulkMarkAttendanceRequest request)
    {
        // Only teachers mark student attendance. The HOD can view every class but never writes it.
        if (!_currentUserService.IsInRole("Teacher"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = HodCannotMarkMessage });
        }

        var targetDate = DateTime.SpecifyKind(request.Date.Date, DateTimeKind.Utc);
        var nextDate = targetDate.AddDays(1);
        var today = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);

        if (targetDate > today)
        {
            return BadRequest(new { message = "Attendance cannot be marked for a future date." });
        }

        // Teachers can only mark or edit the same day
        if (targetDate != today)
        {
            return BadRequest(new { message = "Attendance can only be marked or edited on the same day." });
        }

        // The teacher must be allocated to this class
        var teacher = await _db.Teachers.FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
        if (teacher == null) return TeacherScope.NoProfile();

        // Attendance is marked lecture by lecture, from the teacher's own timetable.
        if (request.TimetableEntryId is not { } entryId || entryId == Guid.Empty)
        {
            return BadRequest(new { message = "Choose the lecture from your timetable to mark its attendance." });
        }
        var entry = await _db.TimetableEntries
            .Include(t => t.Subject)
            .FirstOrDefaultAsync(t => t.Id == entryId);
        if (entry == null)
        {
            return BadRequest(new { message = "That lecture is no longer in the timetable. Reload the page." });
        }
        if (entry.ClassRoomId != request.ClassRoomId)
        {
            return BadRequest(new { message = "That lecture belongs to a different class." });
        }
        if (entry.TeacherId != teacher.Id)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "This lecture is taught by another teacher. You can mark only your own lectures." });
        }
        if (entry.DayOfWeek != targetDate.DayOfWeek)
        {
            return BadRequest(new { message = $"This lecture is on {entry.DayOfWeek}s, so it can't be marked today." });
        }
        var period = entry.PeriodNumber;
        var subjectName = entry.Subject?.Name ?? "lecture";
        var lectureLabel = $"{subjectName} (lecture {period}, {entry.StartTime:hh\\:mm}-{entry.EndTime:hh\\:mm})";

        var classStudents = await _db.Students
            .Where(s => s.ClassRoomId == request.ClassRoomId && s.Status == StudentStatus.Active)
            .Include(s => s.User)
            .ToListAsync();

        var records = request.Records ?? new List<MarkAttendanceItem>();
        var classIds = classStudents.Select(s => s.Id).ToHashSet();
        var strangers = records.Select(r => r.StudentId).Distinct().Where(id => !classIds.Contains(id)).ToList();
        if (strangers.Count > 0)
        {
            return BadRequest(new
            {
                message = $"{strangers.Count} of the records are for students who are not active in this class. Reload the class list and try again.",
                studentIds = strangers
            });
        }
        if (records.Select(r => r.StudentId).Distinct().Count() != records.Count)
        {
            return BadRequest(new { message = "Each student can appear only once in an attendance list." });
        }
        if (records.Any(r => !Enum.IsDefined(typeof(AttendanceStatus), r.Status)))
        {
            return BadRequest(new { message = "Each record needs a valid attendance status." });
        }

        var existingAttendances = await _db.Attendances
            .Where(a => a.ClassRoomId == request.ClassRoomId && a.Date >= targetDate && a.Date < nextDate && a.PeriodNumber == period)
            .ToListAsync();

        // Students already marked absent in another lecture today got an email then; only the first absence of the day is emailed.
        var absentEarlierToday = (await _db.Attendances
            .Where(a => a.ClassRoomId == request.ClassRoomId && a.Date >= targetDate && a.Date < nextDate
                        && a.PeriodNumber != period && a.Status == AttendanceStatus.Absent)
            .Select(a => a.StudentId)
            .Distinct()
            .ToListAsync()).ToHashSet();

        var absentStudentsToNotify = new List<Student>();

        foreach (var record in records)
        {
            var student = classStudents.First(s => s.Id == record.StudentId);

            var existing = existingAttendances.FirstOrDefault(a => a.StudentId == student.Id);
            if (existing != null)
            {
                var wasAbsent = existing.Status == AttendanceStatus.Absent;
                existing.Status = record.Status;
                existing.Remarks = record.Remarks;
                existing.MarkedBy = _currentUserService.Email ?? "Teacher";
                existing.TimetableEntryId = entry.Id;
                existing.SubjectId = entry.SubjectId;

                if (record.Status == AttendanceStatus.Absent && !wasAbsent)
                {
                    absentStudentsToNotify.Add(student);
                }
            }
            else
            {
                var att = new Attendance
                {
                    StudentId = student.Id,
                    ClassRoomId = request.ClassRoomId,
                    Date = DateTime.SpecifyKind(targetDate, DateTimeKind.Utc),
                    PeriodNumber = period,
                    TimetableEntryId = entry.Id,
                    SubjectId = entry.SubjectId,
                    Status = record.Status,
                    Remarks = record.Remarks,
                    MarkedBy = _currentUserService.Email ?? "Teacher"
                };
                _db.Attendances.Add(att);

                if (record.Status == AttendanceStatus.Absent)
                {
                    absentStudentsToNotify.Add(student);
                }
            }
        }

        await _db.SaveChangesAsync();
        DashboardCache.Invalidate(HttpContext); // today's attendance % on the HOD dashboard

        // Automated notification to absent students
        foreach (var student in absentStudentsToNotify)
        {
            var msg = $"You were marked ABSENT for {lectureLabel} on {targetDate:dd MMM yyyy}. Please submit an explanation or leave application if applicable.";
            await _notificationSender.SendNotificationAsync(
                student.UserId,
                "Student Absence Alert",
                msg,
                NotificationChannelType.InApp,
                "Attendance",
                student.Id.ToString()
            );

            if (!string.IsNullOrEmpty(student.User?.Email) && !absentEarlierToday.Contains(student.Id))
            {
                await _notificationSender.QueueOutboxAsync(
                    NotificationChannelType.Email,
                    student.User.Email,
                    "Attendance Notice - Absenteeism Alert",
                    $"<p>Dear {student.User.FirstName},</p><p>{msg}</p><p>Please contact the HOD or class teacher if this was unintended.</p>"
                );
            }
        }

        await _auditLogService.LogAsync("MarkAttendance", "Attendance", request.ClassRoomId.ToString(), null, new { date = targetDate, period, subject = subjectName, count = records.Count });

        return Ok(new { message = "Attendance recorded successfully.", notificationsSent = absentStudentsToNotify.Count });
    }

    [HttpGet("class/{classId}")]
    public async Task<ActionResult<ClassAttendanceSummaryDto>> GetClassAttendance(
        Guid classId,
        [FromQuery] DateTime? date,
        [FromQuery] Guid? timetableEntryId = null,
        [FromQuery] int? period = null)
    {
        var targetDate = DateTime.SpecifyKind((date ?? DateTime.UtcNow).Date, DateTimeKind.Utc);
        var nextDate = targetDate.AddDays(1);

        var classRoom = await _db.Classes.FindAsync(classId);
        if (classRoom == null) return NotFound("Class not found.");

        var isAdmin = _currentUserService.IsInRole("HOD");
        if (isAdmin)
        {
            // Allowed
        }
        else if (_currentUserService.IsInRole("Teacher"))
        {
            var teacher = await _db.Teachers.FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
            if (teacher == null) return TeacherScope.NoProfile();

            var isAllocated = await _db.TeacherAllocations.AnyAsync(a => a.TeacherId == teacher.Id && a.ClassRoomId == classId && !a.IsDeleted)
                || await _db.TimetableEntries.AnyAsync(t => t.TeacherId == teacher.Id && t.ClassRoomId == classId);
            if (!isAllocated)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allocated to this class." });
            }
        }
        else
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only the HOD and assigned teachers can view class attendance sheets." });
        }

        // Which lecture: the timetable slot asked for, else the period number, else whole-day marks (period 0).
        TimetableEntry? lecture = null;
        if (timetableEntryId is { } tid && tid != Guid.Empty)
        {
            lecture = await _db.TimetableEntries.AsNoTracking().Include(t => t.Subject).FirstOrDefaultAsync(t => t.Id == tid);
            if (lecture == null || lecture.ClassRoomId != classId)
            {
                return NotFound(new { message = "That lecture was not found in this class's timetable." });
            }
        }
        var lecturePeriod = lecture?.PeriodNumber ?? period ?? 0;

        var students = await _db.Students
            .Where(s => s.ClassRoomId == classId && s.Status == StudentStatus.Active)
            .Include(s => s.User)
            .OrderBy(s => s.RollNumber)
            .ToListAsync();

        var attendances = await _db.Attendances
            .Include(a => a.Subject)
            .Where(a => a.ClassRoomId == classId && a.Date >= targetDate && a.Date < nextDate && a.PeriodNumber == lecturePeriod)
            .ToListAsync();

        if (lecture == null && lecturePeriod > 0)
        {
            lecture = await _db.TimetableEntries.AsNoTracking().Include(t => t.Subject)
                .FirstOrDefaultAsync(t => t.ClassRoomId == classId && t.DayOfWeek == targetDate.DayOfWeek && t.PeriodNumber == lecturePeriod);
        }

        var markerNames = await MarkerNamesAsync(attendances.Where(a => !string.IsNullOrEmpty(a.MarkedBy)).Select(a => a.MarkedBy!).Distinct().ToList());

        var records = students.Select(s =>
        {
            var att = attendances.FirstOrDefault(a => a.StudentId == s.Id);
            return new AttendanceRecordDto
            {
                Id = att?.Id ?? Guid.Empty,
                StudentId = s.Id,
                StudentName = s.User?.FullName ?? "Student",
                RollNumber = s.RollNumber,
                Date = targetDate,
                Status = att?.Status ?? AttendanceStatus.Present,
                Remarks = att?.Remarks,
                MarkedBy = string.IsNullOrEmpty(att?.MarkedBy) ? null : markerNames.GetValueOrDefault(att!.MarkedBy!.ToLower(), att.MarkedBy!)
            };
        }).ToList();

        // Count only what was actually recorded, so an unmarked day shows zeros instead of "everyone present".
        // Same meaning as the HOD overview: PresentCount is Present only, Late is counted separately, and the
        // percentage is (Present + Late) out of the students actually marked.
        var activeIds = students.Select(s => s.Id).ToHashSet();
        var recorded = attendances.Where(a => activeIds.Contains(a.StudentId)).ToList();
        var presentCount = recorded.Count(r => r.Status == AttendanceStatus.Present);
        var absentCount = recorded.Count(r => r.Status == AttendanceStatus.Absent);
        var lateCount = recorded.Count(r => r.Status == AttendanceStatus.Late);
        var leaveCount = recorded.Count(r => r.Status == AttendanceStatus.Leave);

        var isMarked = attendances.Count > 0;

        return Ok(new ClassAttendanceSummaryDto
        {
            ClassRoomId = classId,
            ClassName = classRoom.FullName,
            Date = targetDate,
            TotalStudents = students.Count,
            PresentCount = presentCount,
            AbsentCount = absentCount,
            LateCount = lateCount,
            LeaveCount = leaveCount,
            PresentPercentage = recorded.Count > 0 ? Math.Round((decimal)(presentCount + lateCount) / recorded.Count * 100, 1) : 0,
            IsMarked = isMarked,
            PeriodNumber = lecturePeriod,
            SubjectName = lecture?.Subject?.Name ?? attendances.Select(a => a.Subject?.Name).FirstOrDefault(n => n != null),
            StartTime = lecture?.StartTime.ToString(@"hh\:mm"),
            EndTime = lecture?.EndTime.ToString(@"hh\:mm"),
            Records = records
        });
    }

    /// <summary>
    /// HOD view: one row per class for a date, with how many students were present, absent, late or on leave,
    /// whether the class teacher marked attendance that day and who marked it.
    /// </summary>
    [HttpGet("overview")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<List<ClassAttendanceOverviewDto>>> GetOverview([FromQuery] DateTime? date, [FromQuery] Guid? academicYearId = null)
    {
        var targetDate = DateTime.SpecifyKind((date ?? DateTime.UtcNow).Date, DateTimeKind.Utc);
        var nextDate = targetDate.AddDays(1);

        if (academicYearId is { } asked && asked != Guid.Empty && !await _db.AcademicYears.AnyAsync(y => y.Id == asked))
        {
            return BadRequest(new { message = "That academic year was not found." });
        }

        // Only one academic year at a time: the one asked for, else the current one.
        var yearId = academicYearId is { } requested && requested != Guid.Empty
            ? requested
            : (await AcademicCalendar.CurrentYearAsync(_db))?.Id;

        var classQuery = _db.Classes.AsNoTracking().Include(c => c.AcademicYear).AsQueryable();
        if (yearId.HasValue) classQuery = classQuery.Where(c => c.AcademicYearId == yearId.Value);
        var classes = await classQuery.ToListAsync();

        var activeStudents = await _db.Students.AsNoTracking()
            .Where(s => s.Status == StudentStatus.Active)
            .Select(s => new { s.Id, s.ClassRoomId })
            .ToListAsync();

        var dayRecords = await _db.Attendances.AsNoTracking()
            .Where(a => a.Date >= targetDate && a.Date < nextDate)
            .ToListAsync();

        var markerEmails = dayRecords.Where(a => !string.IsNullOrEmpty(a.MarkedBy)).Select(a => a.MarkedBy!).Distinct().ToList();
        var markerNames = await MarkerNamesAsync(markerEmails);

        var classIds = classes.Select(c => c.Id).ToList();
        var dayTimetable = await _db.TimetableEntries.AsNoTracking()
            .Include(t => t.Subject)
            .Include(t => t.Teacher).ThenInclude(t => t.User)
            .Where(t => classIds.Contains(t.ClassRoomId) && t.DayOfWeek == targetDate.DayOfWeek)
            .ToListAsync();
        var recordSubjectIds = dayRecords.Where(a => a.SubjectId.HasValue).Select(a => a.SubjectId!.Value).Distinct().ToList();
        var subjectNames = await _db.Subjects.AsNoTracking().IgnoreQueryFilters()
            .Where(s => recordSubjectIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.Name);

        var rows = classes.Select(c =>
        {
            var studentIds = activeStudents.Where(s => s.ClassRoomId == c.Id).Select(s => s.Id).ToHashSet();
            var classRecords = dayRecords.Where(a => a.ClassRoomId == c.Id).ToList();
            var counted = classRecords.Where(a => studentIds.Contains(a.StudentId)).ToList();

            var present = counted.Count(a => a.Status == AttendanceStatus.Present);
            var late = counted.Count(a => a.Status == AttendanceStatus.Late);
            // Students with at least one lecture marked today.
            var marked = counted.Select(a => a.StudentId).Distinct().Count();

            var lastMarker = classRecords
                .OrderByDescending(a => a.UpdatedAt ?? a.CreatedAt)
                .Select(a => a.MarkedBy)
                .FirstOrDefault(m => !string.IsNullOrEmpty(m));

            var slots = dayTimetable.Where(t => t.ClassRoomId == c.Id).ToList();
            var periods = slots.Select(t => t.PeriodNumber)
                .Union(classRecords.Select(a => a.PeriodNumber))
                .Distinct()
                .OrderBy(p => p)
                .ToList();
            var lectures = periods.Select(p =>
            {
                var slot = slots.FirstOrDefault(t => t.PeriodNumber == p);
                var lectureRecords = counted.Where(a => a.PeriodNumber == p).ToList();
                var lectureMarker = classRecords.Where(a => a.PeriodNumber == p)
                    .OrderByDescending(a => a.UpdatedAt ?? a.CreatedAt)
                    .Select(a => a.MarkedBy)
                    .FirstOrDefault(m => !string.IsNullOrEmpty(m));
                var recordSubject = lectureRecords.Select(a => a.SubjectId).FirstOrDefault(id => id.HasValue);
                return new LectureAttendanceDto
                {
                    PeriodNumber = p,
                    TimetableEntryId = slot?.Id,
                    SubjectName = slot?.Subject?.Name
                        ?? (recordSubject is { } sid && subjectNames.TryGetValue(sid, out var sn) ? sn : (p == 0 ? "Whole day" : $"Lecture {p}")),
                    TeacherName = slot?.Teacher?.User?.FullName,
                    StartTime = slot?.StartTime.ToString(@"hh\:mm"),
                    EndTime = slot?.EndTime.ToString(@"hh\:mm"),
                    IsMarked = classRecords.Any(a => a.PeriodNumber == p),
                    MarkedCount = lectureRecords.Count,
                    PresentCount = lectureRecords.Count(a => a.Status == AttendanceStatus.Present),
                    AbsentCount = lectureRecords.Count(a => a.Status == AttendanceStatus.Absent),
                    LateCount = lectureRecords.Count(a => a.Status == AttendanceStatus.Late),
                    LeaveCount = lectureRecords.Count(a => a.Status == AttendanceStatus.Leave),
                    MarkedBy = lectureMarker == null ? null : markerNames.GetValueOrDefault(lectureMarker.ToLower(), lectureMarker)
                };
            }).ToList();

            return new ClassAttendanceOverviewDto
            {
                ClassRoomId = c.Id,
                ClassName = c.FullName,
                AcademicYearId = c.AcademicYearId,
                AcademicYearName = c.AcademicYear?.Name ?? string.Empty,
                Date = targetDate,
                TotalStudents = studentIds.Count,
                MarkedCount = marked,
                PresentCount = present,
                AbsentCount = counted.Count(a => a.Status == AttendanceStatus.Absent),
                LateCount = late,
                LeaveCount = counted.Count(a => a.Status == AttendanceStatus.Leave),
                // Lecture-wise: (Present + Late) out of every lecture mark recorded today.
                PresentPercentage = counted.Count > 0 ? Math.Round((decimal)(present + late) / counted.Count * 100, 1) : 0,
                IsMarked = classRecords.Count > 0,
                MarkedBy = lastMarker == null ? null : markerNames.GetValueOrDefault(lastMarker.ToLower(), lastMarker),
                LecturesScheduled = lectures.Count,
                LecturesMarked = lectures.Count(l => l.IsMarked),
                Lectures = lectures
            };
        })
        .OrderBy(r => r.ClassName)
        .ToList();

        return Ok(rows);
    }

    /// <summary>
    /// The signed-in teacher's lectures on a day (from the timetable), each with whether its attendance is marked.
    /// </summary>
    [HttpGet("my-lectures")]
    [Authorize(Roles = "Teacher")]
    public async Task<ActionResult<List<TeacherLectureDto>>> GetMyLectures([FromQuery] DateTime? date)
    {
        var targetDate = DateTime.SpecifyKind((date ?? DateTime.UtcNow).Date, DateTimeKind.Utc);
        var nextDate = targetDate.AddDays(1);

        var teacher = await _db.Teachers.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
        if (teacher == null) return TeacherScope.NoProfile();

        var slots = await _db.TimetableEntries.AsNoTracking()
            .Include(t => t.ClassRoom)
            .Include(t => t.Subject)
            .Where(t => t.TeacherId == teacher.Id && t.DayOfWeek == targetDate.DayOfWeek)
            .OrderBy(t => t.StartTime).ThenBy(t => t.PeriodNumber)
            .ToListAsync();
        if (slots.Count == 0) return Ok(new List<TeacherLectureDto>());

        var classIds = slots.Select(t => t.ClassRoomId).Distinct().ToList();
        var students = await _db.Students.AsNoTracking()
            .Where(s => classIds.Contains(s.ClassRoomId) && s.Status == StudentStatus.Active)
            .Select(s => new { s.Id, s.ClassRoomId })
            .ToListAsync();
        var activeIds = students.Select(s => s.Id).ToHashSet();
        var marks = await _db.Attendances.AsNoTracking()
            .Where(a => classIds.Contains(a.ClassRoomId) && a.Date >= targetDate && a.Date < nextDate)
            .Select(a => new { a.ClassRoomId, a.PeriodNumber, a.StudentId })
            .ToListAsync();

        var result = slots.Select(t =>
        {
            var lectureMarks = marks.Where(m => m.ClassRoomId == t.ClassRoomId && m.PeriodNumber == t.PeriodNumber).ToList();
            return new TeacherLectureDto
            {
                TimetableEntryId = t.Id,
                ClassRoomId = t.ClassRoomId,
                ClassName = t.ClassRoom?.FullName ?? "Class",
                SubjectId = t.SubjectId,
                SubjectName = t.Subject?.Name ?? "Subject",
                PeriodNumber = t.PeriodNumber,
                StartTime = t.StartTime.ToString(@"hh\:mm"),
                EndTime = t.EndTime.ToString(@"hh\:mm"),
                RoomNumber = t.RoomNumber,
                TotalStudents = students.Count(s => s.ClassRoomId == t.ClassRoomId),
                MarkedCount = lectureMarks.Count(m => activeIds.Contains(m.StudentId)),
                IsMarked = lectureMarks.Count > 0
            };
        }).ToList();

        return Ok(result);
    }

    private async Task<Dictionary<string, string>> MarkerNamesAsync(List<string> emails)
    {
        if (emails.Count == 0) return new Dictionary<string, string>();
        var lowered = emails.Select(e => e.ToLower()).ToList();
        var users = await _db.Users.AsNoTracking()
            .Where(u => lowered.Contains(u.Email.ToLower()))
            .Select(u => new { u.Email, u.FirstName, u.LastName })
            .ToListAsync();
        return users
            .GroupBy(u => u.Email.ToLower())
            .ToDictionary(g => g.Key, g => $"{g.First().FirstName} {g.First().LastName}".Trim());
    }

    [HttpGet("student/{studentId}/summary")]
    public async Task<ActionResult<StudentAttendanceSummaryDto>> GetStudentSummary(Guid studentId)
    {
        var student = await _db.Students
            .Include(s => s.User)
            .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
            .FirstOrDefaultAsync(s => s.Id == studentId);

        if (student == null) return NotFound();

        // RBAC check: HOD/Admin, allocated Teacher, or self-student/parent
        var isAdmin = _currentUserService.IsInRole("HOD");
        if (isAdmin)
        {
            // Allowed
        }
        else if (_currentUserService.IsInRole("Teacher"))
        {
            var teacher = await _db.Teachers.FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
            if (teacher == null) return TeacherScope.NoProfile();

            var isAllocated = await _db.TeacherAllocations.AnyAsync(a => a.TeacherId == teacher.Id && a.ClassRoomId == student.ClassRoomId && !a.IsDeleted);
            if (!isAllocated)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allocated to this student's class." });
            }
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

        var attendances = await _db.Attendances
            .Where(a => a.StudentId == studentId)
            .ToListAsync();

        var total = attendances.Count;
        var present = attendances.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late);
        var absent = attendances.Count(a => a.Status == AttendanceStatus.Absent);
        var late = attendances.Count(a => a.Status == AttendanceStatus.Late);
        var leave = attendances.Count(a => a.Status == AttendanceStatus.Leave);
        // No attendance recorded yet: there is no percentage, and the student is not "low attendance".
        decimal? pct = total > 0 ? Math.Round((decimal)present / total * 100, 1) : null;

        return Ok(new StudentAttendanceSummaryDto
        {
            StudentId = student.Id,
            StudentName = student.User?.FullName ?? "Student",
            RollNumber = student.RollNumber,
            ClassName = student.ClassRoom?.FullName ?? "N/A",
            ClassDepartmentName = student.ClassRoom?.Department?.Name,
            TotalDays = total,
            PresentDays = present,
            AbsentDays = absent,
            LateDays = late,
            LeaveDays = leave,
            AttendancePercentage = pct
        });
    }

    [HttpGet("low-attendance")]
    [Authorize(Roles = "HOD,Teacher")]
    public async Task<ActionResult<List<StudentAttendanceSummaryDto>>> GetLowAttendanceStudents([FromQuery] Guid? classId)
    {
        var query = _db.Students
            .Where(s => s.Status == StudentStatus.Active)
            .Include(s => s.User)
            .Include(s => s.ClassRoom).ThenInclude(c => c.Department)
            .AsNoTracking();

        var isAdmin = _currentUserService.IsInRole("HOD");
        if (!isAdmin && _currentUserService.IsInRole("Teacher"))
        {
            var teacher = await _db.Teachers.FirstOrDefaultAsync(t => t.UserId == _currentUserService.UserId);
            if (teacher == null) return TeacherScope.NoProfile();

            var allocatedClassIds = await _db.TeacherAllocations
                .Where(a => a.TeacherId == teacher.Id && !a.IsDeleted)
                .Select(a => a.ClassRoomId)
                .ToListAsync();

            query = query.Where(s => allocatedClassIds.Contains(s.ClassRoomId));
        }

        if (classId.HasValue) query = query.Where(s => s.ClassRoomId == classId.Value);

        var students = await query.ToListAsync();
        var allAttendances = await _db.Attendances.ToListAsync();

        var lowList = new List<StudentAttendanceSummaryDto>();

        foreach (var s in students)
        {
            var studentAtt = allAttendances.Where(a => a.StudentId == s.Id).ToList();
            var total = studentAtt.Count;
            if (total == 0) continue;

            var present = studentAtt.Count(a => a.Status == AttendanceStatus.Present || a.Status == AttendanceStatus.Late);
            var pct = Math.Round((decimal)present / total * 100, 1);

            if (pct < 75.0m)
            {
                lowList.Add(new StudentAttendanceSummaryDto
                {
                    StudentId = s.Id,
                    StudentName = s.User?.FullName ?? "Student",
                    RollNumber = s.RollNumber,
                    ClassName = s.ClassRoom?.FullName ?? "N/A",
                    ClassDepartmentName = s.ClassRoom?.Department?.Name,
                    TotalDays = total,
                    PresentDays = present,
                    AbsentDays = studentAtt.Count(a => a.Status == AttendanceStatus.Absent),
                    LateDays = studentAtt.Count(a => a.Status == AttendanceStatus.Late),
                    LeaveDays = studentAtt.Count(a => a.Status == AttendanceStatus.Leave),
                    AttendancePercentage = pct
                });
            }
        }

        return Ok(lowList);
    }
}
