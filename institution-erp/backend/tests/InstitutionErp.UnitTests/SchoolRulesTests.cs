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

    [Fact]
    public async Task Attendance_CannotBeMarkedForAFutureDate_EvenByHod()
    {
        var c = NewCampus();
        var controller = new AttendanceController(c.Db, new Mock<INotificationSender>().Object, new Mock<IAuditLogService>().Object, User("HOD").Object);

        var result = await controller.MarkAttendance(new BulkMarkAttendanceRequest(c.ClassA.Id, DateTime.UtcNow.AddDays(2), new()));

        result.Should().BeOfType<BadRequestObjectResult>();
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
}
