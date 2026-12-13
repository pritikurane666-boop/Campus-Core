using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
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
/// Departments group classes: names are unique, a department with classes can't be deleted,
/// and classes can be created in or moved between departments.
/// </summary>
public class DepartmentTests
{
    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static DepartmentsController Departments(ApplicationDbContext db) =>
        new(db, new Mock<IAuditLogService>().Object);

    private static ClassesController Classes(ApplicationDbContext db)
    {
        var c = new ClassesController(db, new Mock<IAuditLogService>().Object, new Mock<ICurrentUserService>().Object);
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return c;
    }

    private static AcademicYear AddYear(ApplicationDbContext db)
    {
        var year = new AcademicYear { Name = "2026-2027", StartDate = DateTime.UtcNow.AddMonths(-3), EndDate = DateTime.UtcNow.AddMonths(9), IsActive = true };
        db.AcademicYears.Add(year);
        db.SaveChanges();
        return year;
    }

    private static async Task<DepartmentDto> CreateDept(ApplicationDbContext db, string name, string? code = null)
    {
        var result = await Departments(db).Create(new CreateDepartmentRequest(name, code));
        return (DepartmentDto)((OkObjectResult)result.Result!).Value!;
    }

    private static string Message(IActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value);

    [Fact]
    public async Task CreatingADepartment_SavesItTrimmedWithAnUppercaseCode()
    {
        var db = NewDb();

        var dto = await CreateDept(db, "  Computer Science ", "cse");

        dto.Name.Should().Be("Computer Science");
        dto.Code.Should().Be("CSE");
        dto.ClassCount.Should().Be(0);
        (await db.Departments.SingleAsync()).Name.Should().Be("Computer Science");
    }

    [Fact]
    public async Task RenamingADepartment_KeepsItsClasses()
    {
        var db = NewDb();
        var year = AddYear(db);
        var dept = await CreateDept(db, "Mech");
        await Classes(db).Create(new CreateClassRoomRequest("FY ME", "A", 60, year.Id, dept.Id));

        var result = await Departments(db).Update(dept.Id, new UpdateDepartmentRequest("Mechanical", "ME", "Workshops and design"));

        var updated = (DepartmentDto)((OkObjectResult)result.Result!).Value!;
        updated.Name.Should().Be("Mechanical");
        updated.Code.Should().Be("ME");
        updated.ClassCount.Should().Be(1);
    }

