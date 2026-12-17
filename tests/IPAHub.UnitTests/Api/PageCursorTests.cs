using System.Text;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Api;

public class PageCursorTests
{
    [Fact]
    public void Round_trips_every_key_type()
    {
        var when = new DateTime(2026, 12, 1, 10, 30, 15, DateTimeKind.Utc).AddTicks(1234560); // microsecond precision, like DATETIME(6)
        var d = PageCursor.Decode(PageCursor.Of("apps:updated:desc", when, 42).Encode(), "apps:updated:desc")!;
        Assert.Equal(when, d.KeyAsDateTime());
        Assert.Equal(DateTimeKind.Utc, d.KeyAsDateTime().Kind);
        Assert.Equal(42, d.Id);

        Assert.Equal("Ünïcode \"name\" + / ?", PageCursor.Decode(PageCursor.Of("s", "Ünïcode \"name\" + / ?", 1).Encode(), "s")!.KeyAsString());
        Assert.Equal(-1m, PageCursor.Decode(PageCursor.Of("s", -1m, 1).Encode(), "s")!.KeyAsDecimal());
        Assert.Equal(87.5m, PageCursor.Decode(PageCursor.Of("s", 87.5m, 1).Encode(), "s")!.KeyAsDecimal());
        Assert.Equal(1_000_000_123_456L, PageCursor.Decode(PageCursor.Of("s", 1_000_000_123_456L, 1).Encode(), "s")!.KeyAsInt64());
    }

    [Fact]
    public void Encoding_is_url_safe_and_opaque()
    {
        var c = PageCursor.Of("apps:name:asc", "a+b/c?d=e&f", long.MaxValue).Encode();
        Assert.DoesNotContain('+', c);
        Assert.DoesNotContain('/', c);
        Assert.DoesNotContain('=', c);
        Assert.Equal(Uri.EscapeDataString(c), c);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Absent_cursor_is_null(string? raw) => Assert.Null(PageCursor.Decode(raw, "x"));

    [Theory]
    [InlineData("not a cursor")]
    [InlineData("!!!")]
    [InlineData("AAAA")]
    [InlineData("e30")] // {}
    [InlineData("bnVsbA")] // null
    [InlineData("WzEsMiwzXQ")] // [1,2,3]
    public void Garbage_is_rejected(string raw)
    {
        var e = Assert.Throws<QueryValidationException>(() => PageCursor.Decode(raw, "x"));
        Assert.Equal("cursor", e.Parameter);
    }

    [Fact]
    public void Cursor_of_another_sort_is_rejected()
    {
        var c = PageCursor.Of("apps:name:asc", "abc", 5).Encode();
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(c, "apps:name:desc"));
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(c, "search"));
    }

    [Theory]
    [InlineData("{\"s\":\"x\",\"k\":\"1\",\"i\":0}")]
    [InlineData("{\"s\":\"x\",\"k\":\"1\",\"i\":-3}")]
    [InlineData("{\"s\":\"x\",\"i\":3}")]
    [InlineData("{\"k\":\"1\",\"i\":3}")]
    [InlineData("{\"s\":\"x\",\"k\":\"1\",\"i\":\"3\"}")]
    public void Malformed_fields_are_rejected(string json)
    {
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(raw, "x"));
    }

    [Fact]
    public void Key_of_the_wrong_type_is_rejected_when_read()
    {
        var c = PageCursor.Decode(PageCursor.Of("x", "not-a-number", 1).Encode(), "x")!;
        Assert.Throws<QueryValidationException>(() => c.KeyAsDateTime());
        Assert.Throws<QueryValidationException>(() => c.KeyAsInt64());
        Assert.Throws<QueryValidationException>(() => c.KeyAsDecimal());
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(PageCursor.Of("x", "-5", 1).Encode(), "x")!.KeyAsDateTime());
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(PageCursor.Of("x", new string('a', 400), 1).Encode(), "x")!.KeyAsString());
    }

    [Fact]
    public void Oversized_cursor_is_rejected() =>
        Assert.Throws<QueryValidationException>(() => PageCursor.Decode(new string('A', PageCursor.MaxEncodedLength + 1), "x"));
}
