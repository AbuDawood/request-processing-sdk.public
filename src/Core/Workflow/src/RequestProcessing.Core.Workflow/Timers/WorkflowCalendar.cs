using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Timers;

/// <summary>Chooses how a calendar resolves a repeated local time at the end of daylight saving.</summary>
public enum RepeatedTime
{
    /// <summary>Require an unambiguous local deadline.</summary>
    Reject,
    /// <summary>Choose the first occurrence of the local time.</summary>
    Earlier,
    /// <summary>Choose the second occurrence of the local time.</summary>
    Later
}

/// <summary>Freezes one named working calendar and the effective time zone rules used by a release.</summary>
public sealed class WorkflowCalendar
{
    private readonly TimeZoneInfo zone;
    private readonly FrozenSet<DayOfWeek> weekdays;
    private readonly FrozenSet<DateOnly> holidays;
    private readonly RepeatedTime repeated;

    /// <summary>Captures immutable working dates and an explicit repeated-time policy.</summary>
    /// <param name="reference">Versioned calendar name in the release.</param>
    /// <param name="zone">Installed time zone with the reviewed adjustment rules.</param>
    /// <param name="weekdays">Days normally eligible for work.</param>
    /// <param name="holidays">Local dates excluded from the eligible days.</param>
    /// <param name="repeated">How to resolve an ambiguous local deadline. Missing times always fail.</param>
    public WorkflowCalendar(string reference, TimeZoneInfo zone, IEnumerable<DayOfWeek> weekdays,
        IEnumerable<DateOnly> holidays, RepeatedTime repeated = RepeatedTime.Reject)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(weekdays);
        ArgumentNullException.ThrowIfNull(holidays);
        this.weekdays = weekdays.ToFrozenSet();
        this.holidays = holidays.ToFrozenSet();
        if (reference is null || !Regex.IsMatch(reference, @"\A[A-Za-z][A-Za-z0-9_.-]{0,79}@[1-9][0-9]{0,8}\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)
            || this.weekdays.Count == 0 || this.weekdays.Any(day => !Enum.IsDefined(day)) || !Enum.IsDefined(repeated))
        {
            throw new ReleaseFailure("invalid-calendar");
        }

        Reference = reference;
        this.zone = zone;
        this.repeated = repeated;
        Digest = WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            reference,
            zone.Id,
            zone.BaseUtcOffset,
            Rules = zone.GetAdjustmentRules(),
            Weekdays = this.weekdays.Order(),
            Holidays = this.holidays.Order(),
            repeated
        }));
    }

    /// <summary>Identifies the calendar revision named by the release.</summary>
    public string Reference
    {
        get;
    }

    /// <summary>Pins the effective rules including holidays and the choice for repeated times.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Counts eligible dates strictly after the anchor date, preserving local wall time.</summary>
    /// <param name="anchor">Trusted timestamp, interpreted in the pinned zone.</param>
    /// <param name="workingDays">Positive count of working dates in the supported language range.</param>
    /// <returns>The one absolute UTC instant accepted for this clock.</returns>
    public DateTimeOffset Due(DateTimeOffset anchor, int workingDays)
    {
        if (workingDays is < 1 or > 3650)
        {
            throw new ReleaseFailure("invalid-working-days");
        }
        var local = TimeZoneInfo.ConvertTime(anchor, zone).DateTime;
        while (workingDays > 0)
        {
            if (local.Date == DateTime.MaxValue.Date)
            {
                throw new ReleaseFailure("invalid-deadline");
            }
            local = local.AddDays(1);
            if (weekdays.Contains(local.DayOfWeek) && !holidays.Contains(DateOnly.FromDateTime(local)))
            {
                workingDays--;
            }
        }
        if (zone.IsInvalidTime(local))
        {
            throw new ReleaseFailure("missing-local-time");
        }
        var offset = zone.GetUtcOffset(local);
        if (zone.IsAmbiguousTime(local))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            offset = repeated switch
            {
                RepeatedTime.Earlier => offsets.Max(),
                RepeatedTime.Later => offsets.Min(),
                _ => throw new ReleaseFailure("ambiguous-local-time")
            };
        }
        var utc = local.Ticks - offset.Ticks;
        if (utc <= anchor.UtcTicks || utc > DateTime.MaxValue.Ticks)
        {
            throw new ReleaseFailure("invalid-deadline");
        }
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }
}