    [Fact]
    public async Task ADuplicateName_IsRefused_IgnoringCase_OnCreateAndRename()
    {
        var db = NewDb();
        await CreateDept(db, "Computer Science");
        var mech = await CreateDept(db, "Mechanical");

        var dupCreate = await Departments(db).Create(new CreateDepartmentRequest("computer science"));
        var dupRename = await Departments(db).Update(mech.Id, new UpdateDepartmentRequest("COMPUTER SCIENCE"));
        var sameNameAgain = await Departments(db).Update(mech.Id, new UpdateDepartmentRequest("mechanical"));

        dupCreate.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(dupCreate.Result!).Should().Contain("already exists");
        dupRename.Result.Should().BeOfType<BadRequestObjectResult>();
        sameNameAgain.Result.Should().BeOfType<OkObjectResult>("renaming a department to its own name in a different case is fine");
        (await db.Departments.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ADeletedDepartmentsName_CanBeUsedAgain()
    {
        var db = NewDb();
        var old = await CreateDept(db, "Civil");
        await Departments(db).Delete(old.Id);

        var again = await Departments(db).Create(new CreateDepartmentRequest("Civil"));

        again.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task ABlankName_IsRefused()
    {
        var db = NewDb();

        var result = await Departments(db).Create(new CreateDepartmentRequest("   "));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        new CreateDepartmentRequestValidator().Validate(new CreateDepartmentRequest("")).IsValid.Should().BeFalse();
        new CreateDepartmentRequestValidator().Validate(new CreateDepartmentRequest("Civil", "CE")).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task DeletingADepartmentThatStillHasClasses_IsRefused_UntilTheyAreGone()
    {
        var db = NewDb();
        var year = AddYear(db);
        var dept = await CreateDept(db, "Computer Science");
        var created = await Classes(db).Create(new CreateClassRoomRequest("SY CSE", "A", 60, year.Id, dept.Id));
        var classId = ((ClassRoomDto)((CreatedAtActionResult)created.Result!).Value!).Id;

        var refused = await Departments(db).Delete(dept.Id);

        refused.Should().BeOfType<BadRequestObjectResult>();
        Message(refused).Should().Contain("still has 1 class");
        (await db.Departments.CountAsync()).Should().Be(1);

        await Classes(db).Delete(classId);
        var allowed = await Departments(db).Delete(dept.Id);

        allowed.Should().BeOfType<OkObjectResult>();
        (await db.Departments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AClassCreatedInADepartment_ShowsTheDepartment_AndCountsTowardsIt()
    {
        var db = NewDb();
        var year = AddYear(db);
        var dept = await CreateDept(db, "Computer Science");

        var created = await Classes(db).Create(new CreateClassRoomRequest("SY CSE", "A", 60, year.Id, dept.Id));
        await Classes(db).Create(new CreateClassRoomRequest("FY Common", "A", 60, year.Id));

        var dto = (ClassRoomDto)((CreatedAtActionResult)created.Result!).Value!;
        dto.DepartmentId.Should().Be(dept.Id);
        dto.DepartmentName.Should().Be("Computer Science");

        var list = (List<ClassRoomDto>)((OkObjectResult)(await Classes(db).GetClasses()).Result!).Value!;
        list.Single(c => c.Name == "SY CSE").DepartmentName.Should().Be("Computer Science");
        list.Single(c => c.Name == "FY Common").DepartmentId.Should().BeNull("classes without a department still work");

        var depts = (List<DepartmentDto>)((OkObjectResult)(await Departments(db).GetDepartments()).Result!).Value!;
        depts.Single().ClassCount.Should().Be(1);
    }

    [Fact]
    public async Task AClassWithAnUnknownDepartment_IsRefused()
    {
        var db = NewDb();
        var year = AddYear(db);

        var result = await Classes(db).Create(new CreateClassRoomRequest("SY CSE", "A", 60, year.Id, Guid.NewGuid()));

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        Message(result.Result!).Should().Contain("department does not exist");
        (await db.Classes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AClassCanBeMovedBetweenDepartments_AndBackToUnassigned()
    {
        var db = NewDb();
        var year = AddYear(db);
        var cse = await CreateDept(db, "Computer Science");
        var it = await CreateDept(db, "Information Technology");
        var created = await Classes(db).Create(new CreateClassRoomRequest("SY CSE", "A", 60, year.Id, cse.Id));
        var classId = ((ClassRoomDto)((CreatedAtActionResult)created.Result!).Value!).Id;

        var moved = await Classes(db).Update(classId, new UpdateClassRoomRequest("SY IT", "A", 60, year.Id, it.Id));

        var dto = (ClassRoomDto)((OkObjectResult)moved.Result!).Value!;
        dto.DepartmentId.Should().Be(it.Id);
        dto.DepartmentName.Should().Be("Information Technology");
        var counts = ((List<DepartmentDto>)((OkObjectResult)(await Departments(db).GetDepartments()).Result!).Value!)
            .ToDictionary(d => d.Name, d => d.ClassCount);
        counts["Computer Science"].Should().Be(0);
        counts["Information Technology"].Should().Be(1);

        var unassigned = await Classes(db).Update(classId, new UpdateClassRoomRequest("SY IT", "A", 60, year.Id));

        ((ClassRoomDto)((OkObjectResult)unassigned.Result!).Value!).DepartmentId.Should().BeNull();
        (await db.Classes.SingleAsync()).DepartmentId.Should().BeNull();
    }
}
