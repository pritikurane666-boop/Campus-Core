using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;
using InstitutionErp.Api.Controllers;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Application.Validators;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.UnitTests;

/// <summary>
/// "Schedule exam" sends only a name, type, class and dates: the exam takes the class's academic year
/// and every subject linked to the class.
/// </summary>
public class ExamScheduleTests
{
    private static (ApplicationDbContext db, AcademicYear year, ClassRoom cls) NewSetup()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        var cls = new ClassRoom { Name = "SY", Section = "A", AcademicYear = year };
        db.AddRange(year, cls);
        db.SaveChanges();
        return (db, year, cls);
    }

    private static ExamsController Ctl(ApplicationDbContext db)
    {
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.IsInRole(It.IsAny<string>())).Returns<string>(r => r == "HOD");
        return new ExamsController(db, new Mock<IAuditLogService>().Object, user.Object);
    }

    /// <summary>Exactly what the Schedule exam form sends.</summary>
    private static CreateExamRequest FromTheForm(Guid classId) => new()
    {
        Name = "Mid term",
        ExamType = "MidTerm",
        ClassRoomId = classId,
        StartDate = DateTime.UtcNow.Date.AddDays(10),
        EndDate = DateTime.UtcNow.Date.AddDays(11)
    };

    [Fact]
    public void TheFormsRequest_PassesValidation()
    {
        var result = new CreateExamRequestValidator().Validate(FromTheForm(Guid.NewGuid()));

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
    }

    [Fact]
    public void AnEndDateBeforeTheStart_IsStillRefused()
    {
        var req = FromTheForm(Guid.NewGuid());
        req.EndDate = req.StartDate.AddDays(-1);

        new CreateExamRequestValidator().Validate(req).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task TheExam_TakesTheClassYear_AndEveryLinkedSubject_WithinItsDates()
    {
        var (db, year, cls) = NewSetup();
        var subjects = new[] { "Maths", "Physics", "Chemistry" }.Select(n => new Subject { Name = n, Code = n[..3] }).ToList();
        db.Subjects.AddRange(subjects);
        db.Subjects.Add(new Subject { Name = "Biology", Code = "BIO" }); // not linked to this class
        db.ClassSubjects.AddRange(subjects.Select(s => new ClassSubject { ClassRoomId = cls.Id, Subject = s }));
        db.SaveChanges();
        var req = FromTheForm(cls.Id);

        var result = await Ctl(db).Create(req);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        var exam = await db.Exams.Include(e => e.ExamSubjects).SingleAsync();
        exam.AcademicYearId.Should().Be(year.Id);
        exam.ExamSubjects.Select(es => es.SubjectId).Should().BeEquivalentTo(subjects.Select(s => s.Id), "only the class's own subjects");
        exam.ExamSubjects.Should().OnlyContain(es => es.ExamDate >= exam.StartDate && es.ExamDate <= exam.EndDate);
    }

    [Fact]
    public async Task AClassWithNoSubjects_IsToldToAddThemFirst()
    {
        var (db, _, cls) = NewSetup();
        db.Subjects.Add(new Subject { Name = "Biology", Code = "BIO" });
        db.SaveChanges();

        var result = await Ctl(db).Create(FromTheForm(cls.Id));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        System.Text.Json.JsonSerializer.Serialize(((BadRequestObjectResult)result.Result!).Value).Should().Contain("no subjects yet");
        (await db.Exams.CountAsync()).Should().Be(0);
    }
}
