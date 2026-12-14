using FluentValidation;
using InstitutionErp.Application.DTOs;

namespace InstitutionErp.Application.Validators;

public class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().WithMessage("Email, Student ID, or Employee Code is required.");
        RuleFor(x => x.Password).NotEmpty().MinimumLength(6);
    }
}

public class ApplyAdmissionRequestValidator : AbstractValidator<ApplyAdmissionRequest>
{
    private static readonly string[] ValidBloodGroups = ["A+", "A-", "B+", "B-", "AB+", "AB-", "O+", "O-"];

    public ApplyAdmissionRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.PhoneNumber).NotEmpty().MinimumLength(10);
        RuleFor(x => x.BloodGroup)
            .NotEmpty().WithMessage("Blood group is required.")
            .Must(bg => !string.IsNullOrEmpty(bg) && ValidBloodGroups.Contains(bg.Trim().ToUpperInvariant()))
            .WithMessage("Blood group must be one of: A+, A-, B+, B-, AB+, AB-, O+, O-.");
        RuleFor(x => x.GuardianName).NotEmpty();
        RuleFor(x => x.GuardianPhone).NotEmpty();
        RuleFor(x => x.DesiredClassRoomId).NotEmpty();
        RuleFor(x => x.PreviousSchoolPercentage).InclusiveBetween(0, 100);
        RuleFor(x => x.DateOfBirth).Must(d => d.Date < DateTime.UtcNow.Date).WithMessage("Date of birth cannot be today or in the future.");
    }
}

public class CreateStudentRequestValidator : AbstractValidator<CreateStudentRequest>
{
    public CreateStudentRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.RollNumber).NotEmpty();
        RuleFor(x => x.ClassRoomId).NotEmpty();
        RuleFor(x => x.DateOfBirth).Must(d => d.Date < DateTime.UtcNow.Date).WithMessage("Date of birth cannot be today or in the future.");
    }
}

public class CreateTeacherRequestValidator : AbstractValidator<CreateTeacherRequest>
{
    public CreateTeacherRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Qualification).NotEmpty();
    }
}

public class CollectPaymentRequestValidator : AbstractValidator<CollectPaymentRequest>
{
    public CollectPaymentRequestValidator()
    {
        RuleFor(x => x.StudentFeeId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
    }
}

public class CreateExamRequestValidator : AbstractValidator<CreateExamRequest>
{
    public CreateExamRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.ClassRoomId).NotEmpty();
        // Academic year and subjects are optional: the exam takes the class's year and, when no subjects
        // are sent, every subject linked to the class.
        RuleFor(x => x.EndDate).GreaterThanOrEqualTo(x => x.StartDate)
            .WithMessage("The end date can't be before the start date.");
        RuleForEach(x => x.Subjects).ChildRules(sub =>
        {
            sub.RuleFor(s => s.MaxMarks).GreaterThan(0).WithMessage("Maximum marks must be greater than zero.");
            sub.RuleFor(s => s.PassMarks).GreaterThanOrEqualTo(0).WithMessage("Pass marks cannot be negative.");
            sub.RuleFor(s => s.PassMarks)
                .Must((s, pass) => pass <= (s.MaxMarks > 0 ? s.MaxMarks : 100))
                .WithMessage("Pass marks cannot be more than the maximum marks.");
        });
    }
}

public class CreateClassRoomRequestValidator : AbstractValidator<CreateClassRoomRequest>
{
    public CreateClassRoomRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter the class name.");
        RuleFor(x => x.Section).NotEmpty().WithMessage("Enter the section.");
        RuleFor(x => x.Capacity).GreaterThan(0).WithMessage("Capacity must be greater than zero.");
        RuleFor(x => x.AcademicYearId).NotEmpty().WithMessage("Choose a valid academic year.");
    }
}

public class UpdateClassRoomRequestValidator : AbstractValidator<UpdateClassRoomRequest>
{
    public UpdateClassRoomRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter the class name.");
        RuleFor(x => x.Section).NotEmpty().WithMessage("Enter the section.");
        RuleFor(x => x.Capacity).GreaterThan(0).WithMessage("Capacity must be greater than zero.");
        RuleFor(x => x.AcademicYearId).NotEmpty().WithMessage("Choose a valid academic year.");
    }
}

