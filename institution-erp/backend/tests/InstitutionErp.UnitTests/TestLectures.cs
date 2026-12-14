using InstitutionErp.Domain.Entities;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>Timetable lectures for attendance tests: attendance is marked lecture by lecture.</summary>
internal static class TestLectures
{
    public static TimetableEntry Today(ApplicationDbContext db, Guid teacherId, Guid classId, int period = 1, string subject = "Maths", DayOfWeek? day = null)
    {
        var s = new Subject { Name = subject, Code = subject.ToUpperInvariant() + period };
        var start = new TimeSpan(8 + period, 0, 0);
        var entry = new TimetableEntry
        {
            ClassRoomId = classId,
            Subject = s,
            TeacherId = teacherId,
            DayOfWeek = day ?? DateTime.UtcNow.DayOfWeek,
            PeriodNumber = period,
            StartTime = start,
            EndTime = start.Add(TimeSpan.FromMinutes(50)),
            RoomNumber = "101"
        };
        db.AddRange(s, entry);
        db.SaveChanges();
        return entry;
    }
}
