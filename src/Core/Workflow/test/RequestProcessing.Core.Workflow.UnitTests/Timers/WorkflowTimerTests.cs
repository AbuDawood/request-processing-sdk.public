using System.Text.Json;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Timers;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Timers;

/// <summary>Checks the calendar examples independently of a current machine clock.</summary>
public sealed class WorkflowTimerTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DayOfWeek[] EveryDay = Enum.GetValues<DayOfWeek>();

    /// <summary>C01 skips a Friday, a Saturday and a synthetic Sunday holiday in the fixture calendar.</summary>
    [Fact]
    public void WorkingDaysFollowTheOriginalLocalDate()
    {
        var days = new[] { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday };
        var holidays = new[] { new DateOnly(2026, 12, 13) };
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Nairobi");
        var calendar = new WorkflowCalendar("example.portal@1", zone, days, holidays);
        Assert.Equal(calendar.Digest, new WorkflowCalendar("example.portal@1", zone, days.Reverse(), holidays).Digest);
        var timer = new WorkflowTimer("reminder", "assignedAt", "remind", null, 1, calendar);
        holidays[0] = new(2026, 12, 14);
        days[1] = DayOfWeek.Saturday;
        Assert.NotEqual(calendar.Digest, new WorkflowCalendar("example.portal@1", zone, days, holidays).Digest);
        var due = timer.Due(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(3)));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero), due);
        Assert.Equal(TimeSpan.Zero, due.Offset);
        Assert.True(timer.Matches(JsonSerializer.SerializeToElement(new
        {
            anchor = "assignedAt",
            calendar = "example.portal@1",
            workingDays = 1
        })));
        Assert.False(timer.Matches(JsonSerializer.SerializeToElement(new
        {
            anchor = "assignedAt",
            calendar = "example.portal@2",
            workingDays = 1
        })));
    }

    /// <summary>A local clock crossing an offset change differs from elapsed seconds.</summary>
    /// <param name="month">Local transition month in 2026.</param>
    /// <param name="day">Day before the transition.</param>
    /// <param name="hours">Expected elapsed length of the local day.</param>
    [Theory]
    [InlineData(3, 28, 23)]
    [InlineData(10, 24, 25)]
    public void CalendarPreservesWallTime(int month, int day, int hours)
    {
        var start = new DateTimeOffset(2026, month, day, 12, 1, 3, TimeSpan.Zero);
        var calendar = new WorkflowCalendar("de@1", Berlin, EveryDay, []);
        Assert.Equal(start.AddHours(hours), calendar.Due(start, 1));
        var elapsed = new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring", TimeSpan.FromHours(24));
        Assert.Equal(start.AddDays(1), elapsed.Due(start));
    }

    /// <summary>Requires an explicit choice for repeated hours and rejects nonexistent local times.</summary>
    [Fact]
    public void RepeatedAndMissingTimesDoNotSilentlyMove()
    {
        var calendar = new WorkflowCalendar("de@1", Berlin, EveryDay, []);
        var spring = new DateTimeOffset(2026, 3, 28, 1, 30, 0, TimeSpan.Zero);
        var autumn = new DateTimeOffset(2026, 10, 24, 0, 30, 0, TimeSpan.Zero);
        Assert.Equal("missing-local-time", Assert.Throws<ReleaseFailure>(() => calendar.Due(spring, 1)).Code);
        Assert.Equal("ambiguous-local-time", Assert.Throws<ReleaseFailure>(() => calendar.Due(autumn, 1)).Code);
        var first = new WorkflowCalendar("de@1", Berlin, EveryDay, [], RepeatedTime.Earlier);
        var second = new WorkflowCalendar("de@1", Berlin, EveryDay, [], RepeatedTime.Later);
        Assert.NotEqual(first.Digest, second.Digest);
        Assert.Equal(autumn.AddHours(24), first.Due(autumn, 1));
        Assert.Equal(autumn.AddHours(25), second.Due(autumn, 1));
    }

    /// <summary>Checks the release version, duration shape, positive bounds and exact original anchor.</summary>
    [Fact]
    public void OnlySupportedExactSchedulesMatch()
    {
        var timer = new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring", TimeSpan.FromHours(24));
        foreach (var text in new[] { "PT24H", "PT1440M", "PT86400S" })
        {
            Assert.True(timer.Matches(JsonSerializer.SerializeToElement(new
            {
                elapsed = text,
                anchor = "roundStartedAt"
            })));
        }
        foreach (var text in new[] { "PT48H", "PT024H", "P1D", "PT0H", "PT24h", "PT24H1M", "PT24", "24H" })
        {
            Assert.False(timer.Matches(JsonSerializer.SerializeToElement(new
            {
                elapsed = text,
                anchor = "roundStartedAt"
            })));
        }
        Assert.False(timer.Matches(JsonSerializer.SerializeToElement(new
        {
            elapsed = "PT24H",
            anchor = "assignedAt"
        })));
        Assert.False(timer.Matches(JsonSerializer.SerializeToElement(new
        {
            elapsed = "PT24H",
            anchor = "roundStartedAt",
            other = 1
        })));
        Assert.Throws<ReleaseFailure>(() => new WorkflowTimer("test", "start", "op", null, TimeSpan.FromTicks(1)));
        Assert.Throws<ReleaseFailure>(() => new WorkflowTimer("test", "start", "op", null, TimeSpan.Zero));
        Assert.Throws<ReleaseFailure>(() => new WorkflowCalendar("calendar", Berlin, EveryDay, []));
        Assert.Throws<ReleaseFailure>(() => new WorkflowCalendar("calendar@1", Berlin, [], []));
        Assert.Throws<ReleaseFailure>(() => new WorkflowCalendar("calendar@1", Berlin, EveryDay, []).Due(DateTimeOffset.UnixEpoch, 3651));
        Assert.Throws<ReleaseFailure>(() => timer.Due(DateTimeOffset.MaxValue));
    }
}
