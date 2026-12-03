using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Approvals.Persistence;
using AiHub.Modules.Tasks.Contracts;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Approvals.Features.DecideApproval;

internal sealed record DecisionRulePart(string? Pattern, string? Action);

internal sealed record DecisionRequest(string? Decision, JsonElement? EditedInput, string? Comment, string? Otp,
    bool? AlwaysAllow = null, DecisionRulePart? Rule = null)
{
    public const string Approve = "approve";
    public const string Reject = "reject";
}

internal sealed class DecisionValidator : AbstractValidator<DecisionRequest>
{
    public DecisionValidator()
    {
        RuleFor(x => x.Decision).Must(value => value is DecisionRequest.Approve or DecisionRequest.Reject);
        RuleFor(x => x.EditedInput).Must(value => value is null || value.Value.ValueKind == JsonValueKind.Object);
    }
}

internal sealed class DecideApprovalEndpoint : IEndpoint
{
    private const string Id = "approval_id";

    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost("/approvals/{" + Id + "}/decision", async ([FromRoute(Name = Id)] string id,
                DecisionRequest request, DecideApprovalCommand command, CancellationToken ct) =>
                TypedResults.Ok(await command.ExecuteAsync(id, request, ct)))
            .RequirePermission(ApprovalPermissions.Decide, async context =>
            {
                var http = context.HttpContext;
                var service = http.RequestServices.GetRequiredService<DecideApprovalCommand>();
                var approval = await service.GetAsync((string)http.GetRouteValue(Id)!, http.RequestAborted);
                return new ResourceRef(ApprovalPermissions.Resource, approval.TaskId);
            })
            .WithoutIdempotency().WithValidation<DecisionRequest>().WithName("postApprovalsDecision");
}

internal sealed class DecideApprovalCommand(IDbContextOutbox<ApprovalsDbContext> outbox, ICurrentTenant tenant,
    ICurrentUser user, IAuthorizer authorizer, ITaskOwnership tasks, TimeProvider clock)
{
    public async Task<ApprovalRow> GetAsync(string id, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var row = await outbox.DbContext.Approvals.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == id, ct);
        if (row is null || !await tasks.IsOwnerAsync(Subject.ForUser(tenantId, user.UserId), row.TaskId, ct))
            throw Problems.NotFound("Approval not found");

        return row;
    }

    public async Task<ApprovalSnapshot> ExecuteAsync(string id, DecisionRequest request, CancellationToken ct)
    {
        var row = await GetAsync(id, ct);
        if (row.Status != ApprovalStates.Pending)
        {
            throw Conflict();
        }

        if (row.RequiresOtp())
        {
            throw Problems.Forbidden("OTP verification is unavailable for this approval.");
        }

        if ((request.AlwaysAllow == true || request.EditedInput is not null)
            && !await authorizer.CanAsync(Subject.ForUser(row.TenantId, user.UserId), ApprovalPermissions.Decide, null, ct))
        {
            throw Problems.Forbidden("Only tenant approvers can change approval inputs or create persistent rules.");
        }

        row.Status = request.Decision == DecisionRequest.Approve ? ApprovalStates.Approved : ApprovalStates.Rejected;
        row.DecidedBy = user.UserId;
        row.Comment = request.Comment;
        row.DecidedAt = clock.GetUtcNow();
        if (request.EditedInput is { } edited)
        {
            row.Input = edited.GetRawText();
        }

        var snapshot = row.ToSnapshot();
        var always = request.AlwaysAllow == true && request.Decision == DecisionRequest.Approve && row.Risk == ApprovalRisks.Write;
        await outbox.PublishAsync(new TaskApprovalDecided(row.TenantId, row.TaskId, snapshot, row.Comment, always, always ? request.Rule?.Pattern : null));
        try
        {
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Conflict();
        }

        return snapshot;
    }

    private static ProblemException Conflict() => Problems.Conflict("approval_already_decided", "Approval is no longer pending");
}
