using System.Text.Json;
using IPAHub.Application.Sources;

namespace IPAHub.UnitTests.Sources;

/// <summary>Release dates in the future: a little clock skew is accepted, a later date (a mistyped year) is unknown, so it
/// cannot pin a build as the newest.</summary>
public sealed class JsonReadFutureDateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static JsonElement Value(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement Text(DateTimeOffset d) => Value($"\"{d:yyyy-MM-ddTHH:mm:ssZ}\"");

    private static JsonElement Unix(DateTimeOffset d, bool milliseconds) =>
        Value(milliseconds ? d.ToUnixTimeMilliseconds().ToString() : d.ToUnixTimeSeconds().ToString());

    [Fact]
    public void The_skew_is_two_days() => Assert.Equal(TimeSpan.FromDays(2), JsonRead.MaxFutureSkew);

    [Fact]
    public void A_date_within_the_skew_is_accepted_as_text_and_as_unix_time()
    {
        var tomorrow = Now.AddDays(1);
        Assert.Equal(tomorrow, JsonRead.DateValue(Text(tomorrow), Now));
        Assert.Equal(tomorrow, JsonRead.DateValue(Unix(tomorrow, milliseconds: false), Now));
        Assert.Equal(tomorrow, JsonRead.DateValue(Unix(tomorrow, milliseconds: true), Now));
        Assert.Equal(Now + JsonRead.MaxFutureSkew, JsonRead.DateValue(Text(Now + JsonRead.MaxFutureSkew), Now));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    [InlineData(365)]
    [InlineData(700)]
    public void A_later_date_is_unknown_as_text_and_as_unix_time(int days)
    {
        var later = Now.AddDays(days);
        Assert.Null(JsonRead.DateValue(Text(later), Now));
        Assert.Null(JsonRead.DateValue(Unix(later, milliseconds: false), Now));
        Assert.Null(JsonRead.DateValue(Unix(later, milliseconds: true), Now));
    }

    [Fact]
    public void Just_past_the_skew_is_unknown() =>
        Assert.Null(JsonRead.DateValue(Text(Now + JsonRead.MaxFutureSkew + TimeSpan.FromSeconds(1)), Now));

    [Fact]
    public void Date_uses_the_current_time()
    {
        var o = Value($$"""{"late":"{{DateTimeOffset.UtcNow.AddDays(10):yyyy-MM-dd}}","ok":"{{DateTimeOffset.UtcNow.AddDays(-1):yyyy-MM-dd}}"}""");
        // The mistyped date is skipped like any unusable value: the next name is read.
        Assert.Equal(DateTimeOffset.UtcNow.AddDays(-1).Date, JsonRead.Date(o, "late", "ok")!.Value.UtcDateTime.Date);
        Assert.Null(JsonRead.Date(o, "late"));
    }

    [Fact]
    public void Past_dates_are_unchanged() =>
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero), JsonRead.DateValue(Value("\"2024-05-01\""), Now));
}
