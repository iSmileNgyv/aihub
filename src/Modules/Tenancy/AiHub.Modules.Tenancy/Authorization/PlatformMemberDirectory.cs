using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Authorization;

internal sealed class PlatformMemberDirectory(TenancyDbContext db) : IPlatformMemberDirectory
{
    public async Task<IReadOnlyList<PlatformMember>> ListAsync(string? search, int offset, int limit, CancellationToken ct)
    {
        var members = db.Members.AsNoTracking().Where(x => x.Status == MemberStatus.Active && x.UserId != null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            members = members.Where(x => x.UserId!.ToLower().Contains(term, StringComparison.Ordinal)
                || (x.Name != null && x.Name.ToLower().Contains(term, StringComparison.Ordinal))
                || (x.Email != null && x.Email.ToLower().Contains(term, StringComparison.Ordinal)));
        }

        return await members.GroupBy(x => x.UserId!)
            .OrderBy(x => x.Key).Skip(offset).Take(limit)
            .Select(x => new PlatformMember(x.Key,
                x.Max(m => m.Name), x.Max(m => m.Email))).ToListAsync(ct);
    }
}
