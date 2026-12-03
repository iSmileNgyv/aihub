using System.Security.Cryptography;
using System.Text;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Features.CreateEnrollment;

internal sealed class CreateEnrollmentEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(RunnerRoutes.Enrollments,
                async (CreateEnrollmentInput input, HttpContext http, CreateEnrollmentHandler handler, CancellationToken ct) =>
                    TypedResults.Created((string?)null, await handler.CreateAsync(input, http.Request, ct)))
            .RequirePermission(RunnerPermissions.Enroll)
            .WithoutIdempotency() // the response carries a one-time secret
            .WithValidation<CreateEnrollmentInput>()
            .WithName("postRunnersEnrollments").WithTags(RunnersModule.Tag);
}

internal sealed class CreateEnrollmentInput
{
    public string? Kind { get; init; }
    public string? Name { get; init; }
}

internal sealed class CreateEnrollmentValidator : AbstractValidator<CreateEnrollmentInput>
{
    public CreateEnrollmentValidator()
    {
        RuleFor(x => x.Kind).NotEmpty().Must(kind => kind is not null && (RunnerProtocol.Kinds.Contains(kind) || kind == RunnerProtocol.HostKind))
            .WithMessage("Choose a supported runner kind.");
        RuleFor(x => x.Name).MaximumLength(100);
    }
}

internal sealed record EnrollmentResponse(string EnrollToken, DateTimeOffset ExpiresAt, string InstallCommand);

internal sealed class CreateEnrollmentHandler(
    RunnersDbContext db, ICurrentTenant tenant, ICurrentUser user, IPrefixedIdGenerator ids,
    IOptions<RunnerOptions> options, TimeProvider clock)
{
    public static string NewToken() => RunnerProtocol.EnrollmentTokenPrefix +
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<EnrollmentResponse> CreateAsync(CreateEnrollmentInput input, HttpRequest request, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        if (input.Kind == RunnerProtocol.HostKind && !user.IsPlatformAdmin)
        {
            throw AiHub.BuildingBlocks.Errors.Problems.Forbidden("A platform administrator must enroll VPS hosts.");
        }
        var token = NewToken();
        var now = clock.GetUtcNow();
        db.EnrollmentTokens.Add(new EnrollmentTokenRow
        {
            Id = ids.Create(EnrollmentTokenRow.IdPrefix),
            TenantId = tenantId,
            TokenHash = HashToken(token),
            Kind = input.Kind!,
            Name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim(),
            CreatedBy = user.UserId,
            CreatedAt = now,
            ExpiresAt = now + RunnerProtocol.EnrollmentTtl,
        });
        await db.SaveChangesAsync(ct);

        var hub = options.Value.PublicHubUrl?.TrimEnd('/') ?? $"{request.Scheme}://{request.Host}";
        var isBrowser = input.Kind == RunnerProtocol.BrowserKind;
        var template = isBrowser ? options.Value.BrowserInstallCommandTemplate : options.Value.InstallCommandTemplate;
        var browserHubArgument = "'" + hub.Replace("'", """'"'"'""", StringComparison.Ordinal) + "'";
        var command = template.Replace("{hub}", isBrowser ? browserHubArgument : hub, StringComparison.Ordinal)
            .Replace("{token}", token, StringComparison.Ordinal);
        return new EnrollmentResponse(token, now + RunnerProtocol.EnrollmentTtl, command);
    }
}
