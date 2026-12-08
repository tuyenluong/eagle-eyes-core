using EagleEyes.Contracts;
using Google.Protobuf.WellKnownTypes;

namespace EagleEyes.Core.Tests;

/// <summary>
/// A provider publishes <c>ts_utc</c> as text. A timestamp with no timezone is the one that quietly
/// moves every overlay by the offset of whatever machine parsed it, so it is rejected rather than
/// assumed.
/// </summary>
public class UtcTimestampTests
{
    private static readonly Timestamp Expected =
        Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 4, 5, 6, 123, TimeSpan.Zero));

    [Theory]
    [InlineData("2026-12-08T04:05:06.123Z")]
    [InlineData("2026-12-08T04:05:06.123+00:00")]
    [InlineData("2026-12-08T11:05:06.123+07:00")] // The site's local offset, converted to UTC.
    [InlineData("2026-12-07T23:05:06.123-05:00")]
    public void An_instant_with_an_explicit_timezone_is_read_as_utc(string value)
    {
        Assert.Equal(Expected, UtcTimestamp.Parse(value));
    }

    [Theory]
    [InlineData("2026-12-08T04:05:06.123")]
    [InlineData("2026-12-08 04:05:06")]
    [InlineData("2026-12-08")]
    public void An_instant_with_no_timezone_is_rejected(string value)
    {
        Assert.False(UtcTimestamp.TryParse(value, "ts_utc", out var timestamp, out var error));

        Assert.Null(timestamp);
        Assert.NotNull(error);
        Assert.Equal("ts_utc", error.Field);
        Assert.Contains("no timezone", error.Reason);
        Assert.Contains(value, error.Reason);
    }

    [Theory]
    [InlineData("not a timestamp")]
    [InlineData("1765159506")] // Epoch seconds: a number, not an ISO-8601 instant.
    public void Text_that_is_not_a_timestamp_is_rejected(string value)
    {
        Assert.False(UtcTimestamp.TryParse(value, "ts_utc", out _, out var error));

        Assert.Equal("ts_utc", error!.Field);
        Assert.Contains("not an ISO-8601 timestamp", error.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_missing_timestamp_is_rejected(string? value)
    {
        Assert.False(UtcTimestamp.TryParse(value, "ts_utc", out _, out var error));

        Assert.Contains("required", error!.Reason);
    }

    [Fact]
    public void The_throwing_entry_point_names_the_field_and_the_reason()
    {
        var ex = Assert.Throws<AiEventValidationException>(() => UtcTimestamp.Parse("2026-12-08T04:05:06"));

        Assert.Contains("ts_utc", ex.Message);
        Assert.Contains("no timezone", ex.Message);
    }
}
