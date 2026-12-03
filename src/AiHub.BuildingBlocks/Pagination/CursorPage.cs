using System.Text;
using System.Text.Json.Serialization;

namespace AiHub.BuildingBlocks.Pagination;

/// <summary>Cursor page: <c>items</c> plus <c>next_cursor</c> (null on the last page).</summary>
public sealed record CursorPage<T>(
    IReadOnlyList<T> Items,
    [property: JsonPropertyName("next_cursor")] string? NextCursor)
{
}

/// <summary>Builds <see cref="CursorPage{T}"/> instances.</summary>
public static class CursorPage
{
    /// <summary>
    /// Builds a page from rows fetched with <c>limit + 1</c>: the extra row only signals that more data exists.
    /// </summary>
    public static CursorPage<T> From<T>(IReadOnlyList<T> fetched, int limit, Func<T, string> cursorOf)
    {
        ArgumentNullException.ThrowIfNull(fetched);
        ArgumentNullException.ThrowIfNull(cursorOf);

        if (fetched.Count <= limit)
        {
            return new CursorPage<T>(fetched, null);
        }

        var items = fetched.Take(limit).ToList();
        return new CursorPage<T>(items, CursorCodec.Encode(cursorOf(items[^1])));
    }
}

/// <summary>Opaque cursor encoding (URL-safe base64 of the last seen sort key).</summary>
public static class CursorCodec
{
    public static string Encode(string key) => Convert.ToBase64String(Encoding.UTF8.GetBytes(key))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Returns null when the cursor is empty or malformed.</summary>
    public static string? Decode(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        var padded = cursor.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Validated paging input from <c>?cursor=&amp;limit=</c>.</summary>
public readonly record struct PageRequest(string? After, int Limit)
{
    public const int DefaultLimit = 30;
    public const int MaxLimit = 100;

    /// <summary>The number of rows to fetch so that <see cref="CursorPage.From{T}"/> can detect a next page.</summary>
    public int FetchSize => Limit + 1;

    public static PageRequest Create(string? cursor, int? limit) =>
        new(CursorCodec.Decode(cursor), Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit));
}