public class CreateNoticeRequestValidator : AbstractValidator<CreateNoticeRequest>
{
    public CreateNoticeRequestValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Content).NotEmpty();
    }
}

public class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    public ChangePasswordRequestValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8).WithMessage("New password must be at least 8 characters.");
    }
}

public class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Token).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8).WithMessage("New password must be at least 8 characters.");
    }
}

public class RefreshTokenRequestValidator : AbstractValidator<RefreshTokenRequest>
{
    public RefreshTokenRequestValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty();
    }
}

public class CreateUserRequestValidator : AbstractValidator<CreateUserRequest>
{
    public CreateUserRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.Roles)
            .NotEmpty().WithMessage("At least one role must be specified.")
            .Must(roles => roles.All(r => r.Equals("HOD", StringComparison.OrdinalIgnoreCase) || r.Equals("Teacher", StringComparison.OrdinalIgnoreCase)))
            .WithMessage("Only HOD and Teacher roles can be assigned.");
    }
}

public class UpdateAdmissionStatusRequestValidator : AbstractValidator<UpdateAdmissionStatusRequest>
{
    public UpdateAdmissionStatusRequestValidator()
    {
        RuleFor(x => x.NewStatus).IsInEnum();
    }
}

public class UpdateStudentRequestValidator : AbstractValidator<UpdateStudentRequest>
{
    public UpdateStudentRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(50);
        RuleFor(x => x.RollNumber).NotEmpty();
        RuleFor(x => x.ClassRoomId).NotEmpty();
        RuleFor(x => x.DateOfBirth).Must(d => d.Date < DateTime.UtcNow.Date).WithMessage("Date of birth cannot be today or in the future.");
    }
}

public class CollectBulkPaymentRequestValidator : AbstractValidator<CollectBulkPaymentRequest>
{
    public CollectBulkPaymentRequestValidator()
    {
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.Items).NotEmpty().WithMessage("At least one payment item must be provided.");
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.Amount).GreaterThan(0).WithMessage("Payment amount must be greater than zero.");
        });
    }
}

public class SaveMarksRequestValidator : AbstractValidator<SaveMarksRequest>
{
    public SaveMarksRequestValidator()
    {
        RuleFor(x => x.ExamSubjectId).NotEmpty();
        RuleFor(x => x.Marks).NotNull();
        RuleForEach(x => x.Marks).ChildRules(mark =>
        {
            mark.RuleFor(m => m.StudentId).NotEmpty();
            mark.RuleFor(m => m.MarksObtained).GreaterThanOrEqualTo(0).WithMessage("Marks obtained cannot be negative.");
        });
    }
}


public class CreateAcademicYearRequestValidator : AbstractValidator<CreateAcademicYearRequest>
{
    public CreateAcademicYearRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(50);
        RuleFor(x => x.EndDate).GreaterThan(x => x.StartDate).WithMessage("The year must end after it starts.");
    }
}

public class UpdateAcademicYearRequestValidator : AbstractValidator<UpdateAcademicYearRequest>
{
    public UpdateAcademicYearRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(50);
        RuleFor(x => x.EndDate).GreaterThan(x => x.StartDate).WithMessage("The year must end after it starts.");
    }
}

public class CreateFeeStructureRequestValidator : AbstractValidator<CreateFeeStructureRequest>
{
    public CreateFeeStructureRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.ClassRoomId).NotEmpty().WithMessage("Choose the class this fee plan is for.");
        RuleFor(x => x.Items).NotEmpty().WithMessage("Add at least one fee item.");
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.FeeHeadId).NotEmpty().WithMessage("Pick a fee head for every item.");
            item.RuleFor(i => i.Amount).GreaterThanOrEqualTo(0).WithMessage("Fee amounts cannot be negative.");
        });
    }
}

public class CreateDepartmentRequestValidator : AbstractValidator<CreateDepartmentRequest>
{
    public CreateDepartmentRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Department name is required.").MaximumLength(150);
        RuleFor(x => x.Code).MaximumLength(20);
        RuleFor(x => x.Description).MaximumLength(1000);
    }
}

public class UpdateDepartmentRequestValidator : AbstractValidator<UpdateDepartmentRequest>
{
    public UpdateDepartmentRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Department name is required.").MaximumLength(150);
        RuleFor(x => x.Code).MaximumLength(20);
        RuleFor(x => x.Description).MaximumLength(1000);
    }
}
