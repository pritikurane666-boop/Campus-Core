using Microsoft.EntityFrameworkCore;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Domain.Enums;
using InstitutionErp.Infrastructure.Persistence;

namespace InstitutionErp.Api.Services;

/// <summary>
/// Which academic year is "current". Several years can be flagged active in older data,
/// so prefer the active year whose dates include today, then the latest active one.
/// </summary>
public static class AcademicCalendar
{
    public static async Task<AcademicYear?> CurrentYearAsync(ApplicationDbContext db)
    {
        var today = DateTime.UtcNow;
        var active = await db.AcademicYears.Where(y => y.IsActive).ToListAsync();
        return active.Where(y => y.StartDate <= today && y.EndDate >= today).OrderByDescending(y => y.StartDate).FirstOrDefault()
            ?? active.OrderByDescending(y => y.StartDate).FirstOrDefault();
    }
}

/// <summary>Sanity limits shared by the forms that take a date of birth.</summary>
public static class SchoolRules
{
    public static readonly DateTime EarliestBirthDate = new(1950, 1, 1);
}

/// <summary>Grade bands are looked up by their lower bound so no percentage falls between bands.</summary>
public static class Grading
{
    public static string? GradeFor(IEnumerable<GradeScale> scales, decimal percentage) =>
        scales.OrderByDescending(g => g.MinPercentage).FirstOrDefault(g => percentage >= g.MinPercentage)?.GradeLetter;

    /// <summary>Competition ranking: equal totals share a rank (1, 1, 3).</summary>
    public static int RankOf(IReadOnlyCollection<(Guid StudentId, decimal Total)> totals, Guid studentId)
    {
        var mine = totals.FirstOrDefault(t => t.StudentId == studentId);
        if (mine == default) return 0;
        return totals.Count(t => t.Total > mine.Total) + 1;
    }
}

/// <summary>
/// Keeps each student's fee rows in step with their class's fee plan:
/// one plan per class (the most recently saved one for the current academic year),
/// every plan item becomes one fee row, unpaid rows follow plan changes,
/// and unpaid rows that no longer belong to the plan are removed (soft delete).
/// Rows with any money paid are never altered or removed.
/// </summary>
public static class FeeAssignment
{
    /// <summary>
    /// Holder for one-off charges collected at the counter (lab, uniform...). It is never a class's
    /// fee plan, so nothing in it is billed to the whole class.
    /// </summary>
    public const string AdHocPlanName = "Ad-hoc charges";

    public static bool IsAdHoc(FeeStructure plan) => plan.Name == AdHocPlanName;

    public static async Task<FeeStructure?> PlanForClassAsync(ApplicationDbContext db, Guid classRoomId)
    {
        var plans = await db.FeeStructures
            .Include(f => f.Items)
            .Where(f => f.ClassRoomId == classRoomId && f.Name != AdHocPlanName)
            .ToListAsync();
        if (plans.Count == 0) return null;

        var year = await AcademicCalendar.CurrentYearAsync(db);
        var pool = year != null && plans.Any(p => p.AcademicYearId == year.Id)
            ? plans.Where(p => p.AcademicYearId == year.Id)
            : plans;
        return pool.OrderByDescending(p => p.UpdatedAt ?? p.CreatedAt).First();
    }

    public static async Task<FeeStructure> AdHocHolderAsync(ApplicationDbContext db, Guid classRoomId, Guid yearId)
    {
        var holder = db.FeeStructures.Local.FirstOrDefault(f => f.ClassRoomId == classRoomId && f.AcademicYearId == yearId && f.Name == AdHocPlanName)
            ?? await db.FeeStructures.Include(f => f.Items)
                .FirstOrDefaultAsync(f => f.ClassRoomId == classRoomId && f.AcademicYearId == yearId && f.Name == AdHocPlanName);
        if (holder == null)
        {
            holder = new FeeStructure
            {
                Name = AdHocPlanName,
                ClassRoomId = classRoomId,
                AcademicYearId = yearId,
                Frequency = FeeFrequency.OneTime,
                TotalAmount = 0
            };
            db.FeeStructures.Add(holder);
        }
        return holder;
    }

    /// <summary>
    /// Takes an item out of a fee plan. If any student has paid toward it, the item is moved to the
    /// class's one-off charges instead of being deleted, so those payments stay on the student's ledger.
    /// </summary>
    public static async Task RetireItemAsync(ApplicationDbContext db, FeeStructure plan, FeeStructureItem item)
    {
        var anyPaid = await db.StudentFees.AnyAsync(f => f.FeeStructureItemId == item.Id && f.PaidAmount > 0);
        if (!anyPaid)
        {
            item.IsDeleted = true;
            return;
        }
        var holder = await AdHocHolderAsync(db, plan.ClassRoomId, plan.AcademicYearId);
        item.FeeStructure = holder;
        item.FeeStructureId = holder.Id;
    }

