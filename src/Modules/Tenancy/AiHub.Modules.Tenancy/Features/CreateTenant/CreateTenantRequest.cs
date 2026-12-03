using FluentValidation;

namespace AiHub.Modules.Tenancy.Features.CreateTenant;

internal sealed record CreateTenantRequest(string? Name);

internal sealed class CreateTenantValidator : AbstractValidator<CreateTenantRequest>
{
    public CreateTenantValidator()
    {
        RuleFor(x => x.Name)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("'Name' must not be empty.")
            .Must(n => n!.Trim().Length <= TenancyConstants.TenantNameMaxLength)
            .WithMessage($"'Name' must be at most {TenancyConstants.TenantNameMaxLength} characters.");
    }
}
