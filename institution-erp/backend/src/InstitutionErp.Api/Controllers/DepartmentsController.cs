using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.Api.Controllers;

/// <summary>
/// Departments group classes (e.g. "Computer Science" holds "SY CSE - A").
/// Everyone signed in can see them; only the HOD can change them.
/// </summary>
[ApiController]
[Route("api/v1/departments")]
[Authorize]
public class DepartmentsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditLogService _auditLogService;

    public DepartmentsController(ApplicationDbContext db, IAuditLogService auditLogService)
    {
        _db = db;
        _auditLogService = auditLogService;
    }

    [HttpGet]
    public async Task<ActionResult<List<DepartmentDto>>> GetDepartments()
    {
        var departments = await _db.Departments
            .OrderBy(d => d.Name)
            .Select(d => new DepartmentDto
            {
                Id = d.Id,
                Name = d.Name,
                Code = d.Code,
                Description = d.Description,
                ClassCount = d.Classes.Count(c => !c.IsDeleted)
            })
            .ToListAsync();

        return Ok(departments);
    }

    [HttpPost]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<DepartmentDto>> Create([FromBody] CreateDepartmentRequest request)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
            return BadRequest(new { message = "Department name is required." });

        if (await NameTakenAsync(name, null))
            return BadRequest(new { message = $"A department named \"{name}\" already exists." });

        var department = new Department
        {
            Name = name,
            Code = Clean(request.Code)?.ToUpperInvariant(),
            Description = Clean(request.Description)
        };

        _db.Departments.Add(department);
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("CreateDepartment", "Department", department.Id.ToString(), null, request);

        return Ok(ToDto(department, 0));
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<ActionResult<DepartmentDto>> Update(Guid id, [FromBody] UpdateDepartmentRequest request)
    {
        var department = await _db.Departments.FirstOrDefaultAsync(d => d.Id == id);
        if (department == null) return NotFound(new { message = "Department not found." });

        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
            return BadRequest(new { message = "Department name is required." });

        if (await NameTakenAsync(name, id))
            return BadRequest(new { message = $"A department named \"{name}\" already exists." });

        var old = new { department.Name, department.Code, department.Description };
        department.Name = name;
        department.Code = Clean(request.Code)?.ToUpperInvariant();
        department.Description = Clean(request.Description);

        await _db.SaveChangesAsync();
        await _auditLogService.LogAsync("UpdateDepartment", "Department", department.Id.ToString(), old, request);

        var classCount = await _db.Classes.CountAsync(c => c.DepartmentId == id);
        return Ok(ToDto(department, classCount));
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "HOD")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var department = await _db.Departments.FirstOrDefaultAsync(d => d.Id == id);
        if (department == null) return NotFound(new { message = "Department not found." });

        var classCount = await _db.Classes.CountAsync(c => c.DepartmentId == id);
        if (classCount > 0)
        {
            return BadRequest(new
            {
                message = $"Cannot delete \"{department.Name}\" because it still has {classCount} class{(classCount == 1 ? "" : "es")}. Move or delete those classes first."
            });
        }

        department.IsDeleted = true;
        await _db.SaveChangesAsync();

        await _auditLogService.LogAsync("DeleteDepartment", "Department", id.ToString());
        return Ok(new { message = "Department deleted successfully." });
    }

    private Task<bool> NameTakenAsync(string name, Guid? exceptId)
    {
        var lowered = name.ToLower();
        return _db.Departments.AnyAsync(d => d.Id != exceptId && d.Name.ToLower() == lowered);
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DepartmentDto ToDto(Department d, int classCount) => new()
    {
        Id = d.Id,
        Name = d.Name,
        Code = d.Code,
        Description = d.Description,
        ClassCount = classCount
    };
}
