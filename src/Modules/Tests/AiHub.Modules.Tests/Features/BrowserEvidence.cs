using System.Security.Cryptography;
using System.Text;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Tests.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AiHub.Modules.Tests;

internal sealed class BrowserEvidence(TestsDbContext db, IPrefixedIdGenerator ids, TimeProvider clock,
    IDataProtectionProvider protection, IOptions<UiTestsOptions> options)
{
    private const int MaxImage = 512 * 1024;
    private const int MaxVideo = 16 * 1024 * 1024;

    public async Task<(string Key, string Token)> GrantAsync(string runId, bool video, bool inspection, CancellationToken ct)
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        db.Uploads.Add(new() { Key = key, RunId = runId, Hash = Hash(token), Video = video, Inspection = inspection,
            ExpiresAt = clock.GetUtcNow() + BrowserJobs.Timeout });
        await db.SaveChangesAsync(ct);
        return (key, token);
    }

    public async Task<IResult> UploadAsync(string runId, string key, string slot, HttpRequest request, CancellationToken ct)
    {
        var header = request.Headers.Authorization.ToString();
        if (key.Length != 32 || runId.Length != 30 || header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.Ordinal))
            return Results.Unauthorized();
        var now = clock.GetUtcNow();
        var grant = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key && x.RunId == runId && x.ExpiresAt > now, ct);
        if (grant is null || !CryptographicOperations.FixedTimeEquals(grant.Hash, Hash(header[7..])))
            return Results.Unauthorized();

        var video = slot == "video" && grant.Video;
        var image = grant.Inspection ? slot == "inspection" : int.TryParse(slot, out var step) && step is >= 0 and < 24
            && slot == step.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var type = video ? "video/webm" : "image/jpeg";
        var maximum = video ? MaxVideo : MaxImage;
        if ((!video && !image) || request.ContentType != type || request.ContentLength is null or <= 0 || request.ContentLength > maximum)
            return Results.BadRequest();

        var bytes = new byte[(int)request.ContentLength.Value];
        await request.Body.ReadExactlyAsync(bytes, ct);
        if (video ? !bytes.AsSpan().StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) : !bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff }))
            return Results.BadRequest();

        var id = ids.Create("blob");
        db.Artifacts.Add(new() { Id = id, RunId = runId, UploadKey = key, Slot = slot, ContentType = type, Bytes = bytes, CreatedAt = now });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            id = await db.Artifacts.AsNoTracking().Where(x => x.RunId == runId && x.UploadKey == key && x.Slot == slot)
                .Select(x => x.Id).SingleAsync(ct);
        }

        return Results.Ok(new { id });
    }

    public async Task<IResult> ReadAsync(string run, string id, HttpResponse response, CancellationToken ct)
    {
        var artifact = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == run && x.Id == id, ct)
            ?? throw Problems.NotFound("Evidence not found");
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(artifact.Bytes, artifact.ContentType, enableRangeProcessing: true);
    }

    public const string TaskEvidenceRoute = "/runner/v1/browser-task-evidence";

    private ITimeLimitedDataProtector TaskEvidence => protection.CreateProtector("AiHub.Tests.TaskEvidence.v1").ToTimeLimitedDataProtector();

    public string Attachment(string run, string artifact)
    {
        var token = TaskEvidence.Protect(run + "/" + artifact, TimeSpan.FromMinutes(45));
        var origin = options.Value.AgentEvidenceOrigin.TrimEnd('/');
        return $"Screenshot attachment (JPEG, 45-minute read access): {origin}{TaskEvidenceRoute}/{run}/{artifact} "
            + $"with HTTP header Authorization: Bearer {token}";
    }

    public async Task<IResult> ReadAttachmentAsync(string run, string artifact, HttpRequest request, HttpResponse response, CancellationToken ct)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.Length is < 8 or > 1024 || !header.StartsWith("Bearer ", StringComparison.Ordinal))
            return Results.Unauthorized();
        try
        {
            if (TaskEvidence.Unprotect(header[7..]) != run + "/" + artifact) return Results.Unauthorized();
        }
        catch (CryptographicException)
        {
            return Results.Unauthorized();
        }

        return await ReadAsync(run, artifact, response, ct);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
