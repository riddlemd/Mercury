using System.Globalization;
using Mercury.Core.Updates;

namespace Mercury.Tests;

public class ReceiptStartTimeTests
{
    private static readonly DateTimeOffset Floor = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Given_a_time_with_an_offset_When_compared_to_the_floor_Then_the_offset_is_honoured()
    {
        // Given
        var startedAt = "2026-12-22T14:00:00+05:00"; // 09:00 UTC

        // When
        var after = MachineUpdate.StartedAtOrAfter(startedAt, Floor);

        // Then
        Assert.False(after);
    }

    [Fact]
    public void Given_a_time_without_an_offset_When_compared_to_the_floor_Then_it_counts_as_UTC()
    {
        // Given
        var startedAt = "2026-12-22T09:00:00";

        // When
        var after = MachineUpdate.StartedAtOrAfter(startedAt, Floor);

        // Then
        Assert.False(after);
        Assert.True(MachineUpdate.StartedAtOrAfter("2026-12-22T10:00:00", Floor));
    }

    [Fact]
    public void Given_a_culture_that_reads_dates_day_first_When_a_US_style_time_is_compared_Then_the_invariant_reading_wins()
    {
        // Given
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            // When
            var after = MachineUpdate.StartedAtOrAfter("12/22/2026 11:00:00", Floor);

            // Then
            Assert.True(after);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Given_text_that_is_not_a_time_When_compared_Then_it_is_not_after()
    {
        // Given
        string?[] values = [null, "", "soon"];

        // When
        var results = values.Select(v => MachineUpdate.StartedAtOrAfter(v, Floor)).ToArray();

        // Then
        Assert.All(results, Assert.False);
    }
}
