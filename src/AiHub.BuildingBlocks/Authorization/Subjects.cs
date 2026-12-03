namespace AiHub.BuildingBlocks.Authorization;

public enum SubjectKind
{
    User,
    Role,
    ApiKey,
}

/// <summary>Who is acting, inside one tenant.</summary>
public sealed record Subject(string TenantId, SubjectKind Kind, string Id)
{
    public static Subject ForUser(string tenantId, string userId) => new(tenantId, SubjectKind.User, userId);
}

/// <summary>Wire format helpers for <c>kind:id</c> references (<c>user:usr_1</c>, <c>api_key:ahk_1</c>).</summary>
public static class SubjectKinds
{
    public const string User = "user";
    public const string Role = "role";
    public const string ApiKey = "api_key";

    public static string ToWire(this SubjectKind kind) => kind switch
    {
        SubjectKind.User => User,
        SubjectKind.Role => Role,
        SubjectKind.ApiKey => ApiKey,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool TryParse(string? value, out SubjectKind kind)
    {
        kind = value switch
        {
            User => SubjectKind.User,
            Role => SubjectKind.Role,
            ApiKey => SubjectKind.ApiKey,
            _ => (SubjectKind)(-1),
        };
        return Enum.IsDefined(kind);
    }
}

/// <summary>A resource reference <c>type:id</c>, e.g. <c>project:prj_01J...</c>.</summary>
public readonly record struct ResourceRef(string Type, string Id)
{
    public override string ToString() => $"{Type}:{Id}";

    public static bool TryParse(string? value, out ResourceRef resource)
    {
        resource = default;
        var parts = value?.Split(':', 2);
        if (parts is not [{ Length: > 0 } type, { Length: > 0 } id])
        {
            return false;
        }

        resource = new ResourceRef(type, id);
        return true;
    }
}

/// <summary>Splits <c>kind:id</c> subject strings.</summary>
public static class SubjectRef
{
    public static bool TryParse(string? value, out SubjectKind kind, out string id)
    {
        kind = default;
        id = string.Empty;
        var parts = value?.Split(':', 2);
        if (parts is not [{ Length: > 0 } k, { Length: > 0 } i] || !SubjectKinds.TryParse(k, out kind))
        {
            return false;
        }

        id = i;
        return true;
    }
}
