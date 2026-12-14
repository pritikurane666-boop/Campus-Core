using System.IdentityModel.Tokens.Jwt;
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
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Auth;
using InstitutionErp.Infrastructure.Background;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>
/// Third round of tester findings: rosters only for a teacher's own classes, private admission status and
/// safe uploads, Teacher-role accounts always get a profile, old sign-ins stay dead after reactivation,
/// and lists that name the bad entry instead of silently dropping it.
/// </summary>
public class Round3Tests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static MemoryCache NewCache() => new(new MemoryCacheOptions());

    private sealed record Campus(ApplicationDbContext Db, AcademicYear Year, ClassRoom ClassA, ClassRoom ClassB, Subject Maths);

    private static Campus NewCampus()
    {
        var db = NewDb();
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var a = new ClassRoom { Name = "SY CSE", Section = "A", AcademicYear = year };
        var b = new ClassRoom { Name = "TY CSE", Section = "B", AcademicYear = year };
        var maths = new Subject { Name = "Mathematics", Code = "MATH" };
        db.AddRange(year, a, b, maths);
        db.SaveChanges();
        return new Campus(db, year, a, b, maths);
    }

    private static Role RoleNamed(ApplicationDbContext db, string name) =>
        db.Roles.Local.FirstOrDefault(r => r.Name == name)
        ?? db.Roles.FirstOrDefault(r => r.Name == name)
        ?? db.Roles.Add(new Role { Name = name }).Entity;

    private static User AddUser(ApplicationDbContext db, params string[] roles)
    {
        var user = new User { Email = $"u{Guid.NewGuid():N}@example.com", FirstName = "Ravi", LastName = "Joshi", PasswordHash = "x", IsActive = true };
        foreach (var r in roles) user.UserRoles.Add(new UserRole { Role = RoleNamed(db, r) });
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private static Teacher AddTeacher(ApplicationDbContext db, string code = "TCH-001")
    {
        var user = AddUser(db, "Teacher");
        var t = new Teacher { UserId = user.Id, EmployeeCode = code, Status = TeacherStatus.Active };
        db.Teachers.Add(t);
        db.SaveChanges();
        return t;
    }

    private static void Allocate(ApplicationDbContext db, Teacher t, ClassRoom c, Subject s)
    {
        db.TeacherAllocations.Add(new TeacherAllocation { TeacherId = t.Id, ClassRoomId = c.Id, SubjectId = s.Id });
        db.SaveChanges();
    }

    private static Student AddStudent(ApplicationDbContext db, ClassRoom cls, string roll = "1")
    {
        var user = new User { Email = $"s{Guid.NewGuid():N}@example.com", FirstName = "Asha", LastName = "Patil", PasswordHash = "x", IsActive = true };
        var s = new Student { User = user, ClassRoomId = cls.Id, RollNumber = roll, StudentRegistrationNumber = "2026-CLS-" + roll + Guid.NewGuid().ToString("N")[..4], Status = StudentStatus.Active, DateOfBirth = new DateTime(2008, 1, 1) };
        db.Students.Add(s);
        db.SaveChanges();
        return s;
    }

    private static Mock<ICurrentUserService> Current(string role, Guid? userId = null, string email = "someone@example.com")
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
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<IMemoryCache>(NewCache())
            .BuildServiceProvider();
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                RequestServices = services
            }
        };
    }

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);
    private static int? Status(IActionResult? r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;

    // ── 1. Class rosters ────────────────────────────────────────────────────

    private static ClassesController Classes(ApplicationDbContext db, string role, Guid? userId) =>
        new(db, new Mock<IAuditLogService>().Object, Current(role, userId).Object) { ControllerContext = Context(role, userId) };

    [Fact]
    public async Task ClassRoster_IsOnlyForTeachersOfThatClass_AndTheHod()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA);
        var mine = AddTeacher(c.Db);
        Allocate(c.Db, mine, c.ClassA, c.Maths);
        var other = AddTeacher(c.Db, "TCH-002");
        Allocate(c.Db, other, c.ClassB, c.Maths);
        var noProfile = AddUser(c.Db, "Teacher");
        var hod = AddUser(c.Db, "HOD");

        var own = await Classes(c.Db, "Teacher", mine.UserId).GetClassStudents(c.ClassA.Id);
        var notMine = await Classes(c.Db, "Teacher", other.UserId).GetClassStudents(c.ClassA.Id);
        var profileless = await Classes(c.Db, "Teacher", noProfile.Id).GetClassStudents(c.ClassA.Id);
        var asHod = await Classes(c.Db, "HOD", hod.Id).GetClassStudents(c.ClassA.Id);

        ((List<StudentDto>)((OkObjectResult)own.Result!).Value!).Should().HaveCount(1);
        Status(notMine.Result).Should().Be(403);
        Status(profileless.Result).Should().Be(403);
        Message(profileless.Result!).Should().Contain("no teacher profile");
        ((List<StudentDto>)((OkObjectResult)asHod.Result!).Value!).Should().HaveCount(1);
    }

    // ── 2 & 6. Admissions ───────────────────────────────────────────────────

    private static AdmissionsController Admissions(ApplicationDbContext db, Mock<IFileStorage>? storage = null)
    {
        var seq = new Mock<ISequenceGenerator>();
        var n = 0;
        seq.Setup(x => x.NextAdmissionReferenceNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => $"ADM-2026-{++n:0000}");
        storage ??= new Mock<IFileStorage>();
        storage.Setup(s => s.SaveFileAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("admissions/file");
        return new AdmissionsController(db, storage.Object, new Mock<IPasswordHasher>().Object,
            new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("Anonymous").Object, seq.Object)
        { ControllerContext = Context("Anonymous") };
    }

    private static readonly DateTime Dob = new(2009, 5, 17);

    private static ApplyAdmissionRequest Application(Guid classId, string email = "priya.k@gmail.com", DateTime? dob = null) =>
        new("Priya", "Kulkarni", email, "+91 98765 41234", dob ?? Dob, Gender.Female, "A+", "12 MG Road, Pune",
            "Suresh Kulkarni", "9876500000", "suresh@example.com", "Father", classId, "City School", 88);

    private static async Task<AdmissionDto> Apply(Campus c, AdmissionsController ctl) =>
        (AdmissionDto)((OkObjectResult)(await ctl.Apply(Application(c.ClassA.Id))).Result!).Value!;

    [Fact]
    public async Task AdmissionStatus_NeedsDateOfBirthOrEmail_AndNeverShowsTheInternalId()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);
        var applied = await Apply(c, ctl);

        var refOnly = await ctl.GetStatus(applied.ReferenceNumber);
        var wrongDob = await ctl.GetStatus(applied.ReferenceNumber, new DateTime(2010, 1, 1));
        var byDob = await ctl.GetStatus(applied.ReferenceNumber.ToLower(), Dob);
        var byEmail = await ctl.GetStatus(applied.ReferenceNumber, null, "PRIYA.K@gmail.com");

        refOnly.Result.Should().BeOfType<BadRequestObjectResult>();
        wrongDob.Result.Should().BeOfType<NotFoundObjectResult>();
        var dto = (AdmissionPublicStatusDto)((OkObjectResult)byDob.Result!).Value!;
        dto.ReferenceNumber.Should().Be(applied.ReferenceNumber);
        dto.CanUploadDocuments.Should().BeTrue();
        JsonSerializer.Serialize(dto).Should().NotContain(applied.Id.ToString());
        byEmail.Result.Should().BeOfType<OkObjectResult>();
    }

    private static IFormFile FileOf(byte[] bytes, string name, string contentType) =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n%fake but starts right\n");
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };

    private static AdmissionDocumentUploadRequest Upload(IFormFile file, DateTime? dob = null, string? email = null) =>
        new() { File = file, DocumentType = "IdentityProof", DateOfBirth = dob, Email = email };

    [Fact]
    public async Task DocumentUpload_NeedsTheApplicantsDateOfBirth_AndRealPdfJpgOrPng()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);
        var applied = await Apply(c, ctl);

        (await ctl.UploadDocument(applied.Id, Upload(FileOf(Pdf, "id.pdf", "application/pdf")))).Should().BeOfType<NotFoundObjectResult>();
        (await ctl.UploadDocument(applied.Id, Upload(FileOf(Pdf, "id.pdf", "application/pdf"), new DateTime(2001, 1, 1)))).Should().BeOfType<NotFoundObjectResult>();

        var renamedExe = await ctl.UploadDocument(applied.Id, Upload(FileOf(Encoding.ASCII.GetBytes("MZ\x90\0 not a pdf"), "id.pdf", "application/pdf"), Dob));
        renamedExe.Should().BeOfType<BadRequestObjectResult>();
        var pngCalledPdf = await ctl.UploadDocument(applied.Id, Upload(FileOf(Png, "id.pdf", "application/pdf"), Dob));
        pngCalledPdf.Should().BeOfType<BadRequestObjectResult>();
        var tooBig = new byte[AdmissionsController.MaxDocumentBytes + 1];
        Pdf.CopyTo(tooBig, 0);
        (await ctl.UploadDocument(applied.Id, Upload(FileOf(tooBig, "big.pdf", "application/pdf"), Dob))).Should().BeOfType<BadRequestObjectResult>();

        (await ctl.UploadDocument(applied.Id, Upload(FileOf(Pdf, "id.pdf", "application/pdf"), Dob))).Should().BeOfType<OkObjectResult>();
        (await ctl.UploadDocument(applied.Id, Upload(FileOf(Png, "photo.png", "image/png"), null, "priya.k@gmail.com"))).Should().BeOfType<OkObjectResult>();

        var docs = await c.Db.AdmissionDocuments.ToListAsync();
        docs.Should().HaveCount(2);
        docs.Select(d => d.ContentType).Should().BeEquivalentTo(new[] { "application/pdf", "image/png" });
    }

    [Fact]
    public async Task DocumentUpload_ClosesAfterReviewOrAfterAWeek()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);
        var applied = await Apply(c, ctl);
        var adm = await c.Db.Admissions.SingleAsync();

        adm.Status = AdmissionStatus.Approved;
        await c.Db.SaveChangesAsync();
        (await ctl.UploadDocument(applied.Id, Upload(FileOf(Pdf, "id.pdf", "application/pdf"), Dob))).Should().BeOfType<BadRequestObjectResult>();

        adm.Status = AdmissionStatus.UnderReview;
        adm.CreatedAt = DateTime.UtcNow.AddDays(-8);
        await c.Db.SaveChangesAsync();
        var late = await ctl.UploadDocument(applied.Id, Upload(FileOf(Pdf, "id.pdf", "application/pdf"), Dob));
        late.Should().BeOfType<BadRequestObjectResult>();
        Message(late).Should().Contain("7 days");
    }

    [Fact]
    public async Task Apply_RefusesFutureBirthday_ExistingAccountEmail_AndClassOfAnInactiveYear()
    {
        var c = NewCampus();
        var ctl = Admissions(c.Db);
        var existing = AddUser(c.Db, "Teacher");
        var oldYear = new AcademicYear { Name = "2020-2021", StartDate = new DateTime(2020, 6, 1), EndDate = new DateTime(2021, 5, 31), IsActive = false };
        var oldClass = new ClassRoom { Name = "FY CSE", Section = "A", AcademicYear = oldYear };
        c.Db.AddRange(oldYear, oldClass);
        await c.Db.SaveChangesAsync();

        var future = await ctl.Apply(Application(c.ClassA.Id, dob: DateTime.UtcNow.Date.AddDays(3)));
        var taken = await ctl.Apply(Application(c.ClassA.Id, existing.Email.ToUpper()));
        var closed = await ctl.Apply(Application(oldClass.Id));

        future.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(taken.Result!).Should().Contain("already belongs to an account");
        Message(closed.Result!).Should().Contain("not active");
        (await c.Db.Admissions.CountAsync()).Should().Be(0);
    }

    // ── 3 & 4. Users and Teacher profiles ───────────────────────────────────

    private static UsersController Users(ApplicationDbContext db, Guid me, IMemoryCache cache)
    {
        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.HashPassword(It.IsAny<string>())).Returns("hashed");
        var seq = new Mock<ISequenceGenerator>();
        var n = 40;
        seq.Setup(s => s.NextTeacherEmployeeCodeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => $"TCH-{++n:000}");
        return new UsersController(db, hasher.Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, Current("HOD", me).Object, cache, seq.Object)
        { ControllerContext = Context("HOD", me) };
    }

    [Fact]
    public async Task CreateUser_DedupesRolesIgnoringCase_InsteadOfFailing()
    {
        var db = NewDb();
        RoleNamed(db, "Teacher");
        var hod = AddUser(db, "HOD");

        var result = await Users(db, hod.Id, NewCache()).CreateUser(
            new CreateUserRequest("new.hod@example.com", "Secret#123", "Neha", "Kale", null, new List<string> { "HOD", "HOD", "hod" }));

        var dto = (UserDto)((CreatedAtActionResult)result.Result!).Value!;
        dto.Roles.Should().Equal("HOD");
        var saved = await db.Users.Include(u => u.UserRoles).SingleAsync(u => u.Email == "new.hod@example.com");
        saved.UserRoles.Should().ContainSingle();
    }

    [Fact]
    public async Task TeacherRole_AlwaysComesWithAnActiveTeacherProfile()
    {
        var db = NewDb();
        RoleNamed(db, "Teacher");
        var hod = AddUser(db, "HOD");
        var cache = NewCache();

        await Users(db, hod.Id, cache).CreateUser(
            new CreateUserRequest("ravi@example.com", "Secret#123", "Ravi", "More", null, new List<string> { "teacher" }));
        var other = AddUser(db, "HOD");
        await Users(db, hod.Id, cache).UpdateRoles(other.Id, new UpdateUserRolesRequest(new List<string> { "HOD", "Teacher" }));

        var created = await db.Teachers.Include(t => t.User).SingleAsync(t => t.User.Email == "ravi@example.com");
        created.EmployeeCode.Should().StartWith("TCH-");
        created.Status.Should().Be(TeacherStatus.Active);
        (await db.Teachers.SingleAsync(t => t.UserId == other.Id)).Status.Should().Be(TeacherStatus.Active);
    }

    [Fact]
    public async Task TeacherWithoutProfile_Gets403WithAClearMessage_Not401()
    {
        var c = NewCampus();
        var bare = AddUser(c.Db, "Teacher");
        var attendance = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("Teacher", bare.Id).Object)
        { ControllerContext = Context("Teacher", bare.Id) };
        var results = new ResultsController(c.Db, new Mock<IPdfService>().Object, Current("Teacher", bare.Id).Object)
        { ControllerContext = Context("Teacher", bare.Id) };

        var sheet = await attendance.GetClassAttendance(c.ClassA.Id, null);
        var mine = await results.GetMyResults();

        Status(sheet.Result).Should().Be(403);
        Message(sheet.Result!).Should().Contain("no teacher profile");
        Status(mine.Result).Should().Be(403);
        Message(mine.Result!).Should().NotContain("Student record not found");
    }

    // ── 5. Timetable ────────────────────────────────────────────────────────

    [Fact]
    public async Task TimetablePeriod_NeedsTheSubjectAllocatedToThatTeacherInThatClass_AndARealDay()
    {
        var c = NewCampus();
        var teacher = AddTeacher(c.Db);
        c.Db.ClassSubjects.Add(new ClassSubject { ClassRoomId = c.ClassA.Id, SubjectId = c.Maths.Id });
        await c.Db.SaveChangesAsync();
        var hod = AddUser(c.Db, "HOD");
        var ctl = new TimetableController(c.Db, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object) { ControllerContext = Context("HOD", hod.Id) };
        CreateTimetableEntryRequest Period(DayOfWeek day) => new(c.ClassA.Id, c.Maths.Id, teacher.Id, day, 1, "10:15", "11:15", "101");

        var notAllocated = await ctl.Create(Period(DayOfWeek.Monday));
        Allocate(c.Db, teacher, c.ClassA, c.Maths);
        var badDay = await ctl.Create(Period((DayOfWeek)9));
        var ok = await ctl.Create(Period(DayOfWeek.Monday));

        Message(notAllocated.Result!).Should().Contain("not allocated to teach this subject");
        Message(badDay.Result!).Should().Contain("valid day");
        ok.Result.Should().BeOfType<OkObjectResult>();
    }

    // ── 7. Notices ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ClassNotice_NeedsARealClass_AFutureExpiry_AndEchoesBoth()
    {
        var c = NewCampus();
        var hod = AddUser(c.Db, "HOD");
        var ctl = new NoticesController(c.Db, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object) { ControllerContext = Context("HOD", hod.Id) };
        var expiry = DateTime.UtcNow.Date.AddDays(5);

        var noClass = await ctl.Create(new CreateNoticeRequest("Trip", "Bus at 8", NoticeAudience.SpecificClass, Guid.NewGuid(), null, null, false));
        var past = await ctl.Create(new CreateNoticeRequest("Trip", "Bus at 8", NoticeAudience.All, null, DateTime.UtcNow.Date.AddDays(-1), null, false));
        var ok = await ctl.Create(new CreateNoticeRequest("Trip", "Bus at 8", NoticeAudience.SpecificClass, c.ClassA.Id, expiry, null, false));

        noClass.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(past.Result!).Should().Contain("past");
        var dto = (NoticeDto)((OkObjectResult)ok.Result!).Value!;
        dto.ExpiryDate.Should().Be(expiry);
        dto.TargetClassName.Should().Be(c.ClassA.FullName);
    }

    // ── 8 & 11. Exams and marks ─────────────────────────────────────────────

    private static ExamsController Exams(ApplicationDbContext db, string role, Guid? userId) =>
        new(db, new Mock<IAuditLogService>().Object, Current(role, userId).Object) { ControllerContext = Context(role, userId) };

    [Fact]
    public async Task CreateExam_RefusesZeroMaxMarks_AndSubjectDatesOutsideTheExam_AndAnswersLikeGet()
    {
        var c = NewCampus();
        var teacher = AddTeacher(c.Db);
        Allocate(c.Db, teacher, c.ClassA, c.Maths);
        c.Db.ClassSubjects.Add(new ClassSubject { ClassRoomId = c.ClassA.Id, SubjectId = c.Maths.Id });
        c.Db.SaveChanges();
        var hod = AddUser(c.Db, "HOD");
        var start = DateTime.UtcNow.Date.AddDays(10);
        CreateExamRequest Exam(decimal max, DateTime examDate) => new()
        {
            Name = "Mid term", Type = ExamType.MidTerm, ClassRoomId = c.ClassA.Id, StartDate = start, EndDate = start.AddDays(5),
            Subjects = new() { new AddExamSubjectRequest { SubjectId = c.Maths.Id, MaxMarks = max, PassMarks = 0, ExamDate = examDate } }
        };
        var ctl = Exams(c.Db, "HOD", hod.Id);

        var zero = await ctl.Create(Exam(0, start));
        var outside = await ctl.Create(Exam(100, start.AddDays(20)));
        var ok = await ctl.Create(Exam(100, start.AddDays(1)));

        Message(zero.Result!).Should().Contain("greater than zero");
        Message(outside.Result!).Should().Contain("between");
        var created = (ExamDto)((CreatedAtActionResult)ok.Result!).Value!;
        var fetched = (ExamDto)((OkObjectResult)(await ctl.GetExam(created.Id)).Result!).Value!;
        created.Subjects.Single().TeacherName.Should().Be("Ravi Joshi");
        created.Subjects.Single().TeacherName.Should().Be(fetched.Subjects.Single().TeacherName);
        created.Subjects.Single().CanCurrentUserEdit.Should().Be(fetched.Subjects.Single().CanCurrentUserEdit);
    }

    [Fact]
    public async Task Marks_ForAStudentOutsideTheClass_Are400NamingTheProblem()
    {
        var c = NewCampus();
        var teacher = AddTeacher(c.Db);
        Allocate(c.Db, teacher, c.ClassA, c.Maths);
        var inClass = AddStudent(c.Db, c.ClassA, "1");
        var elsewhere = AddStudent(c.Db, c.ClassB, "2");
        var exam = new Exam { Name = "Unit 1", ClassRoomId = c.ClassA.Id, AcademicYearId = c.Year.Id, StartDate = DateTime.UtcNow, EndDate = DateTime.UtcNow.AddDays(2) };
        var es = new ExamSubject { Exam = exam, SubjectId = c.Maths.Id, MaxMarks = 50, PassMarks = 20, ExamDate = DateTime.UtcNow };
        c.Db.AddRange(exam, es);
        await c.Db.SaveChangesAsync();
        var ctl = Exams(c.Db, "Teacher", teacher.UserId);

        var bad = await ctl.SaveMarks(exam.Id, new SaveMarksRequest(es.Id, new()
        {
            new SaveMarkItem(inClass.Id, 40, false, null),
            new SaveMarkItem(elsewhere.Id, 30, false, null)
        }));

        bad.Should().BeOfType<BadRequestObjectResult>();
        Message(bad).Should().Contain("not in this exam").And.Contain(elsewhere.Id.ToString());
        (await c.Db.ExamMarks.CountAsync()).Should().Be(0, "nothing is half-saved");
    }

    [Fact]
    public async Task Attendance_ForAStudentOutsideTheClass_Is400NamingTheProblem()
    {
        var c = NewCampus();
        var teacher = AddTeacher(c.Db);
        Allocate(c.Db, teacher, c.ClassA, c.Maths);
        var inClass = AddStudent(c.Db, c.ClassA, "1");
        var elsewhere = AddStudent(c.Db, c.ClassB, "2");
        var lecture = TestLectures.Today(c.Db, teacher.Id, c.ClassA.Id);
        var ctl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("Teacher", teacher.UserId).Object)
        { ControllerContext = Context("Teacher", teacher.UserId) };

        var result = await ctl.MarkAttendance(new BulkMarkAttendanceRequest(c.ClassA.Id, DateTime.UtcNow, new()
        {
            new MarkAttendanceItem(inClass.Id, AttendanceStatus.Present, null),
            new MarkAttendanceItem(elsewhere.Id, AttendanceStatus.Absent, null)
        }, lecture.Id));

        result.Should().BeOfType<BadRequestObjectResult>();
        Message(result).Should().Contain(elsewhere.Id.ToString());
        (await c.Db.Attendances.CountAsync()).Should().Be(0);
    }

    // ── 12. Attendance overview and summaries ───────────────────────────────

    [Fact]
    public async Task AttendanceOverview_ShowsOnlyTheCurrentYear_UnlessAnotherYearIsAsked()
    {
        var c = NewCampus();
        var oldYear = new AcademicYear { Name = "2024-2025", StartDate = new DateTime(2024, 6, 1), EndDate = new DateTime(2025, 5, 31), IsActive = false };
        var oldClass = new ClassRoom { Name = "Old CSE", Section = "A", AcademicYear = oldYear };
        c.Db.AddRange(oldYear, oldClass);
        await c.Db.SaveChangesAsync();
        var hod = AddUser(c.Db, "HOD");
        var ctl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object)
        { ControllerContext = Context("HOD", hod.Id) };

        var current = (List<ClassAttendanceOverviewDto>)((OkObjectResult)(await ctl.GetOverview(null)).Result!).Value!;
        var old = (List<ClassAttendanceOverviewDto>)((OkObjectResult)(await ctl.GetOverview(null, oldYear.Id)).Result!).Value!;

        current.Select(r => r.ClassRoomId).Should().BeEquivalentTo(new[] { c.ClassA.Id, c.ClassB.Id });
        current.Should().OnlyContain(r => r.AcademicYearName == "2026-2027");
        old.Should().ContainSingle(r => r.ClassRoomId == oldClass.Id);
    }

    [Fact]
    public async Task StudentWithNoAttendanceYet_HasNoPercentage_AndIsNotLow()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA);
        var hod = AddUser(c.Db, "HOD");
        var ctl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, Current("HOD", hod.Id).Object)
        { ControllerContext = Context("HOD", hod.Id) };

        var dto = (StudentAttendanceSummaryDto)((OkObjectResult)(await ctl.GetStudentSummary(s.Id)).Result!).Value!;

        dto.AttendancePercentage.Should().BeNull();
        dto.IsLowAttendance.Should().BeFalse();
    }

    [Fact]
    public void StudentBirthday_MustBeBeforeToday()
    {
        var validator = new InstitutionErp.Application.Validators.CreateStudentRequestValidator();
        CreateStudentRequest Born(DateTime dob) => new("A", "B", "a@b.com", null, null, "1", dob, Gender.Female, "A+", "Pune",
            Guid.NewGuid(), DateTime.UtcNow, null, null, null, null);
        var today = Born(DateTime.UtcNow.Date);
        var yesterday = Born(DateTime.UtcNow.Date.AddDays(-1));

        validator.Validate(today).IsValid.Should().BeFalse();
        validator.Validate(yesterday).IsValid.Should().BeTrue();
    }

    // ── 9. Old tokens after deactivation ────────────────────────────────────

    private static ClaimsPrincipal TokenIssuedAt(Guid userId, DateTimeOffset at, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new("iat", at.ToUnixTimeSeconds().ToString())
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public async Task Reactivation_DoesNotReviveATokenIssuedBeforeDeactivation()
    {
        var db = NewDb();
        var cache = NewCache();
        var hod = AddUser(db, "HOD");
        var staff = AddUser(db, "HOD");
        var oldToken = TokenIssuedAt(staff.Id, DateTimeOffset.UtcNow.AddMinutes(-5), "HOD");
        (await UserAccess.ValidateAsync(oldToken, db, cache)).Should().BeNull();

        await Users(db, hod.Id, cache).UpdateStatus(staff.Id, new UpdateUserStatusRequest(false));
        (await UserAccess.ValidateAsync(oldToken, db, cache)).Should().Be(UserAccess.RejectedMessage);

        await Users(db, hod.Id, cache).UpdateStatus(staff.Id, new UpdateUserStatusRequest(true));
        (await UserAccess.ValidateAsync(oldToken, db, cache)).Should().Be(UserAccess.StaleTokenMessage);
        (await UserAccess.ValidateAsync(TokenIssuedAt(staff.Id, DateTimeOffset.UtcNow.AddSeconds(1), "HOD"), db, cache))
            .Should().BeNull("signing in again after reactivation works");
        (await db.Users.Select(u => u.Id).ToListAsync()).Should().Contain(staff.Id, "no schema change: the stamp lives in app_settings");
    }

    [Fact]
    public void RealAccessTokens_CarryTheIssuedAtClaimTheCheckReads()
    {
        var options = new JwtOptions { Secret = "Round3TestSecretKeyThatIsLongEnough_123456!", Issuer = "i", Audience = "a", ExpiryMinutes = 5 };
        var token = new JwtTokenService(Options.Create(options)).GenerateAccessToken(new User { Email = "x@y.z", FirstName = "X" }, new[] { "HOD" });

        var result = new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "i",
            ValidAudience = "a",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Secret))
        }).GetAwaiter().GetResult();

        result.IsValid.Should().BeTrue();
        long.TryParse(result.ClaimsIdentity.FindFirst("iat")?.Value, out _).Should().BeTrue();
    }

    [Fact]
    public async Task RefreshingWhileDeactivated_SaysTheAccountIsInactive_NotTokenReuse()
    {
        var db = NewDb();
        var cache = NewCache();
        var hod = AddUser(db, "HOD");
        var staff = AddUser(db, "HOD");
        const string rawRefresh = "refresh-token-raw";
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawRefresh)));
        db.RefreshTokens.Add(new RefreshToken { UserId = staff.Id, TokenHash = hash, ExpiresAt = DateTime.UtcNow.AddDays(1) });
        await db.SaveChangesAsync();
        await Users(db, hod.Id, cache).UpdateStatus(staff.Id, new UpdateUserStatusRequest(false));

        var jwt = new Mock<IJwtTokenService>();
        jwt.Setup(j => j.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, staff.Id.ToString()) }, "test")));
        var auth = new AuthController(db, jwt.Object, new Mock<IPasswordHasher>().Object, Current("Anonymous").Object,
            new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, new Mock<ITotpService>().Object,
            Options.Create(new TotpOptions()), new Mock<IEmailOtpService>().Object, Options.Create(new EmailOtpOptions()),
            Options.Create(new AdminOptions()))
        { ControllerContext = Context("Anonymous") };

        var result = await auth.RefreshToken(new RefreshTokenRequest("access", rawRefresh));

        result.Result.Should().BeOfType<UnauthorizedObjectResult>();
        Message(result.Result!).Should().Contain("inactive").And.NotContain("reuse");
    }

    // ── 10. Fee heads ───────────────────────────────────────────────────────

    [Fact]
    public async Task FeeHeadNames_AreUniqueIgnoringCase()
    {
        var db = NewDb();
        var ctl = new FeeHeadsController(db, new Mock<IAuditLogService>().Object);

        (await ctl.Create(new CreateFeeHeadRequest("Tuition Fee", null, true))).Result.Should().BeOfType<OkObjectResult>();
        var dup = await ctl.Create(new CreateFeeHeadRequest("  tuition FEE ", null, true));

        dup.Result.Should().BeOfType<BadRequestObjectResult>();
        (await db.FeeHeads.CountAsync()).Should().Be(1);
    }

    // ── 13. TOTP clean-up ───────────────────────────────────────────────────

    [Fact]
    public async Task TotpCleanup_WorksOnTheInMemoryProvider()
    {
        var db = NewDb();
        var userId = Guid.NewGuid();
        db.LoginChallenges.Add(new LoginChallenge { UserId = userId, ExpiresAt = DateTime.UtcNow.AddMinutes(-1) });
        db.LoginChallenges.Add(new LoginChallenge { UserId = userId, ExpiresAt = DateTime.UtcNow.AddMinutes(10) });
        db.TrustedDevices.Add(new TrustedDevice { UserId = userId, TokenHash = "h", ExpiresAt = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();

        var (challenges, devices) = await TotpCleanupWorker.RemoveExpiredAsync(db, DateTime.UtcNow);

        (challenges, devices).Should().Be((1, 1));
        (await db.LoginChallenges.CountAsync()).Should().Be(1);
    }
}
