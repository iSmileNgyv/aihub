using AiHub.Modules.Runners.Crypto;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>The hub's Ed25519 keys: <c>hub</c> signs every <c>job.assign</c>, <c>release</c> is handed to runners at enrollment.</summary>
internal sealed class HubKeys(IServiceScopeFactory scopes, IOptions<RunnerOptions> options) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private (string HubPrivate, string HubPublic, string ReleasePublic)? keys;

    public string HubPublicKey => Loaded.HubPublic;
    public string ReleasePublicKey => Loaded.ReleasePublic;

    private (string HubPrivate, string HubPublic, string ReleasePublic) Loaded =>
        keys ?? throw new InvalidOperationException("Hub keys are not loaded; call LoadAsync first.");

    public async Task LoadAsync(CancellationToken ct)
    {
        if (keys is not null)
        {
            return;
        }

        await gate.WaitAsync(ct);
        try
        {
            if (keys is not null)
            {
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
            var hub = await EnsureAsync(db, HubKeyRow.Hub, ct);
            var release = await EnsureAsync(db, HubKeyRow.Release, ct);
            var configured = options.Value.HubSigningKey;
            keys = string.IsNullOrWhiteSpace(configured)
                ? (hub.PrivateKey, hub.PublicKey, release.PublicKey)
                : (configured, PublicOf(configured), release.PublicKey);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => gate.Dispose();

    public string Sign(byte[] payload) => Ed25519.Sign(Loaded.HubPrivate, payload);

    private static string PublicOf(string seed) =>
        Convert.ToBase64String(new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(Convert.FromBase64String(seed))
            .GeneratePublicKey().GetEncoded());

    private static async Task<HubKeyRow> EnsureAsync(RunnersDbContext db, string name, CancellationToken ct)
    {
        var existing = await db.HubKeys.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct);
        if (existing is not null)
        {
            return existing;
        }

        var (privateKey, publicKey) = Ed25519.Generate();
        var row = new HubKeyRow { Name = name, PrivateKey = privateKey, PublicKey = publicKey };
        db.HubKeys.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached;
            return await db.HubKeys.AsNoTracking().SingleAsync(x => x.Name == name, ct);
        }
    }
}
