using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
/// Business rules of the college: fee plans bill the right students, payments can't overpay,
/// grades and ranks are computed fairly, and dashboards never show someone else's data.
/// </summary>
public class SchoolRulesTests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed record Campus(ApplicationDbContext Db, AcademicYear Year, ClassRoom ClassA, ClassRoom ClassB, FeeHead Tuition, FeeHead Bus);

    private static Campus NewCampus()
    {
        var db = NewDb();
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var a = new ClassRoom { Name = "SY CSE", Section = "A", AcademicYear = year };
        var b = new ClassRoom { Name = "TY CSE", Section = "B", AcademicYear = year };
        var tuition = new FeeHead { Name = "Tuition Fee" };
        var bus = new FeeHead { Name = "Bus", IsMandatory = false };
        db.AddRange(year, a, b, tuition, bus);
        db.SaveChanges();
        return new Campus(db, year, a, b, tuition, bus);
    }

    private static Student AddStudent(ApplicationDbContext db, ClassRoom cls, string roll = "1", StudentStatus status = StudentStatus.Active)
    {
        var user = new User { Email = $"s{Guid.NewGuid():N}@example.com", FirstName = "Asha", LastName = "Patil", PasswordHash = "x", IsActive = true };
        var s = new Student { User = user, ClassRoomId = cls.Id, RollNumber = roll, StudentRegistrationNumber = "2026-CLS-" + roll, Status = status };
        db.Students.Add(s);
        db.SaveChanges();
        return s;
    }

    private static Mock<ICurrentUserService> User(string role, Guid? userId = null)
    {
        var m = new Mock<ICurrentUserService>();
        m.Setup(c => c.IsInRole(It.IsAny<string>())).Returns<string>(r => r == role);
        m.Setup(c => c.UserId).Returns(userId);
        m.Setup(c => c.Email).Returns("hod@example.com");
        return m;
    }

    private static FeeStructuresController PlansController(ApplicationDbContext db) =>
        new(db, new Mock<IAuditLogService>().Object);

    private static FeesController FeesController(ApplicationDbContext db, string role = "HOD", Guid? userId = null)
    {
        var seq = new Mock<ISequenceGenerator>();
        var n = 0;
        seq.Setup(s => s.NextFeeReceiptNumberAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => $"REC-{++n:0000}");
        var c = new FeesController(db, new Mock<IPdfService>().Object, new Mock<IPaymentGateway>().Object,
            new Mock<IAuditLogService>().Object, User(role, userId).Object, seq.Object);
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return c;
    }

    private static CreateFeeStructureRequest Plan(Campus c, Guid classId, params (FeeHead head, decimal amount)[] items) =>
        new("Annual Fees", c.Year.Id, classId, FeeFrequency.Yearly,
            items.Select(i => new CreateFeeStructureItemRequest(i.head.Id, i.amount, DateTime.UtcNow.AddDays(30))).ToList());

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);

    // ── Fee plans ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CreatingAPlan_BillsEveryActiveStudentInThatClassOnly()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var s2 = AddStudent(c.Db, c.ClassA, "2");
        var left = AddStudent(c.Db, c.ClassA, "3", StudentStatus.Inactive);
        var other = AddStudent(c.Db, c.ClassB, "4");

        var result = await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 40000), (c.Bus, 8000)));

        result.Result.Should().BeOfType<OkObjectResult>();
        var fees = await c.Db.StudentFees.ToListAsync();
        fees.Where(f => f.StudentId == s1.Id).Sum(f => f.BaseAmount).Should().Be(48000);
        fees.Where(f => f.StudentId == s2.Id).Should().HaveCount(2);
        fees.Should().NotContain(f => f.StudentId == left.Id || f.StudentId == other.Id);
    }

    [Fact]
    public async Task ASecondPlanForTheSameClassAndYear_IsRefused()
    {
        var c = NewCampus();
        await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 40000)));

        var second = await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 1)));

        second.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(second.Result!).Should().Contain("already has a fee plan");
    }

    [Fact]
    public async Task APlanWithUnknownClassOrFeeHead_IsRefused_InsteadOfGuessing()
    {
        var c = NewCampus();

        var noClass = await PlansController(c.Db).Create(Plan(c, Guid.Empty, (c.Tuition, 100)));
        var badHead = await PlansController(c.Db).Create(
            new CreateFeeStructureRequest("Annual Fees", c.Year.Id, c.ClassA.Id, FeeFrequency.Yearly,
                new() { new CreateFeeStructureItemRequest(Guid.Parse("00000000-0000-0000-0000-000000000002"), 500, DateTime.UtcNow) }));

        noClass.Result.Should().BeOfType<BadRequestObjectResult>();
        badHead.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.FeeStructures.CountAsync()).Should().Be(0);
        (await c.Db.FeeHeads.CountAsync()).Should().Be(2, "no fee heads are invented");
    }

    [Fact]
    public async Task ChangingAPlan_UpdatesUnpaidFees_ButNeverTouchesPaidOnes()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var s2 = AddStudent(c.Db, c.ClassA, "2");
        var created = (OkObjectResult)(await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 40000), (c.Bus, 8000)))).Result!;
        var planId = ((FeeStructureDto)created.Value!).Id;

        // s1 has paid part of the bus fee
        var s1Bus = await c.Db.StudentFees.Include(f => f.FeeStructureItem)
            .FirstAsync(f => f.StudentId == s1.Id && f.FeeStructureItem.FeeHeadId == c.Bus.Id);
        s1Bus.PaidAmount = 1000;
        await c.Db.SaveChangesAsync();

        // Tuition goes up; Bus is removed from the plan
        await PlansController(c.Db).Update(planId, Plan(c, c.ClassA.Id, (c.Tuition, 45000)));

        var fees = await c.Db.StudentFees.Include(f => f.FeeStructureItem).ToListAsync();
        fees.Single(f => f.StudentId == s2.Id).BaseAmount.Should().Be(45000, "s2's unpaid bus fee is gone and tuition follows the plan");
        fees.Where(f => f.StudentId == s1.Id).Should().HaveCount(2, "s1's part-paid bus fee stays on record");
        fees.Single(f => f.Id == s1Bus.Id).BaseAmount.Should().Be(8000);

        // ...and the student's own ledger still lists it, while the class plan no longer bills it
        var ledger = (List<StudentFeeDto>)((OkObjectResult)(await FeesController(c.Db).GetStudentFees(s1.Id)).Result!).Value!;
        ledger.Should().Contain(f => f.FeeHeadName == "Bus" && f.PaidAmount == 1000);
        var plan = await c.Db.FeeStructures.Include(f => f.Items).SingleAsync(f => f.Id == planId);
        plan.Items.Where(i => !i.IsDeleted).Should().ContainSingle(i => i.FeeHeadId == c.Tuition.Id);
    }

    [Fact]
    public async Task Sync_RemovesUnpaidDuplicateRows_LeftByOldDuplicatePlans()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA);
        // Old data: two plans for the same class, both billed
        var older = new FeeStructure { Name = "Old", ClassRoomId = c.ClassA.Id, AcademicYearId = c.Year.Id };
        older.Items.Add(new FeeStructureItem { FeeHead = c.Tuition, Amount = 500 });
        var newer = new FeeStructure { Name = "New", ClassRoomId = c.ClassA.Id, AcademicYearId = c.Year.Id };
        newer.Items.Add(new FeeStructureItem { FeeHead = c.Tuition, Amount = 600 });
        c.Db.Add(older);
        await c.Db.SaveChangesAsync();
        await Task.Delay(5);
        c.Db.Add(newer);
        await c.Db.SaveChangesAsync();
        foreach (var item in older.Items.Concat(newer.Items))
            c.Db.StudentFees.Add(new StudentFee { StudentId = s.Id, FeeStructureItemId = item.Id, BaseAmount = item.Amount });
        await c.Db.SaveChangesAsync();

        await FeeAssignment.SyncStudentsAsync(c.Db, new[] { s.Id });

        var fees = await c.Db.StudentFees.Where(f => f.StudentId == s.Id).ToListAsync();
        fees.Should().ContainSingle().Which.BaseAmount.Should().Be(600);
    }

    [Fact]
    public async Task StudentFees_ShowOnlyRealRows_NoMadeUpTuitionOrAmenities()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA);

        var result = await FeesController(c.Db).GetStudentFees(s.Id);

        ((List<StudentFeeDto>)((OkObjectResult)result.Result!).Value!).Should().BeEmpty();
    }

    // ── Payments ────────────────────────────────────────────────────────────

    private static async Task<(Campus c, Student s, StudentFee tuition, StudentFee bus)> CampusWithFees()
    {
        var c = NewCampus();
        var s = AddStudent(c.Db, c.ClassA);
        await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 40000), (c.Bus, 8000)));
        var fees = await c.Db.StudentFees.Include(f => f.FeeStructureItem).Where(f => f.StudentId == s.Id).ToListAsync();
        return (c, s, fees.Single(f => f.FeeStructureItem.FeeHeadId == c.Tuition.Id), fees.Single(f => f.FeeStructureItem.FeeHeadId == c.Bus.Id));
    }

    [Fact]
    public async Task CollectingTwoFeesTogether_GivesEachLineItsOwnReceiptNumber()
    {
        var (c, s, tuition, bus) = await CampusWithFees();

        var result = await FeesController(c.Db).RecordBulkPayment(new CollectBulkPaymentRequest
        {
            StudentId = s.Id,
            Mode = PaymentMode.Cash,
            Items = new() { new() { StudentFeeId = tuition.Id, Amount = 10000 }, new() { StudentFeeId = bus.Id, Amount = 8000 } }
        });

        var body = (BulkPaymentResponseDto)((OkObjectResult)result.Result!).Value!;
        body.TotalAmount.Should().Be(18000);
        body.Payments.Select(p => p.ReceiptNumber).Should().OnlyHaveUniqueItems();
        (await c.Db.StudentFees.FindAsync(bus.Id))!.Status.Should().Be(PaymentStatus.Paid);
        (await c.Db.StudentFees.FindAsync(tuition.Id))!.Status.Should().Be(PaymentStatus.Partial);
    }

    [Fact]
    public async Task Overpaying_OrPayingAPaidFee_IsRefused_AndNothingIsRecorded()
    {
        var (c, s, tuition, bus) = await CampusWithFees();
        var fees = FeesController(c.Db);

        var tooMuch = await fees.RecordBulkPayment(new CollectBulkPaymentRequest
        {
            StudentId = s.Id,
            Items = new() { new() { StudentFeeId = tuition.Id, Amount = 100 }, new() { StudentFeeId = bus.Id, Amount = 9000 } }
        });

        tooMuch.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.FeePayments.CountAsync()).Should().Be(0, "a bad line must not leave half a payment behind");

        await fees.RecordBulkPayment(new CollectBulkPaymentRequest { StudentId = s.Id, Items = new() { new() { StudentFeeId = bus.Id, Amount = 8000 } } });
        var again = await fees.RecordBulkPayment(new CollectBulkPaymentRequest { StudentId = s.Id, Items = new() { new() { StudentFeeId = bus.Id, Amount = 1 } } });
        again.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(again.Result!).Should().Contain("already fully paid");
    }

    [Fact]
    public async Task PayingAnotherStudentsFee_IsRefused()
    {
        var (c, _, tuition, _) = await CampusWithFees();
        var other = AddStudent(c.Db, c.ClassB, "9");

        var result = await FeesController(c.Db).RecordBulkPayment(new CollectBulkPaymentRequest
        {
            StudentId = other.Id,
            Items = new() { new() { StudentFeeId = tuition.Id, Amount = 100 } }
        });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task OneOffCharge_IsCollectedForThatStudent_WithoutBillingTheClass()
    {
        var (c, s, _, _) = await CampusWithFees();
        var classmate = AddStudent(c.Db, c.ClassA, "2");
        await FeeAssignment.SyncStudentsAsync(c.Db, new[] { classmate.Id });

        var result = await FeesController(c.Db).RecordBulkPayment(new CollectBulkPaymentRequest
        {
            StudentId = s.Id,
            Items = new() { new() { FeeHeadName = "Lab Coat", Amount = 350 } }
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        var labFee = await c.Db.StudentFees.Include(f => f.FeeStructureItem).ThenInclude(i => i.FeeHead)
            .SingleAsync(f => f.FeeStructureItem.FeeHead.Name == "Lab Coat");
        labFee.StudentId.Should().Be(s.Id);
        labFee.Status.Should().Be(PaymentStatus.Paid);

        await FeeAssignment.SyncClassAsync(c.Db, c.ClassA.Id);
        (await c.Db.StudentFees.CountAsync(f => f.StudentId == classmate.Id)).Should().Be(2, "the classmate only has the class plan");
        var plans = (List<FeeStructureDto>)((OkObjectResult)(await PlansController(c.Db).GetStructures(null)).Result!).Value!;
        plans.Should().ContainSingle("one-off charges are not shown as a class plan");
    }

    [Fact]
    public async Task OldPlaceholderFeeIds_AreNoLongerAcceptedAsPayments()
    {
        var (c, s, _, _) = await CampusWithFees();
        var fake = Guid.Parse($"11111111-1111-1111-1111-{s.Id.ToString().Substring(24)}");

        var result = await FeesController(c.Db).RecordPayment(new CollectPaymentRequest(fake, 500, PaymentMode.Cash, null, null));

        result.Result.Should().BeOfType<NotFoundObjectResult>();
        (await c.Db.FeeStructures.CountAsync()).Should().Be(1, "no 'Standard Institutional Fee Structure' is invented");
    }

    // ── Grades, ranks, calendar ─────────────────────────────────────────────

    private static readonly List<GradeScale> Scales = new()
    {
        new() { GradeLetter = "A+", MinPercentage = 90, MaxPercentage = 100 },
        new() { GradeLetter = "A", MinPercentage = 80, MaxPercentage = 89.99m },
        new() { GradeLetter = "D", MinPercentage = 35, MaxPercentage = 79.99m },
        new() { GradeLetter = "F", MinPercentage = 0, MaxPercentage = 34.99m },
    };

    [Theory]
    [InlineData(89.995, "A")]   // used to fall between bands and show "N/A"
    [InlineData(90, "A+")]
    [InlineData(34.999, "F")]
    [InlineData(35, "D")]
    public void Grade_HasNoGapsBetweenBands(double pct, string expected) =>
        Grading.GradeFor(Scales, (decimal)pct).Should().Be(expected);

    [Fact]
    public void EqualTotals_ShareARank()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), d = Guid.NewGuid();
        var totals = new List<(Guid, decimal)> { (a, 90), (b, 90), (d, 70) };

        Grading.RankOf(totals, a).Should().Be(1);
        Grading.RankOf(totals, b).Should().Be(1);
        Grading.RankOf(totals, d).Should().Be(3);
    }

    [Fact]
    public async Task CurrentYear_IsTheActiveYearCoveringToday_WhenSeveralAreFlaggedActive()
    {
        var db = NewDb();
        var past = new AcademicYear { Name = "2024-2025", StartDate = DateTime.UtcNow.AddYears(-2), EndDate = DateTime.UtcNow.AddYears(-1), IsActive = true };
        var now = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-2), EndDate = DateTime.UtcNow.AddMonths(10), IsActive = true };
        db.AddRange(past, now);
        await db.SaveChangesAsync();

        (await AcademicCalendar.CurrentYearAsync(db))!.Id.Should().Be(now.Id);
    }

    // ── Attendance & dashboards ─────────────────────────────────────────────

    private static AttendanceController AttendanceCtl(ApplicationDbContext db, string role, Guid? userId = null) =>
        new(db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, User(role, userId).Object);

    private static Teacher AddTeacher(ApplicationDbContext db, string code, ClassRoom? allocatedTo = null, TeacherStatus status = TeacherStatus.Active)
    {
        var user = new User { Email = $"t{Guid.NewGuid():N}@example.com", FirstName = "Ravi", LastName = code, PasswordHash = "x", IsActive = true };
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

    private static BulkMarkAttendanceRequest Roll(Guid classId, DateTime date, TimetableEntry lecture, params (Student s, AttendanceStatus st)[] rows) =>
        new(classId, date, rows.Select(r => new MarkAttendanceItem(r.s.Id, r.st, null)).ToList(), lecture.Id);

    [Fact]
    public async Task Attendance_CannotBeMarkedForAFutureDate_EvenByAnAllocatedTeacher()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var teacher = AddTeacher(c.Db, "T1", c.ClassA);

        var result = await AttendanceCtl(c.Db, "Teacher", teacher.UserId)
            .MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow.AddDays(2), new TimetableEntry(), (s1, AttendanceStatus.Present)));

        result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.Attendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Hod_CannotMarkStudentAttendance_GetsAClear403()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");

        var result = await AttendanceCtl(c.Db, "HOD").MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow, new TimetableEntry(), (s1, AttendanceStatus.Present)));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        Message(result).Should().Contain("only teachers mark it");
        (await c.Db.Attendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AllocatedTeacher_CanMarkToday_ButNotAPastDay()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var s2 = AddStudent(c.Db, c.ClassA, "2");
        var teacher = AddTeacher(c.Db, "T1", c.ClassA);
        var lecture = TestLectures.Today(c.Db, teacher.Id, c.ClassA.Id);
        var ctl = AttendanceCtl(c.Db, "Teacher", teacher.UserId);

        var today = await ctl.MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow, lecture, (s1, AttendanceStatus.Present), (s2, AttendanceStatus.Absent)));
        var yesterday = await ctl.MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow.AddDays(-1), lecture, (s1, AttendanceStatus.Present)));

        today.Should().BeOfType<OkObjectResult>();
        yesterday.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.Attendances.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task UnallocatedTeacher_CannotMarkAnotherClass()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var teacher = AddTeacher(c.Db, "T1", c.ClassB);
        var other = AddTeacher(c.Db, "T2", c.ClassA);
        var othersLecture = TestLectures.Today(c.Db, other.Id, c.ClassA.Id);

        var result = await AttendanceCtl(c.Db, "Teacher", teacher.UserId)
            .MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow, othersLecture, (s1, AttendanceStatus.Present)));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await c.Db.Attendances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task HodOverview_ShowsEveryClassWithCorrectNumbers_AndWhoMarkedIt()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        var s2 = AddStudent(c.Db, c.ClassA, "2");
        var s3 = AddStudent(c.Db, c.ClassA, "3");
        var s4 = AddStudent(c.Db, c.ClassA, "4");
        AddStudent(c.Db, c.ClassA, "5", StudentStatus.Inactive);
        AddStudent(c.Db, c.ClassB, "6");
        var teacher = AddTeacher(c.Db, "T1", c.ClassA);
        var teacherUser = await c.Db.Users.FirstAsync(u => u.Id == teacher.UserId);
        var teacherUserMock = User("Teacher", teacher.UserId);
        teacherUserMock.Setup(m => m.Email).Returns(teacherUser.Email);
        var teacherCtl = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, teacherUserMock.Object);
        var lecture = TestLectures.Today(c.Db, teacher.Id, c.ClassA.Id, 1, "Physics");
        TestLectures.Today(c.Db, teacher.Id, c.ClassA.Id, 2, "Chemistry");
        await teacherCtl.MarkAttendance(Roll(c.ClassA.Id, DateTime.UtcNow, lecture,
            (s1, AttendanceStatus.Present), (s2, AttendanceStatus.Absent), (s3, AttendanceStatus.Late), (s4, AttendanceStatus.Leave)));

        var result = await AttendanceCtl(c.Db, "HOD").GetOverview(DateTime.UtcNow);
        var rows = (List<ClassAttendanceOverviewDto>)((OkObjectResult)result.Result!).Value!;

        rows.Should().HaveCount(2);
        var a = rows.Single(r => r.ClassRoomId == c.ClassA.Id);
        a.TotalStudents.Should().Be(4, "the inactive student is not counted");
        a.IsMarked.Should().BeTrue();
        (a.PresentCount, a.AbsentCount, a.LateCount, a.LeaveCount).Should().Be((1, 1, 1, 1));
        a.PresentPercentage.Should().Be(50.0m, "present + late out of four marked");
        a.MarkedBy.Should().Be("Ravi T1");
        (a.LecturesScheduled, a.LecturesMarked).Should().Be((2, 1), "two lectures today, one marked");
        a.Lectures.Select(l => (l.PeriodNumber, l.SubjectName, l.IsMarked)).Should().Equal((1, "Physics", true), (2, "Chemistry", false));
        a.Lectures[0].TeacherName.Should().Be("Ravi T1");

        var b = rows.Single(r => r.ClassRoomId == c.ClassB.Id);
        b.IsMarked.Should().BeFalse();
        b.TotalStudents.Should().Be(1);
        (b.PresentCount, b.PresentPercentage, b.MarkedBy).Should().Be((0, 0m, (string?)null));
    }

    [Fact]
    public async Task Hod_CanOpenAnyClassSheet_AndAnUnmarkedDayShowsNoInventedPresents()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA, "1");
        AddStudent(c.Db, c.ClassA, "2");

        var result = await AttendanceCtl(c.Db, "HOD").GetClassAttendance(c.ClassA.Id, DateTime.UtcNow);
        var sheet = (ClassAttendanceSummaryDto)((OkObjectResult)result.Result!).Value!;

        sheet.IsMarked.Should().BeFalse();
        sheet.TotalStudents.Should().Be(2);
        sheet.PresentCount.Should().Be(0);
        sheet.Records.Should().HaveCount(2);
    }

    [Fact]
    public async Task Hod_CanSeeAStudentsAttendanceSummary()
    {
        var c = NewCampus();
        var s1 = AddStudent(c.Db, c.ClassA, "1");
        c.Db.Attendances.AddRange(
            new Attendance { StudentId = s1.Id, ClassRoomId = c.ClassA.Id, Date = DateTime.UtcNow.Date.AddDays(-2), Status = AttendanceStatus.Present },
            new Attendance { StudentId = s1.Id, ClassRoomId = c.ClassA.Id, Date = DateTime.UtcNow.Date.AddDays(-1), Status = AttendanceStatus.Absent });
        await c.Db.SaveChangesAsync();

        var result = await AttendanceCtl(c.Db, "HOD").GetStudentSummary(s1.Id);
        var summary = (StudentAttendanceSummaryDto)((OkObjectResult)result.Result!).Value!;

        (summary.TotalDays, summary.PresentDays, summary.AbsentDays, summary.AttendancePercentage).Should().Be((2, 1, 1, 50.0m));
    }

    [Fact]
    public async Task HodTeacherAttendance_ShowsEveryTeacherForTheDay_AndARangeSummary()
    {
        var c = NewCampus();
        var t1 = AddTeacher(c.Db, "T1");
        var t2 = AddTeacher(c.Db, "T2");
        AddTeacher(c.Db, "T3", status: TeacherStatus.Resigned);
        var today = DateTime.UtcNow.Date;
        c.Db.TeacherAttendances.AddRange(
            new TeacherAttendance { TeacherId = t1.Id, Date = today, Status = AttendanceStatus.Present },
            new TeacherAttendance { TeacherId = t1.Id, Date = today.AddDays(-1), Status = AttendanceStatus.Absent },
            new TeacherAttendance { TeacherId = t1.Id, Date = today.AddDays(-2), Status = AttendanceStatus.Late },
            new TeacherAttendance { TeacherId = t1.Id, Date = today.AddDays(-3), Status = AttendanceStatus.Leave },
            new TeacherAttendance { TeacherId = t1.Id, Date = today.AddDays(-60), Status = AttendanceStatus.Absent });
        await c.Db.SaveChangesAsync();
        var ctl = new TeacherAttendanceController(c.Db, new Mock<IAuditLogService>().Object);

        var day = (List<TeacherDayAttendanceDto>)((OkObjectResult)(await ctl.GetDay(today)).Result!).Value!;
        var summary = (List<TeacherAttendanceSummaryDto>)((OkObjectResult)(await ctl.GetSummary(today.AddDays(-6), today)).Result!).Value!;

        day.Select(d => d.EmployeeCode).Should().Equal("T1", "T2");
        day.Single(d => d.TeacherId == t1.Id).Status.Should().Be(AttendanceStatus.Present);
        day.Single(d => d.TeacherId == t2.Id).Status.Should().BeNull("not marked is not the same as present");

        var s1 = summary.Single(s => s.TeacherId == t1.Id);
        (s1.MarkedDays, s1.PresentDays, s1.AbsentDays, s1.LateDays, s1.LeaveDays).Should().Be((4, 1, 1, 1, 1));
        s1.AttendancePercentage.Should().Be(50.0m);
        summary.Single(s => s.TeacherId == t2.Id).MarkedDays.Should().Be(0);
    }

    [Fact]
    public async Task StudentWithoutAProfile_GetsNotFound_NotAnotherStudentsDashboard()
    {
        var c = NewCampus();
        AddStudent(c.Db, c.ClassA, "1"); // someone else's record exists
        var controller = new DashboardController(c.Db, User("Student", Guid.NewGuid()).Object, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

        var result = await controller.GetStudentDashboard(null);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task PendingDues_CountOnlyActiveStudents_AndAreZeroWhenNothingIsOwed()
    {
        var c = NewCampus();
        var controller = FeesController(c.Db);

        var empty = (FeeCollectionSummaryDto)((OkObjectResult)(await controller.GetCollectionSummary()).Result!).Value!;
        AddStudent(c.Db, c.ClassA, "1");
        var gone = AddStudent(c.Db, c.ClassA, "2");
        await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 1000)));
        gone.Status = StudentStatus.Inactive;
        await c.Db.SaveChangesAsync();

        var summary = (FeeCollectionSummaryDto)((OkObjectResult)(await controller.GetCollectionSummary()).Result!).Value!;

        empty.TotalPendingDues.Should().Be(0, "no invented students x 1500");
        summary.TotalPendingDues.Should().Be(1000, "the student who left is not counted");
    }

    [Fact]
    public void EmailLinks_PointToTheLiveSite_NotABarePath()
    {
        var html = "<a href=\"/login\">Sign in</a> <a href='/reset-password?t=1'>Reset</a> <a href=\"https://x.com/a\">x</a> <a href=\"//cdn/x\">c</a>";

        var result = InstitutionErp.Infrastructure.Notifications.NotificationSender.AbsolutizeLinks(html, "https://campuscore-one.vercel.app/");

        result.Should().Contain("href=\"https://campuscore-one.vercel.app/login\"");
        result.Should().Contain("href='https://campuscore-one.vercel.app/reset-password?t=1'");
        result.Should().Contain("href=\"https://x.com/a\"").And.Contain("href=\"//cdn/x\"");
    }

    // ── Dashboard headcounts ────────────────────────────────────────────────

    private static Teacher AddStaffTeacher(ApplicationDbContext db, string code, TeacherStatus status = TeacherStatus.Active, bool userActive = true)
    {
        var user = new User { Email = $"t{Guid.NewGuid():N}@example.com", FirstName = "Ravi", LastName = code, PasswordHash = "x", IsActive = userActive };
        var t = new Teacher { User = user, EmployeeCode = code, Status = status };
        db.Teachers.Add(t);
        db.SaveChanges();
        return t;
    }

    private static Microsoft.Extensions.Caching.Memory.MemoryCache NewCache() =>
        new(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

    private static async Task<AdminDashboardDto> AdminDashboard(ApplicationDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache cache) =>
        (AdminDashboardDto)((OkObjectResult)(await new DashboardController(db, User("HOD").Object, cache).GetAdminDashboard()).Result!).Value!;

    [Fact]
    public async Task Dashboard_CountsOnlyTeachersAndStudentsTheListsShow()
    {
        var c = NewCampus();
        AddStaffTeacher(c.Db, "TCH-001");
        var userGone = AddStaffTeacher(c.Db, "TCH-002");
        AddStaffTeacher(c.Db, "TCH-003", userActive: false);
        AddStaffTeacher(c.Db, "TCH-004", TeacherStatus.Resigned);
        userGone.User.IsDeleted = true; // account deleted, profile row left behind
        AddStudent(c.Db, c.ClassA, "1");
        var studentGone = AddStudent(c.Db, c.ClassA, "2");
        studentGone.User.IsDeleted = true;
        AddStudent(c.Db, c.ClassB, "3", StudentStatus.Inactive);
        await c.Db.SaveChangesAsync();

        var dto = await AdminDashboard(c.Db, NewCache());

        // Totals match the default Teachers / Students lists: only a deleted account drops out; a disabled login,
        // a resigned teacher or an inactive student still appears in those lists, so they are counted too.
        dto.TotalTeachers.Should().Be(3, "only the teacher whose account was deleted is missing from the Teachers list");
        dto.TotalStudents.Should().Be(2, "only the student whose account was deleted is missing from the Students list");
        dto.ClassWiseStrength.Single(x => x.ClassName == c.ClassA.FullName).StudentCount.Should().Be(1);
    }

    [Fact]
    public async Task DeletingAnAccount_RefreshesTheCachedDashboard()
    {
        var c = NewCampus();
        var cache = NewCache();
        var hod = AddHod(c.Db);
        var teacher = AddStaffTeacher(c.Db, "TCH-001");
        (await AdminDashboard(c.Db, cache)).TotalTeachers.Should().Be(1);

        var result = await UsersController(c.Db, hod.Id, cache).DeleteUser(teacher.UserId);

        result.Should().BeOfType<OkObjectResult>();
        (await AdminDashboard(c.Db, cache)).TotalTeachers.Should().Be(0, "the 45s cache is cleared, not served stale");
    }

    // ── Staff & roles ───────────────────────────────────────────────────────

    private static User AddHod(ApplicationDbContext db, bool alsoTeacher = false)
    {
        Role RoleNamed(string name) => db.Roles.Local.FirstOrDefault(r => r.Name == name)
            ?? db.Roles.FirstOrDefault(r => r.Name == name)
            ?? db.Roles.Add(new Role { Name = name }).Entity;
        var user = new User { Email = $"h{Guid.NewGuid():N}@example.com", FirstName = "Head", LastName = "OfDept", PasswordHash = "x", IsActive = true };
        user.UserRoles.Add(new UserRole { Role = RoleNamed("HOD") });
        if (alsoTeacher) user.UserRoles.Add(new UserRole { Role = RoleNamed("Teacher") });
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private static UsersController UsersController(ApplicationDbContext db, Guid currentUserId, Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null) =>
        new(db, new Mock<IPasswordHasher>().Object, new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object, User("HOD", currentUserId).Object, cache ?? NewCache());

    [Fact]
    public async Task DeletingATeachersAccount_SoftDeletesUserAndProfile_AndRevokesSessions()
    {
        var c = NewCampus();
        var hod = AddHod(c.Db);
        var teacher = AddStaffTeacher(c.Db, "TCH-001");
        c.Db.TeacherAllocations.Add(new TeacherAllocation { TeacherId = teacher.Id, ClassRoomId = c.ClassA.Id, SubjectId = Guid.NewGuid() });
        c.Db.RefreshTokens.Add(new RefreshToken { UserId = teacher.UserId, TokenHash = "h", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        c.Db.TrustedDevices.Add(new TrustedDevice { UserId = teacher.UserId, TokenHash = "d", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        await c.Db.SaveChangesAsync();

        var result = await UsersController(c.Db, hod.Id).DeleteUser(teacher.UserId);

        result.Should().BeOfType<OkObjectResult>();
        var user = await c.Db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == teacher.UserId);
        user.IsDeleted.Should().BeTrue();
        user.IsActive.Should().BeFalse();
        (await c.Db.Teachers.IgnoreQueryFilters().SingleAsync(t => t.Id == teacher.Id)).IsDeleted.Should().BeTrue();
        (await c.Db.TeacherAllocations.CountAsync()).Should().Be(0);
        (await c.Db.RefreshTokens.IgnoreQueryFilters().SingleAsync()).IsRevoked.Should().BeTrue();
        (await c.Db.TrustedDevices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DeletingAStudentsAccount_AlsoDeletesTheStudentProfile()
    {
        var c = NewCampus();
        var hod = AddHod(c.Db);
        var student = AddStudent(c.Db, c.ClassA, "1");

        var result = await UsersController(c.Db, hod.Id).DeleteUser(student.UserId);

        result.Should().BeOfType<OkObjectResult>();
        (await c.Db.Students.CountAsync()).Should().Be(0);
        (await c.Db.Students.IgnoreQueryFilters().SingleAsync()).IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task AnHod_CannotDeleteThemselves_OrTheLastActiveHod()
    {
        var c = NewCampus();
        var me = AddHod(c.Db);
        var other = AddHod(c.Db);

        var self = await UsersController(c.Db, me.Id).DeleteUser(me.Id);
        self.Should().BeOfType<BadRequestObjectResult>();
        Message(self).Should().Contain("your own account");

        (await UsersController(c.Db, me.Id).DeleteUser(other.Id)).Should().BeOfType<OkObjectResult>();

        // Only "me" is left; a session of the now-deleted account must not be able to remove the last HOD.
        var last = await UsersController(c.Db, other.Id).DeleteUser(me.Id);
        last.Should().BeOfType<BadRequestObjectResult>();
        Message(last).Should().Contain("last active HOD");
        (await c.Db.Users.SingleAsync(u => u.Id == me.Id)).IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task RemovingRoles_RefusesEmptyList_LastHod_AndYourOwnHodRole()
    {
        var c = NewCampus();
        var me = AddHod(c.Db, alsoTeacher: true);
        var other = AddHod(c.Db, alsoTeacher: true);
        var controller = UsersController(c.Db, me.Id);

        var empty = await controller.UpdateRoles(other.Id, new UpdateUserRolesRequest(new List<string>()));
        empty.Should().BeOfType<BadRequestObjectResult>();

        var own = await controller.UpdateRoles(me.Id, new UpdateUserRolesRequest(new List<string> { "Teacher" }));
        own.Should().BeOfType<BadRequestObjectResult>();
        Message(own).Should().Contain("your own account");

        // Removing HOD from the other account is fine while "me" is still an HOD...
        (await controller.UpdateRoles(other.Id, new UpdateUserRolesRequest(new List<string> { "Teacher" }))).Should().BeOfType<OkObjectResult>();

        // ...but nobody can then strip the last HOD.
        var last = await UsersController(c.Db, other.Id).UpdateRoles(me.Id, new UpdateUserRolesRequest(new List<string> { "Teacher" }));
        last.Should().BeOfType<BadRequestObjectResult>();
        Message(last).Should().Contain("last active HOD");

        // Removing a non-HOD role is still allowed.
        (await controller.UpdateRoles(me.Id, new UpdateUserRolesRequest(new List<string> { "HOD" }))).Should().BeOfType<OkObjectResult>();
    }

    // ── Fee plan for all classes ────────────────────────────────────────────

    private static CreateFeeStructureForAllClassesRequest PlanForAll(Campus c, params (FeeHead head, decimal amount)[] items) =>
        new("Annual Fees", c.Year.Id, FeeFrequency.Yearly,
            items.Select(i => new CreateFeeStructureItemRequest(i.head.Id, i.amount, DateTime.UtcNow.AddDays(30))).ToList());

    [Fact]
    public async Task APlanForAllClasses_CreatesOnePlanPerClass_AndBillsTheirStudents()
    {
        var c = NewCampus();
        var a = AddStudent(c.Db, c.ClassA, "1");
        var b = AddStudent(c.Db, c.ClassB, "2");

        var result = await PlansController(c.Db).CreateForAllClasses(PlanForAll(c, (c.Tuition, 30000)));

        var summary = (AllClassesFeePlanResultDto)((OkObjectResult)result.Result!).Value!;
        summary.Created.Should().BeEquivalentTo(new[] { c.ClassA.FullName, c.ClassB.FullName });
        summary.Skipped.Should().BeEmpty();
        (await c.Db.FeeStructures.CountAsync()).Should().Be(2);
        (await c.Db.StudentFees.SingleAsync(f => f.StudentId == a.Id)).BaseAmount.Should().Be(30000);
        (await c.Db.StudentFees.SingleAsync(f => f.StudentId == b.Id)).BaseAmount.Should().Be(30000);
    }

    [Fact]
    public async Task APlanForAllClasses_SkipsClassesThatAlreadyHaveAPlan_WithoutOverwriting()
    {
        var c = NewCampus();
        var a = AddStudent(c.Db, c.ClassA, "1");
        var b = AddStudent(c.Db, c.ClassB, "2");
        await PlansController(c.Db).Create(Plan(c, c.ClassA.Id, (c.Tuition, 40000)));

        var result = await PlansController(c.Db).CreateForAllClasses(PlanForAll(c, (c.Tuition, 30000)));

        var summary = (AllClassesFeePlanResultDto)((OkObjectResult)result.Result!).Value!;
        summary.Created.Should().Equal(c.ClassB.FullName);
        summary.Skipped.Should().ContainSingle(s => s.Class == c.ClassA.FullName && s.Reason.Contains("Already has a fee plan"));
        (await c.Db.StudentFees.SingleAsync(f => f.StudentId == a.Id)).BaseAmount.Should().Be(40000, "the existing plan is kept");
        (await c.Db.StudentFees.SingleAsync(f => f.StudentId == b.Id)).BaseAmount.Should().Be(30000);
        (await c.Db.FeeStructures.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task APlanForAllClasses_WithABadPlan_CreatesNothing()
    {
        var c = NewCampus();

        var result = await PlansController(c.Db).CreateForAllClasses(
            new CreateFeeStructureForAllClassesRequest("Annual Fees", c.Year.Id, FeeFrequency.Yearly, new()));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await c.Db.FeeStructures.CountAsync()).Should().Be(0);
    }
}