    /// <summary>Creates an unpaid one-off fee row for a student, under the class's ad-hoc holder.</summary>
    public static async Task<StudentFee?> AddOneOffChargeAsync(ApplicationDbContext db, Student student, string headName, decimal amount)
    {
        headName = headName.Trim();
        var year = await AcademicCalendar.CurrentYearAsync(db);
        if (year == null || string.IsNullOrEmpty(headName) || amount <= 0) return null;

        var lower = headName.ToLower();
        var head = await db.FeeHeads.FirstOrDefaultAsync(h => h.Name.ToLower() == lower);
        if (head == null)
        {
            head = new FeeHead { Name = headName, Description = "One-off charge", IsMandatory = false };
            db.FeeHeads.Add(head);
        }

        var holder = await AdHocHolderAsync(db, student.ClassRoomId, year.Id);

        var item = holder.Items.FirstOrDefault(i => i.FeeHeadId == head.Id);
        if (item == null)
        {
            item = new FeeStructureItem { FeeStructure = holder, FeeHead = head, Amount = 0, DueDate = DateTime.UtcNow.Date };
            holder.Items.Add(item);
        }

        var fee = new StudentFee
        {
            StudentId = student.Id,
            FeeStructureItem = item,
            BaseAmount = amount,
            DueDate = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc),
            PaidAmount = 0,
            Status = PaymentStatus.Pending
        };
        db.StudentFees.Add(fee);
        await db.SaveChangesAsync();
        return fee;
    }

    public static async Task<int> SyncClassAsync(ApplicationDbContext db, Guid classRoomId)
    {
        var ids = await db.Students
            .Where(s => s.ClassRoomId == classRoomId && s.Status == StudentStatus.Active)
            .Select(s => s.Id)
            .ToListAsync();
        return await SyncStudentsAsync(db, ids);
    }

    /// <returns>Number of fee rows created, changed or removed.</returns>
    public static async Task<int> SyncStudentsAsync(ApplicationDbContext db, IEnumerable<Guid> studentIds)
    {
        var changes = 0;
        var planCache = new Dictionary<Guid, FeeStructure?>();

        foreach (var studentId in studentIds.Distinct())
        {
            var student = await db.Students.FirstOrDefaultAsync(s => s.Id == studentId);
            if (student == null || student.Status != StudentStatus.Active) continue;

            if (!planCache.TryGetValue(student.ClassRoomId, out var plan))
            {
                plan = await PlanForClassAsync(db, student.ClassRoomId);
                planCache[student.ClassRoomId] = plan;
            }

            var planItems = plan?.Items.Where(i => !i.IsDeleted).ToList() ?? new List<FeeStructureItem>();
            var planItemIds = planItems.Select(i => i.Id).ToHashSet();
            var rows = await db.StudentFees.Where(f => f.StudentId == studentId).ToListAsync();

            // Unpaid rows that are not part of the class plan (duplicate plans, removed items, old class)
            foreach (var row in rows.Where(r => r.PaidAmount == 0 && !planItemIds.Contains(r.FeeStructureItemId)))
            {
                row.IsDeleted = true;
                changes++;
            }

            // Keep one row per plan item; extra unpaid copies go
            foreach (var group in rows.Where(r => !r.IsDeleted && planItemIds.Contains(r.FeeStructureItemId)).GroupBy(r => r.FeeStructureItemId))
            {
                foreach (var extra in group.OrderByDescending(r => r.PaidAmount).Skip(1).Where(r => r.PaidAmount == 0))
                {
                    extra.IsDeleted = true;
                    changes++;
                }
            }

            foreach (var item in planItems)
            {
                var row = rows.Where(r => !r.IsDeleted && r.FeeStructureItemId == item.Id).OrderByDescending(r => r.PaidAmount).FirstOrDefault();
                var due = DateTime.SpecifyKind(item.DueDate, DateTimeKind.Utc);
                if (row == null)
                {
                    db.StudentFees.Add(new StudentFee
                    {
                        StudentId = studentId,
                        FeeStructureItemId = item.Id,
                        BaseAmount = item.Amount,
                        DueDate = due,
                        PaidAmount = 0,
                        Status = item.Amount > 0 ? PaymentStatus.Pending : PaymentStatus.Paid
                    });
                    changes++;
                }
                else if (row.PaidAmount == 0 && (row.BaseAmount != item.Amount || row.DueDate != due))
                {
                    row.BaseAmount = item.Amount;
                    row.DueDate = due;
                    row.Status = row.TotalPayable > 0 ? PaymentStatus.Pending : PaymentStatus.Paid;
                    changes++;
                }
            }
        }

        if (changes > 0) await db.SaveChangesAsync();
        return changes;
    }
}
