using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;
using InstitutionErp.Api.Controllers;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>
/// Attendance is marked lecture by lecture, from the teacher's own timetable: each period of the day
/// is its own attendance, and a teacher can mark only their own lectures, on the day they happen.
/// </summary>
public class LectureAttendanceTests
{
    private sealed record Setup(ApplicationDbContext Db, ClassRoom Class, Teacher Teacher, Student S1, Student S2);

    private static Setup NewSetup()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var cls = new ClassRoom { Name = "SY", Section = "A", AcademicYear = year };
        var teacher = new Teacher
        {
            User = new User { Email = "asha@example.com", FirstName = "Asha", LastName = "Rao", PasswordHash = "x", IsActive = true },
            EmployeeCode = "T1",
            Status = TeacherStatus.Active
        };
        db.AddRange(year, cls, teacher);
        db.SaveChanges();
        return new Setup(db, cls, teacher, AddStudent(db, cls, "1", "Riya"), AddStudent(db, cls, "2", "Kabir"));
    }

    private static Student AddStudent(ApplicationDbContext db, ClassRoom cls, string roll, string name)
    {
        var s = new Student
        {
            User = new User { Email = $"{name.ToLower()}@example.com", FirstName = name, LastName = "S", PasswordHash = "x", IsActive = true },
            ClassRoomId = cls.Id,
            RollNumber = roll,
            StudentRegistrationNumber = "REG" + roll,
            Status = StudentStatus.Active
        };
        db.Students.Add(s);
        db.SaveChanges();
        return s;
    }

    private static AttendanceController Ctl(ApplicationDbContext db, Teacher t, INotificationSender? sender = null)
    {
        var user = new Mock<ICurrentUserService>();
        user.Setup(c => c.IsInRole(It.IsAny<string>())).Returns<string>(r => r == "Teacher");
        user.Setup(c => c.UserId).Returns(t.UserId);
        user.Setup(c => c.Email).Returns("asha@example.com");
        return new AttendanceController(db, sender ?? new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, user.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static BulkMarkAttendanceRequest Mark(Setup x, Guid? lectureId, AttendanceStatus s1, AttendanceStatus s2) =>
        new(x.Class.Id, DateTime.UtcNow, new List<MarkAttendanceItem>
        {
            new(x.S1.Id, s1, null),
            new(x.S2.Id, s2, null)
        }, lectureId);

    [Fact]
    public async Task MarkingWithoutALecture_IsRefused()
    {
        var x = NewSetup();
        var result = await Ctl(x.Db, x.Teacher).MarkAttendance(Mark(x, null, AttendanceStatus.Present, AttendanceStatus.Present));

        result.Should().BeOfType<BadRequestObjectResult>();
        (await x.Db.Attendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ALectureOnAnotherWeekday_CannotBeMarkedToday()
    {
        var x = NewSetup();
        var otherDay = (DayOfWeek)(((int)DateTime.UtcNow.DayOfWeek + 1) % 7);
        var lecture = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, day: otherDay);

        var result = await Ctl(x.Db, x.Teacher).MarkAttendance(Mark(x, lecture.Id, AttendanceStatus.Present, AttendanceStatus.Present));

        result.Should().BeOfType<BadRequestObjectResult>();
        (await x.Db.Attendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EachLecture_IsItsOwnAttendance_AndMarkingOneLeavesTheOtherAlone()
    {
        var x = NewSetup();
        var maths = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 1, "Maths");
        var physics = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 2, "Physics");
        var ctl = Ctl(x.Db, x.Teacher);

        (await ctl.MarkAttendance(Mark(x, maths.Id, AttendanceStatus.Present, AttendanceStatus.Absent))).Should().BeOfType<OkObjectResult>();
        (await ctl.MarkAttendance(Mark(x, physics.Id, AttendanceStatus.Absent, AttendanceStatus.Present))).Should().BeOfType<OkObjectResult>();
        // Re-marking lecture 1 updates it; it never adds rows or touches lecture 2.
        (await ctl.MarkAttendance(Mark(x, maths.Id, AttendanceStatus.Late, AttendanceStatus.Absent))).Should().BeOfType<OkObjectResult>();

        (await x.Db.Attendances.CountAsync()).Should().Be(4, "two students, two lectures");

        var first = (ClassAttendanceSummaryDto)((OkObjectResult)(await ctl.GetClassAttendance(x.Class.Id, DateTime.UtcNow, maths.Id)).Result!).Value!;
        first.PeriodNumber.Should().Be(1);
        first.SubjectName.Should().Be("Maths");
        first.Records.Single(r => r.StudentId == x.S1.Id).Status.Should().Be(AttendanceStatus.Late);

        var second = (ClassAttendanceSummaryDto)((OkObjectResult)(await ctl.GetClassAttendance(x.Class.Id, DateTime.UtcNow, physics.Id)).Result!).Value!;
        second.SubjectName.Should().Be("Physics");
        second.Records.Single(r => r.StudentId == x.S1.Id).Status.Should().Be(AttendanceStatus.Absent);
        second.Records.Single(r => r.StudentId == x.S2.Id).Status.Should().Be(AttendanceStatus.Present);
    }

    [Fact]
    public async Task MyLectures_ListsTodaysTimetable_InOrder_WithWhatIsMarked()
    {
        var x = NewSetup();
        var physics = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 2, "Physics");
        var maths = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 1, "Maths");
        var otherDay = (DayOfWeek)(((int)DateTime.UtcNow.DayOfWeek + 1) % 7);
        TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 3, "Biology", otherDay);
        var ctl = Ctl(x.Db, x.Teacher);
        await ctl.MarkAttendance(Mark(x, maths.Id, AttendanceStatus.Present, AttendanceStatus.Present));

        var lectures = (List<TeacherLectureDto>)((OkObjectResult)(await ctl.GetMyLectures(DateTime.UtcNow)).Result!).Value!;

        lectures.Select(l => (l.PeriodNumber, l.SubjectName, l.IsMarked)).Should().Equal((1, "Maths", true), (2, "Physics", false));
        lectures[0].TimetableEntryId.Should().Be(maths.Id);
        lectures[0].MarkedCount.Should().Be(2);
        lectures[1].TimetableEntryId.Should().Be(physics.Id);
        lectures.Should().OnlyContain(l => l.TotalStudents == 2 && l.ClassName == x.Class.FullName);
    }

    [Fact]
    public async Task AStudentAbsentInTwoLectures_GetsTwoAppNotices_ButOnlyOneEmail()
    {
        var x = NewSetup();
        var maths = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 1, "Maths");
        var physics = TestLectures.Today(x.Db, x.Teacher.Id, x.Class.Id, 2, "Physics");
        var sender = new Mock<INotificationSender>();
        var ctl = Ctl(x.Db, x.Teacher, sender.Object);

        await ctl.MarkAttendance(Mark(x, maths.Id, AttendanceStatus.Absent, AttendanceStatus.Present));
        await ctl.MarkAttendance(Mark(x, physics.Id, AttendanceStatus.Absent, AttendanceStatus.Present));

        sender.Verify(s => s.SendNotificationAsync(x.S1.UserId, It.IsAny<string>(), It.Is<string>(m => m.Contains("Maths")),
            It.IsAny<NotificationChannelType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        sender.Verify(s => s.SendNotificationAsync(x.S1.UserId, It.IsAny<string>(), It.Is<string>(m => m.Contains("Physics")),
            It.IsAny<NotificationChannelType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        sender.Verify(s => s.QueueOutboxAsync(NotificationChannelType.Email, "riya@example.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
