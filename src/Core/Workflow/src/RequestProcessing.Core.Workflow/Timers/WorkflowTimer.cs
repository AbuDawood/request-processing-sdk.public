using System.Globalization;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Timers;

/// <summary>Pins the schedule and conditional request for a single named timer on a visit.</summary>
public sealed class WorkflowTimer
{
    private readonly WorkflowCalendar? calendar;
    private readonly TimeSpan elapsed;
    private readonly int days;

    /// <summary>Enables an exact positive elapsed interval expressed in whole hours, minutes or seconds.</summary>
    /// <param name="name">Source timer name.</param>
    /// <param name="anchor">Name of the trusted business timestamp.</param>
    /// <param name="request">Capability requested when due.</param>
    /// <param name="target">Destination state, absent for a request without re-entry.</param>
    /// <param name="elapsed">Elapsed interval without any local clock adjustment.</param>
    public WorkflowTimer(string name, string anchor, string request, string? target, TimeSpan elapsed)
        : this(name, anchor, request, target, elapsed, 0, null)
    {
        if (elapsed <= TimeSpan.Zero || elapsed.Ticks % TimeSpan.TicksPerSecond != 0 ||
            !new[] { TimeSpan.TicksPerHour, TimeSpan.TicksPerMinute, TimeSpan.TicksPerSecond }
                .Any(unit => elapsed.Ticks % unit == 0 && elapsed.Ticks / unit <= 99999999))
        {
            throw new ReleaseFailure("invalid-elapsed");
        }
    }

    /// <summary>Enables an explicitly versioned working-day clock.</summary>
    /// <param name="name">Source timer name.</param>
    /// <param name="anchor">Name of the trusted business timestamp.</param>
    /// <param name="request">Capability requested when due.</param>
    /// <param name="target">Destination state, absent for a request without re-entry.</param>
    /// <param name="workingDays">Number of eligible working dates to advance.</param>
    /// <param name="calendar">Original reviewed calendar snapshot.</param>
    public WorkflowTimer(string name, string anchor, string request, string? target, int workingDays, WorkflowCalendar calendar)
        : this(name, anchor, request, target, default, workingDays, calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        if (workingDays is < 1 or > 3650)
        {
            throw new ReleaseFailure("invalid-working-days");
        }
    }

    private WorkflowTimer(string name, string anchor, string request, string? target,
        TimeSpan elapsed, int days, WorkflowCalendar? calendar)
    {
        Name = CapabilityRef.Name(name);
        Anchor = CapabilityRef.Name(anchor);
        Request = CapabilityRef.Name(request);
        Target = target is null ? null : CapabilityRef.Name(target);
        this.calendar = calendar;
        this.elapsed = elapsed;
        this.days = days;
        Digest = WorkflowDataCodec.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Name,
            Anchor,
            Request,
            Target,
            elapsed.Ticks,
            days,
            Calendar = calendar?.Digest
        }));
    }

    /// <summary>Identifies this timer within its source occurrence.</summary>
    public string Name
    {
        get;
    }

    /// <summary>Names the host timestamp supplying the original anchor.</summary>
    public string Anchor
    {
        get;
    }

    /// <summary>Names the checked operation to request when the wake commits.</summary>
    public string Request
    {
        get;
    }

    /// <summary>Names the authored destination, absent for request-only reminders.</summary>
    public string? Target
    {
        get;
    }

    /// <summary>Identifies the installed calendar when locating a rejected working-day schedule.</summary>
    internal string? Calendar => calendar?.Reference;

    /// <summary>Identifies the exact schedule, request and calendar dependency.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Compares an authored schedule to the independent installed timer.</summary>
    /// <param name="authoredSchedule">One release timer declaration.</param>
    /// <returns>True only when the complete schedule agrees with the trusted policy.</returns>
    public bool Matches(JsonElement authoredSchedule) => Matches(authoredSchedule, out _);

    /// <summary>Separates an unauthorized elapsed interval from a malformed or unrelated timer rule.</summary>
    /// <param name="authoredSchedule">One release timer declaration.</param>
    /// <param name="elapsedConflict">True only for a valid elapsed schedule with a different duration.</param>
    /// <returns>True when the complete schedule matches the installed timer.</returns>
    internal bool Matches(JsonElement authoredSchedule, out bool elapsedConflict)
    {
        elapsedConflict = false;
        if (authoredSchedule.ValueKind != JsonValueKind.Object ||
            !authoredSchedule.TryGetProperty("anchor", out var source) || source.ValueKind != JsonValueKind.String ||
            source.GetString() != Anchor)
        {
            return false;
        }
        if (calendar != null)
        {
            return authoredSchedule.EnumerateObject().Count() == 3
                && authoredSchedule.TryGetProperty("calendar", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() == calendar.Reference
                && authoredSchedule.TryGetProperty("workingDays", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var value) && value == days;
        }
        if (authoredSchedule.EnumerateObject().Count() != 2 ||
            !authoredSchedule.TryGetProperty("elapsed", out var amount) || amount.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var text = amount.GetString()!;
        if (text.Length is < 4 or > 11 || !text.StartsWith("PT", StringComparison.Ordinal) || text[2] == '0' ||
            !int.TryParse(text.AsSpan(2, text.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
        {
            return false;
        }
        var unit = text[^1] switch
        {
            'H' => TimeSpan.TicksPerHour,
            'M' => TimeSpan.TicksPerMinute,
            'S' => TimeSpan.TicksPerSecond,
            _ => 0L
        };
        if (unit == 0)
        {
            return false;
        }
        elapsedConflict = elapsed.Ticks != unit * size;
        return !elapsedConflict;
    }

    /// <summary>Computes one absolute deadline for storage at visit entry.</summary>
    /// <param name="anchor">Original trusted business timestamp.</param>
    /// <returns>The UTC deadline, independent of discovery and dispatch times.</returns>
    public DateTimeOffset Due(DateTimeOffset anchor)
    {
        if (calendar != null)
        {
            return calendar.Due(anchor, days);
        }
        if (anchor.UtcTicks > DateTime.MaxValue.Ticks - elapsed.Ticks)
        {
            throw new ReleaseFailure("invalid-deadline");
        }
        return anchor.ToUniversalTime().Add(elapsed);
    }
}
