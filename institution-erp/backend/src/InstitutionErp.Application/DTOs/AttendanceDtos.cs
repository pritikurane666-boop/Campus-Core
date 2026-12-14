using InstitutionErp.Domain.Enums;

namespace InstitutionErp.Application.DTOs;

public class AttendanceRecordDto
{
    public Guid Id { get; set; }
    public Guid StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public string RollNumber { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public AttendanceStatus Status { get; set; }
    public string? Remarks { get; set; }
    public string? MarkedBy { get; set; }
}

public record MarkAttendanceItem(
    Guid StudentId,
    AttendanceStatus Status,
    string? Remarks
);

public record BulkMarkAttendanceRequest(
    Guid ClassRoomId,
    DateTime Date,
    List<MarkAttendanceItem> Records,
    // The timetable lecture being marked. Teachers mark attendance lecture by lecture.
    Guid? TimetableEntryId = null
);

/// <summary>One lecture in a teacher's timetable on a day, and whether its attendance is marked.</summary>
public class TeacherLectureDto
{
    public Guid TimetableEntryId { get; set; }
    public Guid ClassRoomId { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public Guid SubjectId { get; set; }
    public string SubjectName { get; set; } = string.Empty;
    public int PeriodNumber { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public string? RoomNumber { get; set; }
    public int TotalStudents { get; set; }
    public int MarkedCount { get; set; }
    public bool IsMarked { get; set; }
}

/// <summary>One lecture of a class on a day, for the HOD: who teaches it and its attendance.</summary>
public class LectureAttendanceDto
{
    public int PeriodNumber { get; set; }
    public Guid? TimetableEntryId { get; set; }
    public string SubjectName { get; set; } = string.Empty;
    public string? TeacherName { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public bool IsMarked { get; set; }
    public int MarkedCount { get; set; }
    public int PresentCount { get; set; }
    public int AbsentCount { get; set; }
    public int LateCount { get; set; }
    public int LeaveCount { get; set; }
    public string? MarkedBy { get; set; }
}

public class StudentAttendanceSummaryDto
{
    public Guid StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public string RollNumber { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public string? ClassDepartmentName { get; set; }
    public int TotalDays { get; set; }
    public int PresentDays { get; set; }
    public int AbsentDays { get; set; }
    public int LateDays { get; set; }
    public int LeaveDays { get; set; }
    /// <summary>Null when no attendance has been recorded for the student yet.</summary>
    public decimal? AttendancePercentage { get; set; }
    public bool IsLowAttendance => AttendancePercentage.HasValue && AttendancePercentage.Value < 75.0m;
}

public class ClassAttendanceSummaryDto
{
    public Guid ClassRoomId { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public int TotalStudents { get; set; }
    public int PresentCount { get; set; }
    public int AbsentCount { get; set; }
    public int LateCount { get; set; }
    public int LeaveCount { get; set; }
    public decimal PresentPercentage { get; set; }
    public bool IsMarked { get; set; }
    /// <summary>The lecture shown (0 = whole-day marks from before lecture-wise attendance).</summary>
    public int PeriodNumber { get; set; }
    public string? SubjectName { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public List<AttendanceRecordDto> Records { get; set; } = new();
}

/// <summary>
/// One class on one day, for the HOD's attendance overview. PresentCount is students marked Present only
/// (Late is counted separately); PresentPercentage counts Present + Late out of the students marked.
/// </summary>
public class ClassAttendanceOverviewDto
{
    public Guid ClassRoomId { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public Guid AcademicYearId { get; set; }
    public string AcademicYearName { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public int TotalStudents { get; set; }
    public int MarkedCount { get; set; }
    public int PresentCount { get; set; }
    public int AbsentCount { get; set; }
    public int LateCount { get; set; }
    public int LeaveCount { get; set; }
    public decimal PresentPercentage { get; set; }
    public bool IsMarked { get; set; }
    public string? MarkedBy { get; set; }
    /// <summary>Lectures in the class timetable for that weekday (plus any marked lecture no longer in it).</summary>
    public int LecturesScheduled { get; set; }
    public int LecturesMarked { get; set; }
    public List<LectureAttendanceDto> Lectures { get; set; } = new();
}
