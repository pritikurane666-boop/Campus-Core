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
/// Hardening of fee plans, students, classes, admissions, timetable, exams and allocations:
/// bad input is refused with a clear message and responses show what was actually saved.
/// </summary>
public class HardeningAcademicFeesTests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed record Campus(ApplicationDbContext Db, AcademicYear Year, AcademicYear OldYear, ClassRoom ClassA, ClassRoom ClassB, ClassRoom OldClass, FeeHead Tuition);

    private static Campus NewCampus()
    {
        var db = NewDb();
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var old = new AcademicYear { Name = "2025-2026", StartDate = DateTime.UtcNow.AddMonths(-15), EndDate = DateTime.UtcNow.AddMonths(-3), IsActive = false };
        var a = new ClassRoom { Name = "SY CSE", Section = "A", AcademicYear = year };
        var b = new ClassRoom { Name = "TY CSE", Section = "B", AcademicYear = year };
        var oldClass = new ClassRoom { Name = "FY CSE", Section = "A", AcademicYear = old };
        var tuition = new FeeHead { Name = "Tuition Fee" };
        db.AddRange(year, old, a, b, oldClass, tuition);
        db.SaveChanges();
        return new Campus(db, year, old, a, b, oldClass, tuition);
    }

    private static Student AddStudent(ApplicationDbContext db, ClassRoom cls, string roll, string? email = null)
    {
        var user = new User { Email = email ?? $"s{Guid.NewGuid():N}@example.com", FirstName = "Asha", LastName = "Patil", PasswordHash = "x", IsActive = true };
        var s = new Student { User = user, ClassRoomId = cls.Id, RollNumber = roll, StudentRegistrationNumber = "REG-" + Guid.NewGuid().ToString("N")[..8], Status = StudentStatus.Active };
        db.Students.Add(s);
        db.SaveChanges();
        return s;
    }

    private static Mock<ICurrentUserService> CurrentUser(string role = "HOD")
    {
        var m = new Mock<ICurrentUserService>();
        m.Setup(c => c.IsInRole(It.IsAny<string>())).Returns<string>(r => r == role);
        m.Setup(c => c.Email).Returns("hod@example.com");
        return m;
    }

    /// <summary>An HTTP context whose services hold the given cache, so DashboardCache.Invalidate can reach it.</summary>
    private static ControllerContext Context(IMemoryCache? cache = null, string role = "HOD")
    {
        var services = new ServiceCollection();
        if (cache != null) services.AddSingleton(cache);
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = services.BuildServiceProvider(),
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, role) }, "mock"))
            }
        };
    }

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);

    private static FeeStructuresController Plans(ApplicationDbContext db, IMemoryCache? cache = null) =>
        new(db, new Mock<IAuditLogService>().Object) { ControllerContext = Context(cache) };

    private static List<CreateFeeStructureItemRequest> Items(Campus c, decimal amount) =>
        new() { new CreateFeeStructureItemRequest(c.Tuition.Id, amount, DateTime.UtcNow.AddDays(30)) };

    // ── Fee plans ───────────────────────────────────────────────────────────

    [Fact]
    public async Task PlanForAllClasses_OnlyCoversClassesOfTheChosenYear_AndReportsClearCounts()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA, "1");
        AddStudent(c.Db, c.ClassA, "2");
        AddStudent(c.Db, c.OldClass, "1");

        var result = await Plans(c.Db).CreateForAllClasses(new CreateFeeStructureForAllClassesRequest("Annual Fees", c.Year.Id, FeeFrequency.Yearly, Items(c, 1000)));

        var summary = (AllClassesFeePlanResultDto)((OkObjectResult)result.Result!).Value!;
        summary.Created.Should().BeEquivalentTo(new[] { c.ClassA.FullName, c.ClassB.FullName });
        summary.StudentsBilled.Should().Be(2);
        summary.FeeRowsChanged.Should().Be(2);
        summary.StudentFeesAssigned.Should().Be(summary.FeeRowsChanged);
        (await c.Db.FeeStructures.AnyAsync(f => f.ClassRoomId == c.OldClass.Id)).Should().BeFalse("last year's class is not billed this year's plan");
    }

    [Fact]
    public async Task PlanForAllClasses_WithNoClassesInThatYear_IsRefused()
    {
        var c = NewCampus();
        var empty = new AcademicYear { Name = "2027-2028", StartDate = DateTime.UtcNow.AddMonths(9), EndDate = DateTime.UtcNow.AddMonths(21) };
        c.Db.Add(empty);
        await c.Db.SaveChangesAsync();

        var result = await Plans(c.Db).CreateForAllClasses(new CreateFeeStructureForAllClassesRequest("Annual Fees", empty.Id, FeeFrequency.Yearly, Items(c, 1000)));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.FeeStructures.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SingleClassPlan_ForAClassOfAnotherYear_IsRefused_OnCreateAndUpdate()
    {
        var c = NewCampus();

        var create = await Plans(c.Db).Create(new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.OldClass.Id, FeeFrequency.Yearly, Items(c, 500)));
        create.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(create.Result!).Should().Contain("different academic year");

        var ok = (FeeStructureDto)((OkObjectResult)(await Plans(c.Db).Create(new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.ClassA.Id, FeeFrequency.Yearly, Items(c, 500)))).Result!).Value!;
        var update = await Plans(c.Db).Update(ok.Id, new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.OldClass.Id, FeeFrequency.Yearly, Items(c, 500)));
        update.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.FeeStructures.SingleAsync()).ClassRoomId.Should().Be(c.ClassA.Id);
    }

    [Fact]
    public async Task CreatingAPlan_ReturnsWhatWasSaved()
    {
        var c = NewCampus();

        var result = await Plans(c.Db).Create(new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.ClassA.Id, FeeFrequency.Term, Items(c, 1200)));

        var dto = (FeeStructureDto)((OkObjectResult)result.Result!).Value!;
        dto.Frequency.Should().Be(FeeFrequency.Term);
        dto.ClassName.Should().Be(c.ClassA.FullName);
        dto.AcademicYearName.Should().Be("2026-2027");
        dto.Items.Should().ContainSingle(i => i.FeeHeadName == "Tuition Fee" && i.Amount == 1200);
    }

    // ── Payments ────────────────────────────────────────────────────────────

    [Fact]
    public async Task RecordingAPayment_ReturnsRemarks_AndClearsTheCachedDashboard()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA, "1");
        await Plans(c.Db).Create(new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.ClassA.Id, FeeFrequency.Yearly, Items(c, 1000)));
        var fee = await c.Db.StudentFees.SingleAsync(f => f.StudentId == s.Id);

        var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set(DashboardCache.AdminKey, "stale");
        var seq = new Mock<ISequenceGenerator>();
        seq.Setup(x => x.NextFeeReceiptNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync("REC-0001");
        var fees = new FeesController(c.Db, new Mock<IPdfService>().Object, new Mock<IPaymentGateway>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser().Object, seq.Object) { ControllerContext = Context(cache) };

        var result = await fees.RecordPayment(new CollectPaymentRequest(fee.Id, 400, PaymentMode.Cash, null, "First instalment"));

        ((FeePaymentDto)((OkObjectResult)result.Result!).Value!).Remarks.Should().Be("First instalment");
        cache.TryGetValue(DashboardCache.AdminKey, out _).Should().BeFalse();
    }

    // ── Students ────────────────────────────────────────────────────────────

    private static StudentsController Students(ApplicationDbContext db)
    {
        var seq = new Mock<ISequenceGenerator>();
        seq.Setup(x => x.NextStudentRegistrationNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => "REG-" + Guid.NewGuid().ToString("N")[..6]);
        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.HashPassword(It.IsAny<string>())).Returns("hash");
        return new StudentsController(db, hasher.Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser().Object, seq.Object) { ControllerContext = Context() };
    }

    private static UpdateStudentRequest Edit(Student s, Guid classId, string roll, string? email = null, DateTime? dob = null) =>
        new("Asha", "Patil", null, roll, dob ?? new DateTime(2008, 1, 1), Gender.Female, "O+", "Pune", classId, StudentStatus.Active, email);

    private static CreateStudentRequest NewStudent(Guid classId, string roll, string email, DateTime? dob = null) =>
        new("Ravi", "Kale", email, null, null, roll, dob ?? new DateTime(2008, 1, 1), Gender.Male, "B+", "Pune", classId, DateTime.UtcNow, null, null, null, null);

    [Fact]
    public async Task EditingAStudent_ToAnEmailAnotherAccountUses_IsRefused()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA, "1", "taken@example.com");
        var s = AddStudent(c.Db, c.ClassA, "2");

        var result = await Students(c.Db).Update(s.Id, Edit(s, c.ClassA.Id, "2", "TAKEN@example.com"));

        result.Should().BeOfType<BadRequestObjectResult>();
        Message(result).Should().Contain("already used by another account");
        (await c.Db.Users.CountAsync(u => u.Email.ToLower() == "taken@example.com")).Should().Be(1);
    }

    [Fact]
    public async Task EditingAStudent_KeepingTheirOwnEmail_IsFine()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA, "2", "mine@example.com");

        var result = await Students(c.Db).Update(s.Id, Edit(s, c.ClassA.Id, "2", "Mine@Example.com"));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Students_WithADuplicateRoll_UnknownClass_OrFutureBirthday_AreRefused()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA, "7");
        var other = AddStudent(c.Db, c.ClassB, "7");
        var ctl = Students(c.Db);

        var dupRoll = await ctl.Create(NewStudent(c.ClassA.Id, "7", "new1@example.com"));
        var noClass = await ctl.Create(NewStudent(Guid.NewGuid(), "8", "new2@example.com"));
        var future = await ctl.Create(NewStudent(c.ClassA.Id, "9", "new3@example.com", DateTime.UtcNow.AddDays(3)));
        var moveIntoTakenRoll = await ctl.Update(other.Id, Edit(other, c.ClassA.Id, "7"));
        var sameRollOtherClass = await ctl.Create(NewStudent(c.ClassB.Id, "8", "new4@example.com"));

        dupRoll.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(dupRoll.Result!).Should().Contain("Roll number 7");
        noClass.Result.Should().BeOfType<BadRequestObjectResult>();
        future.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(future.Result!).Should().Contain("future");
        moveIntoTakenRoll.Should().BeOfType<BadRequestObjectResult>();
        sameRollOtherClass.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    // ── Classes ─────────────────────────────────────────────────────────────

    private static ClassesController Classes(ApplicationDbContext db, IMemoryCache? cache = null) =>
        new(db, new Mock<IAuditLogService>().Object, CurrentUser().Object) { ControllerContext = Context(cache) };

    [Fact]
    public async Task CreatingAClass_ValidatesInput_AndRefusesADuplicateInTheSameYear()
    {
        var c = NewCampus();
        var ctl = Classes(c.Db);

        (await ctl.Create(new CreateClassRoomRequest(" ", "A", 40, c.Year.Id))).Result.Should().BeOfType<BadRequestObjectResult>();
        (await ctl.Create(new CreateClassRoomRequest("FY IT", "", 40, c.Year.Id))).Result.Should().BeOfType<BadRequestObjectResult>();
        (await ctl.Create(new CreateClassRoomRequest("FY IT", "A", 0, c.Year.Id))).Result.Should().BeOfType<BadRequestObjectResult>();
        (await ctl.Create(new CreateClassRoomRequest("FY IT", "A", 40, Guid.NewGuid()))).Result.Should().BeOfType<BadRequestObjectResult>();

        var dup = await ctl.Create(new CreateClassRoomRequest("sy cse", "a", 40, c.Year.Id));
        dup.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(dup.Result!).Should().Contain("already exists");

        // Same name and section in another year is fine, and so is reusing a deleted class's name.
        (await ctl.Create(new CreateClassRoomRequest("SY CSE", "A", 40, c.OldYear.Id))).Result.Should().BeOfType<CreatedAtActionResult>();
        c.ClassB.IsDeleted = true;
        await c.Db.SaveChangesAsync();
        (await ctl.Create(new CreateClassRoomRequest("TY CSE", "B", 40, c.Year.Id))).Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task CreatingAClass_ReturnsTheYearName_AndClearsTheCachedDashboard()
    {
        var c = NewCampus();
        var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set(DashboardCache.AdminKey, "stale");

        var result = await Classes(c.Db, cache).Create(new CreateClassRoomRequest("FY IT", "A", 40, c.Year.Id));

        ((ClassRoomDto)((CreatedAtActionResult)result.Result!).Value!).AcademicYearName.Should().Be("2026-2027");
        cache.TryGetValue(DashboardCache.AdminKey, out _).Should().BeFalse();
    }

    [Fact]
    public async Task RenamingAClass_OntoAnotherClassOfTheSameYear_IsRefused()
    {
        var c = NewCampus();

        var result = await Classes(c.Db).Update(c.ClassB.Id, new UpdateClassRoomRequest("SY CSE", "A", 40, c.Year.Id));
        var keepOwnName = await Classes(c.Db).Update(c.ClassB.Id, new UpdateClassRoomRequest("TY CSE", "B", 50, c.Year.Id));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        keepOwnName.Result.Should().BeOfType<OkObjectResult>();
    }

    // ── Admissions ──────────────────────────────────────────────────────────

    private static AdmissionsController Admissions(ApplicationDbContext db)
    {
        var seq = new Mock<ISequenceGenerator>();
        var n = 0;
        seq.Setup(x => x.NextAdmissionReferenceNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => $"ADM-2026-{++n:0000}");
        return new AdmissionsController(db, new Mock<IFileStorage>().Object, new Mock<IPasswordHasher>().Object,
            new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, CurrentUser().Object, seq.Object)
        { ControllerContext = Context() };
    }

    private static ApplyAdmissionRequest Application(Guid classId, string email = "priya.k@gmail.com") =>
        new("Priya", "Kulkarni", email, "+91 98765 41234", new DateTime(2009, 5, 17), Gender.Female, "A+", "12 MG Road, Pune",
            "Suresh Kulkarni", "9876500000", "suresh@example.com", "Father", classId, "City School", 88);

    [Fact]
    public async Task Applying_ForAClassThatDoesNotExist_IsRefused()
    {
        var c = NewCampus();

        var result = await Admissions(c.Db).Apply(Application(Guid.NewGuid()));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.Admissions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ASecondPendingApplication_WithTheSameEmail_IsRefused_ButAfterRejectionItIsAllowed()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);

        (await ctl.Apply(Application(c.ClassA.Id))).Result.Should().BeOfType<OkObjectResult>();
        var again = await ctl.Apply(Application(c.ClassB.Id, "PRIYA.K@gmail.com"));
        again.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(again.Result!).Should().Contain("already being processed");

        (await c.Db.Admissions.SingleAsync()).Status = AdmissionStatus.Rejected;
        await c.Db.SaveChangesAsync();
        (await ctl.Apply(Application(c.ClassA.Id))).Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task ApplyResponse_EchoesTheSavedDetails_AndStatusMasksContactDetails()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);

        var applied = (AdmissionDto)((OkObjectResult)(await ctl.Apply(Application(c.ClassA.Id))).Result!).Value!;
        applied.Gender.Should().Be(Gender.Female);
        applied.DateOfBirth.Date.Should().Be(new DateTime(2009, 5, 17));
        applied.Address.Should().Be("12 MG Road, Pune");
        applied.DesiredClassName.Should().Be(c.ClassA.FullName);

        var status = (AdmissionPublicStatusDto)((OkObjectResult)(await ctl.GetStatus(applied.ReferenceNumber, new DateTime(2009, 5, 17))).Result!).Value!;
        status.Email.Should().Be("pr***@gmail.com");
        status.PhoneNumber.Should().Be("********1234");
        status.Gender.Should().Be(Gender.Female);
        status.GetType().GetProperty("Address").Should().BeNull("the public status page never shows the address");
        status.GetType().GetProperty("Id").Should().BeNull("the internal application id is never shown publicly");
    }

    [Theory]
    [InlineData("ab@x.com", "a***@x.com")]
    [InlineData("a@x.com", "a***@x.com")]
    [InlineData("noatsign", "***")]
    public void EmailMask_HidesTheLocalPart(string email, string expected) => ContactMask.Email(email).Should().Be(expected);

    // ── Timetable ───────────────────────────────────────────────────────────

    private sealed record TimetableSetup(ApplicationDbContext Db, ClassRoom Class, Subject Subject, Teacher Teacher, TimetableController Controller);

    private static TimetableSetup NewTimetable()
    {
        var c = NewCampus();
        var subject = new Subject { Name = "Mathematics", Code = "MATH" };
        var teacher = new Teacher { User = new User { FirstName = "Sunita", LastName = "Deshmukh", Email = "sunita@example.com" }, EmployeeCode = "TCH-001" };
        c.Db.AddRange(subject, teacher, new ClassSubject { ClassRoom = c.ClassA, Subject = subject },
            new TeacherAllocation { Teacher = teacher, ClassRoom = c.ClassA, Subject = subject });
        c.Db.SaveChanges();
        var ctl = new TimetableController(c.Db, new Mock<IAuditLogService>().Object, CurrentUser().Object) { ControllerContext = Context() };
        return new TimetableSetup(c.Db, c.ClassA, subject, teacher, ctl);
    }

    private static CreateTimetableEntryRequest Period(TimetableSetup t, string start, string end, Guid? teacherId = null, int period = 1) =>
        new(t.Class.Id, t.Subject.Id, teacherId ?? t.Teacher.Id, DayOfWeek.Monday, period, start, end, "101");

    [Theory]
    [InlineData("11:00", "10:00")]
    [InlineData("10:00", "10:00")]
    [InlineData("25:00", "26:00")]
    [InlineData("10:00", "24:00")]
    [InlineData("ten", "11:00")]
    public async Task TimetablePeriods_WithBadTimes_AreRefused(string start, string end)
    {
        var t = NewTimetable();

        var result = await t.Controller.Create(Period(t, start, end));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await t.Db.TimetableEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TimetablePeriod_ForAnUnknownTeacher_IsRefused()
    {
        var t = NewTimetable();

        var result = await t.Controller.Create(Period(t, "10:15", "11:15", Guid.NewGuid()));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(result.Result!).Should().Contain("valid teacher");
    }

    [Fact]
    public async Task TimetablePeriod_ResponseNamesClassSubjectAndTeacher()
    {
        var t = NewTimetable();

        var result = await t.Controller.Create(Period(t, "10:15", "11:15"));

        var dto = (TimetableEntryDto)((OkObjectResult)result.Result!).Value!;
        (dto.ClassName, dto.SubjectName, dto.TeacherName, dto.StartTime, dto.EndTime)
            .Should().Be((t.Class.FullName, "Mathematics", "Sunita Deshmukh", "10:15", "11:15"));
    }

    [Fact]
    public async Task TimetablePeriod_WithBlankTimes_StillUsesTheStandardPeriodTimings()
    {
        var t = NewTimetable();

        var result = await t.Controller.Create(Period(t, "", "", period: 2));

        var dto = (TimetableEntryDto)((OkObjectResult)result.Result!).Value!;
        (dto.StartTime, dto.EndTime).Should().Be(("11:15", "12:15"));
    }

    // ── Exams ───────────────────────────────────────────────────────────────

    private static ExamsController Exams(ApplicationDbContext db) =>
        new(db, new Mock<IAuditLogService>().Object, CurrentUser().Object) { ControllerContext = Context() };

    [Theory]
    [InlineData(50, 60)]
    [InlineData(100, -1)]
    [InlineData(-5, 0)]
    public async Task ExamSubjects_WithPassMarksOutsideZeroToMax_AreRefused(double max, double pass)
    {
        var c = NewCampus();
        var subject = new Subject { Name = "Physics", Code = "PHY" };
        c.Db.Add(subject);
        await c.Db.SaveChangesAsync();

        var result = await Exams(c.Db).Create(new CreateExamRequest
        {
            Name = "Unit Test 1",
            ClassRoomId = c.ClassA.Id,
            StartDate = DateTime.UtcNow,
            EndDate = DateTime.UtcNow.AddDays(2),
            Subjects = new() { new AddExamSubjectRequest { SubjectId = subject.Id, MaxMarks = (decimal)max, PassMarks = (decimal)pass } }
        });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.Exams.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreatingAnExam_ReturnsTheSavedExam()
    {
        var c = NewCampus();
        var subject = new Subject { Name = "Physics", Code = "PHY" };
        c.Db.Add(subject);
        c.Db.ClassSubjects.Add(new ClassSubject { ClassRoomId = c.ClassA.Id, Subject = subject });
        await c.Db.SaveChangesAsync();
        var start = DateTime.UtcNow.Date.AddDays(5);

        var result = await Exams(c.Db).Create(new CreateExamRequest
        {
            Name = "Finals",
            Type = ExamType.FinalExam,
            ClassRoomId = c.ClassA.Id,
            StartDate = start,
            EndDate = start.AddDays(3),
            Subjects = new() { new AddExamSubjectRequest { SubjectId = subject.Id, MaxMarks = 50, PassMarks = 20, ExamDate = start } }
        });

        var dto = (ExamDto)((CreatedAtActionResult)result.Result!).Value!;
        dto.Type.Should().Be(ExamType.FinalExam);
        dto.ClassName.Should().Be(c.ClassA.FullName);
        dto.AcademicYearName.Should().Be("2026-2027");
        dto.StartDate.Should().Be(start);
        dto.EndDate.Should().Be(start.AddDays(3));
        dto.Subjects.Should().ContainSingle(s => s.SubjectName == "Physics" && s.MaxMarks == 50 && s.PassMarks == 20);
    }

    [Fact]
    public async Task ExamSubject_WithSmallMaxAndNoPassMarks_GetsAPassMarkWithinTheMax()
    {
        var c = NewCampus();
        var subject = new Subject { Name = "Physics", Code = "PHY" };
        c.Db.Add(subject);
        c.Db.ClassSubjects.Add(new ClassSubject { ClassRoomId = c.ClassA.Id, Subject = subject });
        await c.Db.SaveChangesAsync();

        var result = await Exams(c.Db).Create(new CreateExamRequest
        {
            Name = "Quiz",
            ClassRoomId = c.ClassA.Id,
            Subjects = new() { new AddExamSubjectRequest { SubjectId = subject.Id, MaxMarks = 20, PassMarks = 0 } }
        });

        ((ExamDto)((CreatedAtActionResult)result.Result!).Value!).Subjects.Single().PassMarks.Should().BeLessThanOrEqualTo(20);
    }

    // ── Allocations ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ReallocatingTheSameTeacher_SaysItIsAlreadyThisTeacher_NotAnotherOne()
    {
        var c = NewCampus();
        var subject = new Subject { Name = "Chemistry", Code = "CHEM" };
        var teacher = new Teacher { User = new User { FirstName = "Ravi", LastName = "Joshi", Email = "ravi@example.com" }, EmployeeCode = "TCH-002" };
        var other = new Teacher { User = new User { FirstName = "Meera", LastName = "Rao", Email = "meera@example.com" }, EmployeeCode = "TCH-003" };
        c.Db.AddRange(subject, teacher, other);
        await c.Db.SaveChangesAsync();
        var ctl = new TeachersController(c.Db, new Mock<IPasswordHasher>().Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, CurrentUser().Object, new Mock<ISequenceGenerator>().Object) { ControllerContext = Context() };
        var request = new AllocateTeacherRequest(teacher.Id, c.ClassA.Id, subject.Id, false);

        (await ctl.AllocateTeacher(teacher.Id, request)).Should().BeOfType<OkObjectResult>();
        var same = await ctl.AllocateTeacher(teacher.Id, request);
        var different = await ctl.AllocateTeacher(other.Id, request with { TeacherId = other.Id });

        Message(same).Should().Contain("already allocated to this teacher");
        Message(different).Should().Contain("another teacher");
    }
}
