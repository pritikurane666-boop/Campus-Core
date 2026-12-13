using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;
using InstitutionErp.Api.Controllers;
using InstitutionErp.Api.Services;
using InstitutionErp.Application.Common.Configuration;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.Common.Models;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Auth;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>Fourth round of tester findings: stricter exam/timetable/student input, readable audit and notice data, same-second tokens.</summary>
public class Round4Tests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed record Campus(ApplicationDbContext Db, AcademicYear Year, ClassRoom Class, Subject Maths, Subject Physics);

    private static Campus NewCampus(bool yearActive = true)
    {
        var db = NewDb();
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = yearActive };
        var cls = new ClassRoom { Name = "SY CSE", Section = "A", AcademicYear = year };
        var maths = new Subject { Name = "Mathematics", Code = "MATH" };
        var physics = new Subject { Name = "Physics", Code = "PHY" };
        db.AddRange(year, cls, maths, physics);
        db.SaveChanges();
        db.ClassSubjects.Add(new ClassSubject { ClassRoomId = cls.Id, SubjectId = maths.Id });
        db.SaveChanges();
        return new Campus(db, year, cls, maths, physics);
    }

    private static User AddUser(ApplicationDbContext db, string first, string last, params string[] roles)
    {
        var user = new User { Email = $"{first.ToLower()}{Guid.NewGuid():N}@example.com", FirstName = first, LastName = last, PasswordHash = "x", IsActive = true };
        foreach (var r in roles)
        {
            var role = db.Roles.Local.FirstOrDefault(x => x.Name == r) ?? db.Roles.FirstOrDefault(x => x.Name == r) ?? db.Roles.Add(new Role { Name = r }).Entity;
            user.UserRoles.Add(new UserRole { Role = role });
        }
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private static Mock<ICurrentUserService> Current(string role, Guid? userId = null, string? email = "someone@example.com")
    {
        var m = new Mock<ICurrentUserService>();
        m.Setup(c => c.IsInRole(It.IsAny<string>())).Returns<string>(r => r == role);
        m.Setup(c => c.UserId).Returns(userId);
        m.Setup(c => c.Email).Returns(email);
        return m;
    }

    private static ControllerContext Context(string role, Guid? userId = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Role, role) };
        if (userId.HasValue) claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
        var services = new ServiceCollection().AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions())).BuildServiceProvider();
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), RequestServices = services }
        };
    }

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);

    // ── 1. Exams ────────────────────────────────────────────────────────────

    private static ExamsController Exams(ApplicationDbContext db, Guid hodId) =>
        new(db, new Mock<IAuditLogService>().Object, Current("HOD", hodId).Object) { ControllerContext = Context("HOD", hodId) };

    private static CreateExamRequest ExamOf(Campus c, DateTime start, params AddExamSubjectRequest[] subjects) => new()
    {
        Name = "Mid term", Type = ExamType.MidTerm, ClassRoomId = c.Class.Id, StartDate = start, EndDate = start.AddDays(5), Subjects = subjects.ToList()
    };

    private static AddExamSubjectRequest Sub(Subject s, DateTime date) => new() { SubjectId = s.Id, MaxMarks = 100, PassMarks = 35, ExamDate = date };

    [Fact]
    public async Task CreateExam_RefusesUnknownUnlinkedAndDuplicateSubjects()
    {
        var c = NewCampus();
        var hod = AddUser(c.Db, "Hari", "Om", "HOD");
        var start = DateTime.UtcNow.Date.AddDays(10);
        var ctl = Exams(c.Db, hod.Id);

        var unknown = await ctl.Create(ExamOf(c, start, new AddExamSubjectRequest { SubjectId = Guid.NewGuid(), MaxMarks = 100, PassMarks = 35, ExamDate = start }));
        var unlinked = await ctl.Create(ExamOf(c, start, Sub(c.Physics, start)));
        var twice = await ctl.Create(ExamOf(c, start, Sub(c.Maths, start), Sub(c.Maths, start.AddDays(1))));
        var ok = await ctl.Create(ExamOf(c, start, Sub(c.Maths, start)));

        unknown.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(unknown.Result!).Should().Contain("not found");
        Message(unlinked.Result!).Should().Contain("not taught in this class");
        Message(twice.Result!).Should().Contain("more than once");
        ok.Result.Should().BeOfType<CreatedAtActionResult>();
        (await c.Db.Exams.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task UpdateExam_AppliesSubjectChanges_AndRefusesDatesThatLeaveASubjectOutside()
    {
        var c = NewCampus();
        c.Db.ClassSubjects.Add(new ClassSubject { ClassRoomId = c.Class.Id, SubjectId = c.Physics.Id });
        c.Db.SaveChanges();
        var hod = AddUser(c.Db, "Hari", "Om", "HOD");
        var start = DateTime.UtcNow.Date.AddDays(10);
        var ctl = Exams(c.Db, hod.Id);
        var created = (ExamDto)((CreatedAtActionResult)(await ctl.Create(ExamOf(c, start, Sub(c.Maths, start), Sub(c.Physics, start.AddDays(4))))).Result!).Value!;

        // Dropping the last day while Physics sits on it is refused.
        var shrink = ExamOf(c, start, Sub(c.Maths, start), Sub(c.Physics, start.AddDays(4)));
        shrink.EndDate = start.AddDays(2);
        var refused = await ctl.Update(created.Id, shrink);

        // Moving Physics and changing Maths' marks is applied.
        var change = ExamOf(c, start, new AddExamSubjectRequest { SubjectId = c.Maths.Id, MaxMarks = 50, PassMarks = 20, ExamDate = start }, Sub(c.Physics, start.AddDays(1)));
        var applied = (ExamDto)((OkObjectResult)(await ctl.Update(created.Id, change)).Result!).Value!;

        // Dropping Physics removes it.
        var dropped = (ExamDto)((OkObjectResult)(await ctl.Update(created.Id, ExamOf(c, start, Sub(c.Maths, start)))).Result!).Value!;

        refused.Result.Should().BeOfType<BadRequestObjectResult>();
        applied.Subjects.Single(s => s.SubjectId == c.Maths.Id).MaxMarks.Should().Be(50);
        applied.Subjects.Single(s => s.SubjectId == c.Physics.Id).ExamDate.Date.Should().Be(start.AddDays(1));
        dropped.Subjects.Should().ContainSingle().Which.SubjectId.Should().Be(c.Maths.Id);
    }

    // ── 2. Input limits ─────────────────────────────────────────────────────

    [Fact]
    public async Task Timetable_PeriodNumberMustBeInRange()
    {
        var c = NewCampus();
        var hod = AddUser(c.Db, "Hari", "Om", "HOD");
        var ctl = new TimetableController(c.Db, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object) { ControllerContext = Context("HOD", hod.Id) };

        foreach (var p in new[] { 0, -1, 13, 99 })
        {
            var result = await ctl.Create(new CreateTimetableEntryRequest(c.Class.Id, c.Maths.Id, Guid.NewGuid(), DayOfWeek.Monday, p, "10:15", "11:15", "1"));
            Message(result.Result!).Should().Contain("Period number must be between 1 and 12");
        }
    }

    private static StudentsController Students(ApplicationDbContext db, Guid hodId)
    {
        var seq = new Mock<ISequenceGenerator>();
        seq.Setup(x => x.NextStudentRegistrationNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => "REG-" + Guid.NewGuid().ToString("N")[..6]);
        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.HashPassword(It.IsAny<string>())).Returns("hash");
        return new StudentsController(db, hasher.Object, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object,
            Current("HOD", hodId).Object, seq.Object) { ControllerContext = Context("HOD", hodId) };
    }

    private static CreateStudentRequest NewStudent(Guid classId, DateTime dob, string email = "ravi@example.com") =>
        new("Ravi", "Kale", email, null, null, "1", dob, Gender.Male, "B+", "Pune", classId, DateTime.UtcNow, null, null, null, null);

    [Fact]
    public async Task NewStudent_NeedsAnActiveYearClass_AndASensibleBirthDate()
    {
        var closed = NewCampus(yearActive: false);
        var open = NewCampus();
        var hodClosed = AddUser(closed.Db, "Hari", "Om", "HOD");
        var hodOpen = AddUser(open.Db, "Hari", "Om", "HOD");

        var inClosedYear = await Students(closed.Db, hodClosed.Id).Create(NewStudent(closed.Class.Id, new DateTime(2008, 1, 1)));
        var tooOld = await Students(open.Db, hodOpen.Id).Create(NewStudent(open.Class.Id, new DateTime(1900, 1, 1)));

        Message(inClosedYear.Result!).Should().Contain("not active");
        Message(tooOld.Result!).Should().Contain("1950");
    }

    [Fact]
    public async Task AttendanceOverview_RefusesAnUnknownAcademicYear()
    {
        var c = NewCampus();
        var ctl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("HOD").Object)
        { ControllerContext = Context("HOD") };

        var result = await ctl.GetOverview(null, Guid.NewGuid());

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    // ── 3. Audit log ────────────────────────────────────────────────────────

    [Fact]
    public async Task AuditLog_NamesTheActorAndTheRecord_EvenForSignInEvents()
    {
        var c = NewCampus();
        var hod = AddUser(c.Db, "Hari", "Om", "HOD");
        var student = AddUser(c.Db, "Asha", "Patil", "Student");
        c.Db.AuditLogs.AddRange(
            new AuditLog { UserId = hod.Id, UserEmail = hod.Email, Action = "UpdateClass", EntityName = "ClassRoom", EntityId = c.Class.Id.ToString() },
            new AuditLog { UserEmail = "Anonymous", Action = "Login", EntityName = "User", EntityId = student.Id.ToString() },
            new AuditLog { UserEmail = hod.Email, Action = "UpdateUserStatus", EntityName = "User", EntityId = student.Id.ToString() });
        c.Db.SaveChanges();

        var page = (PagedResult<AuditLogDto>)((OkObjectResult)(await new AuditLogsController(c.Db).GetAuditLogs(1, 50)).Result!).Value!;

        var classRow = page.Items.Single(l => l.Action == "UpdateClass");
        classRow.ActorName.Should().Be("Hari Om");
        classRow.RecordLabel.Should().Be(c.Class.FullName);
        var login = page.Items.Single(l => l.Action == "Login");
        login.ActorName.Should().Be("Asha Patil");
        login.UserEmail.Should().Be(student.Email);
        var status = page.Items.Single(l => l.Action == "UpdateUserStatus");
        status.ActorName.Should().Be("Hari Om");
        status.RecordLabel.Should().Be("Asha Patil");
    }

    // ── 4. Notices and attendance marker names ──────────────────────────────

    [Fact]
    public async Task Notices_CarryThePostersFullName()
    {
        var c = NewCampus();
        var teacher = AddUser(c.Db, "Ravi", "Joshi", "Teacher");
        c.Db.Notices.Add(new Notice { Title = "Holiday", Content = "x", Audience = NoticeAudience.All, PostedBy = teacher.Email });
        c.Db.SaveChanges();

        var notices = (List<NoticeDto>)((OkObjectResult)(await new NoticesController(c.Db, new Mock<IAuditLogService>().Object, Current("Teacher", teacher.Id, teacher.Email).Object).GetNotices()).Result!).Value!;

        notices.Single().PostedByName.Should().Be("Ravi Joshi");
        notices.Single().PostedBy.Should().Be(teacher.Email);
    }

    // ── 5. Same-second tokens ───────────────────────────────────────────────

    [Fact]
    public async Task ATokenIssuedEarlierInTheSameSecondAsTheRevoke_DoesNotSurvive()
    {
        var db = NewDb();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var user = AddUser(db, "Hari", "Om", "HOD");
        await UserAccess.RevokeIssuedTokensAsync(db, user.Id);
        await db.SaveChangesAsync();
        var stamp = DateTime.Parse((await db.AppSettings.SingleAsync(s => s.Key == UserAccess.StampKey(user.Id))).Value,
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        var stampMs = new DateTimeOffset(stamp).ToUnixTimeMilliseconds();

        ClaimsPrincipal Token(long issuedMs) => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Role, "HOD"),
            new Claim("iat", (issuedMs / 1000).ToString()), new Claim("iat_ms", issuedMs.ToString())
        }, "test"));

        (await UserAccess.ValidateAsync(Token(stampMs - 5), db, cache)).Should().Be(UserAccess.StaleTokenMessage);
        (await UserAccess.ValidateAsync(Token(stampMs + 5), db, cache)).Should().BeNull();
    }

    [Fact]
    public void RealAccessTokens_CarryTheMillisecondIssueTime()
    {
        var options = new JwtOptions { Secret = "Round4TestSecretKeyThatIsLongEnough_123456!", Issuer = "i", Audience = "a", ExpiryMinutes = 5 };
        var token = new JwtTokenService(Options.Create(options)).GenerateAccessToken(new User { Email = "x@y.z", FirstName = "X" }, new[] { "HOD" });

        var result = new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "i", ValidAudience = "a", IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Secret))
        }).GetAwaiter().GetResult();

        long.TryParse(result.ClaimsIdentity.FindFirst("iat_ms")?.Value, out var ms).Should().BeTrue();
        ms.Should().BeCloseTo(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 5000);
    }

    // ── 6. Attendance dashboard ─────────────────────────────────────────────

    [Fact]
    public async Task LowAttendanceList_SkipsStudentsWithNoRecordedDays()
    {
        var c = NewCampus();
        var hod = AddUser(c.Db, "Hari", "Om", "HOD");
        var user = AddUser(c.Db, "Asha", "Patil", "Student");
        var s = new Student { UserId = user.Id, ClassRoomId = c.Class.Id, RollNumber = "1", StudentRegistrationNumber = "R1", Status = StudentStatus.Active, DateOfBirth = new DateTime(2008, 1, 1) };
        c.Db.Students.Add(s);
        c.Db.SaveChanges();
        var ctl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object)
        { ControllerContext = Context("HOD", hod.Id) };

        var none = (List<StudentAttendanceSummaryDto>)((OkObjectResult)(await ctl.GetLowAttendanceStudents(null)).Result!).Value!;
        c.Db.Attendances.Add(new Attendance { StudentId = s.Id, ClassRoomId = c.Class.Id, Date = DateTime.UtcNow.Date, Status = AttendanceStatus.Absent });
        c.Db.SaveChanges();
        var one = (List<StudentAttendanceSummaryDto>)((OkObjectResult)(await ctl.GetLowAttendanceStudents(null)).Result!).Value!;

        none.Should().BeEmpty();
        one.Should().ContainSingle();
    }
}
