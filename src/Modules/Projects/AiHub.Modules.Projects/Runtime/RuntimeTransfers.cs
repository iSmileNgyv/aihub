using System.Collections.Concurrent;
using System.Security.Cryptography;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>Short-lived, operation-specific capabilities for streaming archives over the runner's Hub connection.</summary>
internal sealed class RuntimeTransfers
{
    public const int MaxBytes = 256 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, Transfer> tickets = new(StringComparer.Ordinal);

    internal sealed class Transfer : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public string ReadKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public string WriteKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public volatile bool Ready;
        public int Uploading;
        public void Dispose() => File.Delete(Path);
    }

    public async Task<T> UseAsync<T>(Func<Transfer, Task<T>> action)
    {
        using var transfer = new Transfer();
        tickets[transfer.ReadKey] = transfer;
        tickets[transfer.WriteKey] = transfer;
        try
        {
            return await action(transfer);
        }
        finally
        {
            tickets.TryRemove(transfer.ReadKey, out _);
            tickets.TryRemove(transfer.WriteKey, out _);
        }
    }

    public async Task<IResult> ReceiveAsync(HttpContext http, CancellationToken ct)
    {
        if (Authorize(http) is not { } transfer || Key(http) != transfer.WriteKey)
            return Results.NotFound();

        if (http.Request.ContentLength is not (> 0 and <= MaxBytes))
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBytes;

        if (transfer.Ready || Interlocked.CompareExchange(ref transfer.Uploading, 1, 0) != 0)
            return Results.Conflict();

        try
        {
            await using (var file = File.Open(transfer.Path, FileMode.Truncate, FileAccess.Write, FileShare.None))
                await http.Request.Body.CopyToAsync(file, ct);
            transfer.Ready = true;
            return Results.NoContent();
        }
        finally
        {
            Volatile.Write(ref transfer.Uploading, 0);
        }
    }

    public IResult Download(HttpContext http)
    {
        if (Authorize(http) is not { Ready: true } transfer || Key(http) != transfer.ReadKey)
            return Results.NotFound();

        http.Response.Headers.CacheControl = "no-store";
        return Results.Stream(File.OpenRead(transfer.Path), "application/zip");
    }

    private Transfer? Authorize(HttpContext http) => tickets.GetValueOrDefault(Key(http));

    private static string Key(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        return header.StartsWith("RunnerArchive ", StringComparison.Ordinal) && header.Length == 78 ? header[14..] : "";
    }
}

internal sealed class RuntimeTransferEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/runtime-archive-transfer", (HttpContext http, RuntimeTransfers transfers, CancellationToken ct) =>
            transfers.ReceiveAsync(http, ct)).AllowAnonymous().WithoutIdempotency().ExcludeFromDescription();
        routes.MapGet("/runtime-archive-transfer", (HttpContext http, RuntimeTransfers transfers) =>
            transfers.Download(http)).AllowAnonymous().ExcludeFromDescription();
    }
}
