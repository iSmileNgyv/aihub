using AiHub.BuildingBlocks.Pagination;

namespace AiHub.BuildingBlocks.Tests;

public sealed class PaginationTests
{
    [Fact]
    public void Extra_row_yields_next_cursor_pointing_at_the_last_returned_item()
    {
        var page = CursorPage.From<int>([1, 2, 3], limit: 2, cursorOf: i => i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal([1, 2], page.Items);
        Assert.Equal("2", CursorCodec.Decode(page.NextCursor));
    }

    [Fact]
    public void Last_page_has_no_next_cursor()
    {
        var page = CursorPage.From<int>([1, 2], limit: 2, cursorOf: i => i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData("01J0000000000000000000000X/a+b=c")]
    [InlineData("ünïcödé")]
    public void Cursor_round_trips_and_is_url_safe(string key)
    {
        var encoded = CursorCodec.Encode(key);

        Assert.DoesNotContain('+', encoded);
        Assert.DoesNotContain('/', encoded);
        Assert.DoesNotContain('=', encoded);
        Assert.Equal(key, CursorCodec.Decode(encoded));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!!not-base64!!")]
    public void Malformed_cursor_decodes_to_null(string? cursor) => Assert.Null(CursorCodec.Decode(cursor));

    [Theory]
    [InlineData(null, 30)]
    [InlineData(0, 1)]
    [InlineData(500, 100)]
    [InlineData(10, 10)]
    public void Limit_is_clamped(int? limit, int expected)
    {
        var request = PageRequest.Create(null, limit);

        Assert.Equal(expected, request.Limit);
        Assert.Equal(expected + 1, request.FetchSize);
    }
}
