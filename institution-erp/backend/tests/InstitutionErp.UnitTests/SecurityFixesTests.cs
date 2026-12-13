using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using InstitutionErp.Api.Controllers;
using InstitutionErp.Application.Common.Configuration;
using InstitutionErp.Application.Common.Interfaces;
using InstitutionErp.Application.DTOs;
using InstitutionErp.Domain.Entities;
using InstitutionErp.Infrastructure.Auth;
using InstitutionErp.Infrastructure.Persistence;
using InstitutionErp.Infrastructure.Seeding;

namespace InstitutionErp.UnitTests;

/// <summary>
/// Covers the December 2026 audit fixes: no readable copies of users' own passwords,
/// no account probing through the login form, no hard-coded 2FA exemption for HOD,
/// and tighter access to class rosters and teacher attendance.
/// </summary>
public class SecurityFixesTests
{
    private const string Password = "Correct#Pass1";
    private readonly PasswordHasher _hasher = new();

    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private User AddUser(ApplicationDbContext db, string role, Action<User>? tweak = null)
    {
        var r = db.Roles.Local.FirstOrDefault(x => x.Name == role) ?? db.Roles.Add(new Role { Name = role }).Entity;
        var user = new User
        {
            Email = $"{role.ToLower()}-{Guid.NewGuid():N}@example.com",
            FirstName = "Rahul",
            LastName = "Test",
            PasswordHash = _hasher.HashPassword(Password),
            IsActive = true
        };
        user.UserRoles.Add(new UserRole { Role = r });
        tweak?.Invoke(user);
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    private AuthController NewAuth(ApplicationDbContext db, Guid? currentUserId = null, string otpRoles = "Teacher,Student")
    {
        var jwt = new Mock<IJwtTokenService>();
        jwt.Setup(j => j.GenerateAccessToken(It.IsAny<User>(), It.IsAny<IEnumerable<string>>())).Returns("access");
        jwt.Setup(j => j.GenerateRefreshToken()).Returns("refresh-" + Guid.NewGuid());

        var otp = new Mock<IEmailOtpService>();
        otp.Setup(o => o.GenerateOtpCode()).Returns("123456");
        otp.Setup(o => o.HashOtp(It.IsAny<string>())).Returns("hash");
        otp.Setup(o => o.MaskEmail(It.IsAny<string>())).Returns("m***@example.com");

        var current = new Mock<ICurrentUserService>();
        current.Setup(c => c.UserId).Returns(currentUserId);

        var controller = new AuthController(
            db, jwt.Object, _hasher, current.Object,
            new Mock<INotificationSender>().Object,
            new Mock<IAuditLogService>().Object,
            new Mock<ITotpService>().Object,
            Options.Create(new TotpOptions()),
            otp.Object,
            Options.Create(new EmailOtpOptions { Enabled = true, RequiredRoles = otpRoles }),
            Options.Create(new AdminOptions()));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode;

    // ── Passwords ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ChangePassword_DoesNotKeepReadableCopy()
    {
        using var db = NewDb();
        var user = AddUser(db, "Student", u => { u.DefaultPassword = "rah@123"; u.MustChangePassword = true; });
        var auth = NewAuth(db, user.Id);

        await auth.ChangePassword(new ChangePasswordRequest(Password, "Brand#New99"));

        var saved = await db.Users.SingleAsync(u => u.Id == user.Id);
        saved.DefaultPassword.Should().BeNull();
        _hasher.VerifyPassword("Brand#New99", saved.PasswordHash).Should().BeTrue();
    }

    [Fact]
    public async Task KeepPassword_StopsShowingTheTemporaryPassword()
    {
        using var db = NewDb();
        var user = AddUser(db, "Teacher", u => { u.DefaultPassword = "rah$123"; u.MustChangePassword = true; });

        await NewAuth(db, user.Id).KeepPassword();

        (await db.Users.SingleAsync(u => u.Id == user.Id)).DefaultPassword.Should().BeNull();
    }

    [Fact]
    public async Task Login_DoesNotAcceptPlaintextFallback()
    {
        using var db = NewDb();
        // Stale readable copy that no longer matches the real (hashed) password
        AddUser(db, "HOD", u => { u.Email = "hod@example.com"; u.DefaultPassword = "old-pass-1"; });

        var result = await NewAuth(db).Login(new LoginRequest("hod@example.com", "old-pass-1"));

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task Seeder_WipesSelfChosenPasswords_KeepsPendingTemporaryOnes()
    {
        using var db = NewDb();
        var changed = AddUser(db, "Student", u => { u.DefaultPassword = "my-own-secret"; u.MustChangePassword = false; });
        var pending = AddUser(db, "Student", u => { u.DefaultPassword = "rah@123"; u.MustChangePassword = true; });
        var hasher = new Mock<IPasswordHasher>().Object;
        var seeder = new DatabaseSeeder(db, hasher, Options.Create(new AdminOptions()), NullLogger<DatabaseSeeder>.Instance);

        var cleared = await seeder.ClearSelfChosenPasswordsAsync();

        cleared.Should().Be(1);
        (await db.Users.SingleAsync(u => u.Id == changed.Id)).DefaultPassword.Should().BeNull();
        (await db.Users.SingleAsync(u => u.Id == pending.Id)).DefaultPassword.Should().Be("rah@123");
    }

    [Fact]
    public void StudentPasswordPattern_IsUnchanged()
    {
        InstitutionErp.Application.Common.Utils.PasswordGenerator.GenerateStudentPassword("Rahul").Should().Be("rah@123");
        InstitutionErp.Application.Common.Utils.PasswordGenerator.GenerateTeacherPassword("Komal").Should().Be("kom$123");
    }

    // ── Login probing ────────────────────────────────────────────────────────

    [Fact]
    public async Task Login_LockedAccount_WrongPassword_LooksLikeAnyBadLogin()
    {
        using var db = NewDb();
        AddUser(db, "Student", u => { u.Email = "locked@example.com"; u.LockoutEnd = DateTime.UtcNow.AddMinutes(10); });

        var result = await NewAuth(db).Login(new LoginRequest("locked@example.com", "wrong-pass"));

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task Login_LockedAccount_CorrectPassword_ExplainsLock()
    {
        using var db = NewDb();
        AddUser(db, "Student", u => { u.Email = "locked2@example.com"; u.LockoutEnd = DateTime.UtcNow.AddMinutes(10); });

        var result = await NewAuth(db).Login(new LoginRequest("locked2@example.com", Password));

        Status(result).Should().Be(StatusCodes.Status423Locked);
    }

    [Fact]
    public async Task Login_DeactivatedAccount_WrongPassword_DoesNotRevealDeactivation()
    {
        using var db = NewDb();
        AddUser(db, "Teacher", u => { u.Email = "off@example.com"; u.IsActive = false; });

        var result = (UnauthorizedObjectResult)await NewAuth(db).Login(new LoginRequest("off@example.com", "wrong-pass"));

        result.Value!.ToString().Should().NotContain("deactivated");
    }

    [Fact]
    public async Task Login_FifthFailure_LocksAndResetsCounter()
    {
        using var db = NewDb();
        var user = AddUser(db, "Student", u => u.Email = "five@example.com");
        var auth = NewAuth(db);

        for (var i = 0; i < 5; i++) await auth.Login(new LoginRequest("five@example.com", "wrong-pass"));

        var saved = await db.Users.SingleAsync(u => u.Id == user.Id);
        saved.LockoutEnd.Should().BeAfter(DateTime.UtcNow);
        saved.AccessFailedCount.Should().Be(0, "a fresh window starts after the lock expires");
    }

    // ── 2FA for HOD ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Login_Hod_GetsEmailCode_WhenHodIsInRequiredRoles()
    {
        using var db = NewDb();
        AddUser(db, "HOD", u => u.Email = "hod2@example.com");

        var result = (OkObjectResult)await NewAuth(db, otpRoles: "HOD,Teacher,Student")
            .Login(new LoginRequest("hod2@example.com", Password));

        result.Value!.ToString().Should().Contain("requiresOtp = True");
    }

    [Fact]
    public void AdminLoginRoute_IsGone()
    {
        typeof(AuthController).GetMethod("AdminLogin").Should().BeNull();
    }

    // ── Access rules ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(typeof(ClassesController), "GetClassStudents", "HOD,Teacher")]
    [InlineData(typeof(TeacherAttendanceController), "GetAttendance", "HOD")]
    [InlineData(typeof(TeacherAttendanceController), "GetDay", "HOD")]
    [InlineData(typeof(TeacherAttendanceController), "GetSummary", "HOD")]
    [InlineData(typeof(AttendanceController), "GetOverview", "HOD")]
    [InlineData(typeof(FeesController), "CreateOnlineOrder", "HOD,Student")]
    public void SensitiveEndpoints_RequireRoles(Type controller, string method, string roles)
    {
        var attr = controller.GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>().Single();
        attr.Roles.Should().Be(roles);
    }
}
