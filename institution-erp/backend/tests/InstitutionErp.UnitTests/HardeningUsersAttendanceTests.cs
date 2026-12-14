using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using InstitutionErp.Api.Controllers;
using InstitutionErp.Api.Services;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>
/// Accounts lose access the moment they are deleted or deactivated, deleted emails can be reused,
/// role edits are safe, notices load, dashboards match the lists, and attendance numbers mean one thing.
/// </summary>
public class HardeningUsersAttendanceTests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static MemoryCache NewCache() => new(new MemoryCacheOptions());

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);

    private static Mock<ICurrentUserService> CurrentUser(string role, Guid? userId = null, string email = "hod@example.com")
    {
        var m = new Mock<ICurrentUserService>();
        m.Setup(c => c.IsInRole(It.IsAny<string>())).Returns<string>(r => r == role);
        m.Setup(c => c.UserId).Returns(userId);
        m.Setup(c => c.Email).Returns(email);
        return m;
    }

    /// <summary>An HttpContext whose services hold the cache, signed in with the given email.</summary>
    private static HttpContext Http(IMemoryCache cache, string email = "hod@example.com") => new DefaultHttpContext
    {
        RequestServices = new ServiceCollection().AddSingleton(cache).BuildServiceProvider(),
        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Email, email) }, "test"))
    };

    private static Role RoleNamed(ApplicationDbContext db, string name) =>
        db.Roles.Local.FirstOrDefault(r => r.Name == name)
        ?? db.Roles.FirstOrDefault(r => r.Name == name)
        ?? db.Roles.Add(new Role { Name = name }).Entity;

    private static User AddUser(ApplicationDbContext db, params string[] roles)
    {
        var user = new User { Email = $"u{Guid.NewGuid():N}@example.com", FirstName = "Asha", LastName = "Patil", PasswordHash = "x", IsActive = true };
        foreach (var r in roles) user.UserRoles.Add(new UserRole { Role = RoleNamed(db, r) });
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private static Teacher AddTeacher(ApplicationDbContext db, string code, ClassRoom? allocatedTo = null, TeacherStatus status = TeacherStatus.Active)
    {
        var user = new User { Email = $"t{Guid.NewGuid():N}@example.com", FirstName = "Ravi", LastName = code, PasswordHash = "x", IsActive = true };
        user.UserRoles.Add(new UserRole { Role = RoleNamed(db, "Teacher") });
        var t = new Teacher { User = user, EmployeeCode = code, Specialization = "Maths", Status = status };
        db.Teachers.Add(t);
        if (allocatedTo != null)
        {
            var subject = new Subject { Name = "Maths " + code, Code = "M" + code };
            db.Add(subject);
            db.TeacherAllocations.Add(new TeacherAllocation { Teacher = t, ClassRoomId = allocatedTo.Id, Subject = subject });
        }
        db.SaveChanges();
        return t;
    }

    private static ClassRoom AddClass(ApplicationDbContext db, string name = "SY CSE", string section = "A")
    {
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var cls = new ClassRoom { Name = name, Section = section, AcademicYear = year };
        db.AddRange(year, cls);
        db.SaveChanges();
        return cls;
    }

    private static Student AddStudent(ApplicationDbContext db, ClassRoom cls, string roll, StudentStatus status = StudentStatus.Active)
    {
        var user = new User { Email = $"s{Guid.NewGuid():N}@example.com", FirstName = "Asha", LastName = roll, PasswordHash = "x", IsActive = true };
        var s = new Student { User = user, ClassRoomId = cls.Id, RollNumber = roll, StudentRegistrationNumber = "2026-" + roll, Status = status };
        db.Students.Add(s);
        db.SaveChanges();
        return s;
    }

    private static UsersController Users(ApplicationDbContext db, Guid me, IMemoryCache cache, IAuditLogService? audit = null)
    {
        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.HashPassword(It.IsAny<string>())).Returns("hashed");
        return new(db, hasher.Object, new Mock<INotificationSender>().Object,
            audit ?? new Mock<IAuditLogService>().Object, CurrentUser("HOD", me).Object, cache);
    }

    private static ClaimsPrincipal Principal(Guid userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "jwt"));
    }

    // ── Startup guard ───────────────────────────────────────────────────────

    [Fact]
    public void InMemoryDatabase_IsRefusedInProduction_ButAllowedElsewhere()
    {
        var prod = () => DatabaseProviderGuard.EnsureAllowed("InMemory", "Production");
        prod.Should().Throw<InvalidOperationException>().WithMessage("*InMemory*Production*");

        DatabaseProviderGuard.EnsureAllowed("inmemory", "Development");
        DatabaseProviderGuard.EnsureAllowed("Postgres", "Production");
        DatabaseProviderGuard.EnsureAllowed(null, "Production");
    }

    // ── Deactivating accounts ───────────────────────────────────────────────

    [Fact]
    public async Task Deactivating_RefusesYourselfAndTheLastActiveHod_ButAllowsOthers()
    {
        var db = NewDb();
        var cache = NewCache();
        var me = AddUser(db, "HOD");
        var other = AddUser(db, "HOD");

        var self = await Users(db, me.Id, cache).UpdateStatus(me.Id, new UpdateUserStatusRequest(false));
        self.Should().BeOfType<BadRequestObjectResult>();
        Message(self).Should().Contain("your own account");

        (await Users(db, me.Id, cache).UpdateStatus(other.Id, new UpdateUserStatusRequest(false))).Should().BeOfType<OkObjectResult>();

        // "me" is now the only active HOD: nobody may switch it off.
        var last = await Users(db, other.Id, cache).UpdateStatus(me.Id, new UpdateUserStatusRequest(false));
        last.Should().BeOfType<BadRequestObjectResult>();
        Message(last).Should().Contain("last active HOD");
        (await db.Users.SingleAsync(u => u.Id == me.Id)).IsActive.Should().BeTrue();

        // Re-activating is always allowed.
        (await Users(db, me.Id, cache).UpdateStatus(other.Id, new UpdateUserStatusRequest(true))).Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Deactivating_RevokesSessions_AndTheNextRequestIsRefused_EvenWithAWarmCache()
    {
        var db = NewDb();
        var cache = NewCache();
        var hod = AddUser(db, "HOD");
        var teacher = AddUser(db, "Teacher");
        db.RefreshTokens.Add(new RefreshToken { UserId = teacher.Id, TokenHash = "h", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        await db.SaveChangesAsync();

        (await UserAccess.ValidateAsync(Principal(teacher.Id, "Teacher"), db, cache)).Should().BeNull("an active account passes (and is now cached)");

        await Users(db, hod.Id, cache).UpdateStatus(teacher.Id, new UpdateUserStatusRequest(false));

        (await UserAccess.ValidateAsync(Principal(teacher.Id, "Teacher"), db, cache)).Should().Be(UserAccess.RejectedMessage);
        (await db.RefreshTokens.SingleAsync()).IsRevoked.Should().BeTrue();
    }

    [Fact]
    public async Task AccessCheck_RefusesDeletedAndUnknownAccounts_AndRolesTheAccountNoLongerHas()
    {
        var db = NewDb();
        var cache = NewCache();
        var hod = AddUser(db, "HOD");
        var other = AddUser(db, "HOD", "Teacher");
        var gone = AddUser(db, "Teacher");

        (await UserAccess.ValidateAsync(Principal(other.Id, "HOD", "Teacher"), db, cache)).Should().BeNull();
        (await UserAccess.ValidateAsync(Principal(Guid.NewGuid(), "HOD"), db, cache)).Should().Be(UserAccess.RejectedMessage);

        await Users(db, hod.Id, cache).DeleteUser(gone.Id);
        (await UserAccess.ValidateAsync(Principal(gone.Id, "Teacher"), db, cache)).Should().Be(UserAccess.RejectedMessage);

        // Roles change: an old token still claiming HOD is refused straight away.
        await Users(db, hod.Id, cache).UpdateRoles(other.Id, new UpdateUserRolesRequest(new List<string> { "Teacher" }));
        (await UserAccess.ValidateAsync(Principal(other.Id, "HOD", "Teacher"), db, cache)).Should().Contain("roles have changed");
        // A token from before the change is refused even if it only claims roles still held; signing in again works.
        (await UserAccess.ValidateAsync(Principal(other.Id, "Teacher"), db, cache)).Should().Be(UserAccess.StaleTokenMessage);
        var fresh = Principal(other.Id, "Teacher");
        ((ClaimsIdentity)fresh.Identity!).AddClaim(new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()));
        (await UserAccess.ValidateAsync(fresh, db, cache)).Should().BeNull();
    }

    // ── Deleting frees the email ────────────────────────────────────────────

    [Fact]
    public async Task DeletingAUser_FreesTheEmail_KeepsItInTheAuditLog_AndTheSamePersonCanBeAddedAgain()
    {
        var db = NewDb();
        var cache = NewCache();
        RoleNamed(db, "Teacher");
        var hod = AddUser(db, "HOD");
        var staff = AddUser(db, "Teacher");
        var email = staff.Email;
        object? auditOld = null;
        var audit = new Mock<IAuditLogService>();
        audit.Setup(a => a.LogAsync("DeleteUser", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<object?>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string?, object?, object?, CancellationToken>((_, _, _, old, _, _) => auditOld = old)
            .Returns(Task.CompletedTask);

        var deleted = await Users(db, hod.Id, cache, audit.Object).DeleteUser(staff.Id);

        deleted.Should().BeOfType<OkObjectResult>();
        Message(deleted).Should().Contain(email);
        var row = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == staff.Id);
        row.Email.Should().Be(DeletedAccount.EmailFor(staff.Id));
        JsonSerializer.Serialize(auditOld).Should().Contain(email);

        var again = await Users(db, hod.Id, cache).CreateUser(new CreateUserRequest(email, "Password123!", "Asha", "Patil", null, new List<string> { "Teacher" }));
        again.Result.Should().BeOfType<CreatedAtActionResult>();
        (await db.Users.CountAsync(u => u.Email == email)).Should().Be(1);
    }

    [Fact]
    public async Task CreatingAUser_ReleasesAnEmailStillHeldByAnAccountDeletedBeforeThisFix()
    {
        var db = NewDb();
        RoleNamed(db, "Teacher");
        var hod = AddUser(db, "HOD");
        var legacy = AddUser(db, "Teacher");
        legacy.IsDeleted = true; // deleted the old way: email left in place
        await db.SaveChangesAsync();

        var result = await Users(db, hod.Id, NewCache()).CreateUser(
            new CreateUserRequest(legacy.Email.ToUpper(), "Password123!", "Asha", "Patil", null, new List<string> { "Teacher" }));

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == legacy.Id)).Email.Should().Be(DeletedAccount.EmailFor(legacy.Id));
    }

    [Fact]
    public async Task DeletingATeacher_FreesTheEmail_RevokesSessions_AndRefusesYourself()
    {
        var db = NewDb();
        var cache = NewCache();
        var hod = AddUser(db, "HOD");
        var teacher = AddTeacher(db, "TCH-001");
        var email = teacher.User.Email;
        db.RefreshTokens.Add(new RefreshToken { UserId = teacher.UserId, TokenHash = "h", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        await db.SaveChangesAsync();
        TeachersController Ctl(Guid me) => new(db, new Mock<IPasswordHasher>().Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser("HOD", me).Object, new Mock<ISequenceGenerator>().Object)
        { ControllerContext = new ControllerContext { HttpContext = Http(cache) } };

        var self = await Ctl(teacher.UserId).DeleteTeacher(teacher.Id);
        self.Should().BeOfType<BadRequestObjectResult>();

        (await Ctl(hod.Id).DeleteTeacher(teacher.Id)).Should().BeOfType<OkObjectResult>();

        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == teacher.UserId);
        user.Email.Should().Be(DeletedAccount.EmailFor(user.Id)).And.NotBe(email);
        (await db.RefreshTokens.SingleAsync()).IsRevoked.Should().BeTrue();
        (await UserAccess.ValidateAsync(Principal(teacher.UserId, "Teacher"), db, cache)).Should().Be(UserAccess.RejectedMessage);
    }

    // ── Role edits ──────────────────────────────────────────────────────────

    [Fact]
    public async Task UpdatingRoles_DedupesNamesIgnoringCase()
    {
        var db = NewDb();
        RoleNamed(db, "Teacher");
        var hod = AddUser(db, "HOD");
        var other = AddUser(db, "Teacher");

        var result = await Users(db, hod.Id, NewCache()).UpdateRoles(other.Id,
            new UpdateUserRolesRequest(new List<string> { "hod", "HOD", "Teacher", "teacher" }));

        result.Should().BeOfType<OkObjectResult>();
        var roles = await db.UserRoles.Where(ur => ur.UserId == other.Id).Select(ur => ur.Role.Name).ToListAsync();
        roles.Should().BeEquivalentTo(new[] { "HOD", "Teacher" });
    }

    [Fact]
    public async Task RemovingTheTeacherRole_IsRefusedWhileTheyStillHaveATeacherProfile()
    {
        var db = NewDb();
        var hod = AddUser(db, "HOD");
        var teacher = AddTeacher(db, "TCH-001");

        var result = await Users(db, hod.Id, NewCache()).UpdateRoles(teacher.UserId, new UpdateUserRolesRequest(new List<string> { "HOD" }));

        result.Should().BeOfType<BadRequestObjectResult>();
        Message(result).Should().Contain("Teachers page");
        (await db.UserRoles.CountAsync(ur => ur.UserId == teacher.UserId)).Should().Be(1);

        // Adding HOD while keeping Teacher is fine.
        (await Users(db, hod.Id, NewCache()).UpdateRoles(teacher.UserId, new UpdateUserRolesRequest(new List<string> { "Teacher", "HOD" })))
            .Should().BeOfType<OkObjectResult>();
    }

    // ── Notices ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Notices_LoadWithAndWithoutATargetClass()
    {
        var db = NewDb();
        var cls = AddClass(db, "TY CSE", "B");
        var noSection = AddClass(db, "FY IT", "");
        db.Notices.AddRange(
            new Notice { Title = "Holiday", Content = "x", Audience = NoticeAudience.All },
            new Notice { Title = "Lab", Content = "x", Audience = NoticeAudience.SpecificClass, TargetClassRoomId = cls.Id },
            new Notice { Title = "Quiz", Content = "x", Audience = NoticeAudience.SpecificClass, TargetClassRoomId = noSection.Id });
        await db.SaveChangesAsync();

        var result = await new NoticesController(db, new Mock<IAuditLogService>().Object, CurrentUser("HOD").Object).GetNotices();

        var notices = (List<NoticeDto>)((OkObjectResult)result.Result!).Value!;
        notices.Should().HaveCount(3);
        notices.Single(n => n.Title == "Holiday").TargetClassName.Should().BeNull();
        notices.Single(n => n.Title == "Lab").TargetClassName.Should().Be("TY CSE - B");
        notices.Single(n => n.Title == "Quiz").TargetClassName.Should().Be("FY IT");
    }

    // ── Dashboards ──────────────────────────────────────────────────────────

    private static async Task<AdminDashboardDto> AdminDashboard(ApplicationDbContext db, IMemoryCache cache) =>
        (AdminDashboardDto)((OkObjectResult)(await new DashboardController(db, CurrentUser("HOD").Object, cache).GetAdminDashboard()).Result!).Value!;

    [Fact]
    public async Task DashboardTotals_EqualTheLengthOfTheDefaultLists()
    {
        var db = NewDb();
        var cls = AddClass(db);
        AddTeacher(db, "TCH-001");
        AddTeacher(db, "TCH-002", status: TeacherStatus.OnLeave);
        var disabled = AddTeacher(db, "TCH-003");
        disabled.User.IsActive = false;
        var removed = AddTeacher(db, "TCH-004");
        db.Teachers.Remove(removed);
        AddStudent(db, cls, "1");
        AddStudent(db, cls, "2", StudentStatus.Inactive);
        var loginOff = AddStudent(db, cls, "3");
        loginOff.User.IsActive = false;
        var deleted = AddStudent(db, cls, "4");
        deleted.IsDeleted = true;
        await db.SaveChangesAsync();

        var teachersCtl = new TeachersController(db, new Mock<IPasswordHasher>().Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser("HOD").Object, new Mock<ISequenceGenerator>().Object)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var teacherList = (List<TeacherDto>)((OkObjectResult)(await teachersCtl.GetTeachers()).Result!).Value!;
        var studentsCtl = new StudentsController(db, new Mock<IPasswordHasher>().Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser("HOD").Object, new Mock<ISequenceGenerator>().Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "HOD") }, "t")) }
            }
        };
        var studentPage = (InstitutionErp.Application.Common.Models.PagedResult<StudentDto>)((OkObjectResult)(await studentsCtl.GetStudents(pageSize: 100)).Result!).Value!;

        var dto = await AdminDashboard(db, NewCache());

        dto.TotalTeachers.Should().Be(teacherList.Count).And.Be(3);
        dto.TotalStudents.Should().Be(studentPage.TotalCount).And.Be(3);
    }

    [Fact]
    public async Task TodaysAttendancePercentage_IgnoresDeletedAndInactiveStudents()
    {
        var db = NewDb();
        var cls = AddClass(db);
        var present = AddStudent(db, cls, "1");
        var deleted = AddStudent(db, cls, "2");
        var inactive = AddStudent(db, cls, "3", StudentStatus.Inactive);
        var loginOff = AddStudent(db, cls, "4");
        var today = DateTime.UtcNow.Date;
        foreach (var s in new[] { present, deleted, inactive, loginOff })
        {
            db.Attendances.Add(new Attendance { StudentId = s.Id, ClassRoomId = cls.Id, Date = today, Status = s == present ? AttendanceStatus.Present : AttendanceStatus.Absent });
        }
        deleted.IsDeleted = true;
        loginOff.User.IsActive = false;
        await db.SaveChangesAsync();

        var dto = await AdminDashboard(db, NewCache());

        dto.TodayAttendancePercentage.Should().Be(100m, "only the one enrolled, active student is counted");
        dto.LowAttendanceStudents.Should().BeEmpty();
    }

    [Fact]
    public async Task MarkingStudentAttendance_RefreshesTheCachedDashboard()
    {
        var db = NewDb();
        var cache = NewCache();
        var cls = AddClass(db);
        var s1 = AddStudent(db, cls, "1");
        var teacher = AddTeacher(db, "T1", cls);
        var lecture = TestLectures.Today(db, teacher.Id, cls.Id);
        (await AdminDashboard(db, cache)).TodayAttendancePercentage.Should().Be(0);

        var ctl = new AttendanceController(db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object,
            CurrentUser("Teacher", teacher.UserId, teacher.User.Email).Object)
        { ControllerContext = new ControllerContext { HttpContext = Http(cache, teacher.User.Email) } };
        (await ctl.MarkAttendance(new BulkMarkAttendanceRequest(cls.Id, DateTime.UtcNow,
            new List<MarkAttendanceItem> { new(s1.Id, AttendanceStatus.Present, null) }, lecture.Id))).Should().BeOfType<OkObjectResult>();

        (await AdminDashboard(db, cache)).TodayAttendancePercentage.Should().Be(100m, "the cache was cleared, not served stale");
    }

    // ── Attendance numbers ──────────────────────────────────────────────────

    [Fact]
    public async Task ClassSheetAndOverview_CountPresentAndLateTheSameWay()
    {
        var db = NewDb();
        var cls = AddClass(db);
        var students = Enumerable.Range(1, 5).Select(i => AddStudent(db, cls, i.ToString())).ToList();
        var statuses = new[] { AttendanceStatus.Present, AttendanceStatus.Present, AttendanceStatus.Late, AttendanceStatus.Absent };
        for (var i = 0; i < statuses.Length; i++) // the fifth student is not marked
        {
            db.Attendances.Add(new Attendance { StudentId = students[i].Id, ClassRoomId = cls.Id, Date = DateTime.UtcNow.Date, Status = statuses[i] });
        }
        await db.SaveChangesAsync();
        var ctl = new AttendanceController(db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, CurrentUser("HOD").Object);

        var sheet = (ClassAttendanceSummaryDto)((OkObjectResult)(await ctl.GetClassAttendance(cls.Id, DateTime.UtcNow)).Result!).Value!;
        var row = ((List<ClassAttendanceOverviewDto>)((OkObjectResult)(await ctl.GetOverview(DateTime.UtcNow)).Result!).Value!).Single();

        (sheet.PresentCount, sheet.LateCount, sheet.AbsentCount).Should().Be((2, 1, 1), "Present only; Late is its own number");
        (row.PresentCount, row.LateCount, row.AbsentCount).Should().Be((2, 1, 1));
        sheet.PresentPercentage.Should().Be(75.0m, "present + late out of the four marked").And.Be(row.PresentPercentage);
    }

    // ── Teacher attendance ──────────────────────────────────────────────────

    private static TeacherAttendanceController TeacherAttendance(ApplicationDbContext db, IMemoryCache cache) =>
        new(db, new Mock<IAuditLogService>().Object) { ControllerContext = new ControllerContext { HttpContext = Http(cache, "hod@college.edu") } };

    [Fact]
    public async Task TeacherAttendance_RefusesFutureDatesAndUnknownOrDeletedTeachers()
    {
        var db = NewDb();
        var cache = NewCache();
        var teacher = AddTeacher(db, "T1");
        var removed = AddTeacher(db, "T2");
        db.Teachers.Remove(removed);
        await db.SaveChangesAsync();
        var ctl = TeacherAttendance(db, cache);

        var future = await ctl.Mark(new MarkTeacherAttendanceRequest(teacher.Id, DateTime.UtcNow.AddDays(1), AttendanceStatus.Present, null));
        future.Should().BeOfType<BadRequestObjectResult>();
        Message(future).Should().Contain("future date");

        var unknown = await ctl.Mark(new MarkTeacherAttendanceRequest(Guid.NewGuid(), DateTime.UtcNow, AttendanceStatus.Present, null));
        unknown.Should().BeOfType<NotFoundObjectResult>();
        Message(unknown).Should().Contain("Teacher not found");

        (await ctl.Mark(new MarkTeacherAttendanceRequest(removed.Id, DateTime.UtcNow, AttendanceStatus.Present, null)))
            .Should().BeOfType<NotFoundObjectResult>();

        (await db.TeacherAttendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TeacherAttendance_RecordsWhoMarkedIt_AndClearsTheDashboardCache()
    {
        var db = NewDb();
        var cache = NewCache();
        var teacher = AddTeacher(db, "T1");
        cache.Set(DashboardCache.AdminKey, new AdminDashboardDto());
        var ctl = TeacherAttendance(db, cache);

        (await ctl.Mark(new MarkTeacherAttendanceRequest(teacher.Id, DateTime.UtcNow, AttendanceStatus.Late, null))).Should().BeOfType<OkObjectResult>();
        (await db.TeacherAttendances.SingleAsync()).MarkedBy.Should().Be("hod@college.edu");
        cache.TryGetValue(DashboardCache.AdminKey, out _).Should().BeFalse();

        // Correcting it the same day updates the one record.
        (await ctl.Mark(new MarkTeacherAttendanceRequest(teacher.Id, DateTime.UtcNow, AttendanceStatus.Present, "on time"))).Should().BeOfType<OkObjectResult>();
        var rec = await db.TeacherAttendances.SingleAsync();
        (rec.Status, rec.Remarks, rec.MarkedBy).Should().Be((AttendanceStatus.Present, "on time", "hod@college.edu"));
    }
}
