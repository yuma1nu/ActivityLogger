namespace ActivityLogger;

internal enum ActivityState
{
    Active,
    Idle,
    Locked,
    Sleeping,
    Unavailable
}

internal sealed record WindowActivity(nint Handle, uint ProcessId, string App, string Process, string Title);

internal sealed record ActivityInterval(
    DateOnly Day, DateTimeOffset Start, DateTimeOffset End, ActivityState State, WindowActivity? Window);

internal sealed class ActivityTimeline(TimeZoneInfo timeZone, Action<ActivityInterval> completed)
{
    private DateTimeOffset _start;
    private DateTimeOffset _nextMidnight;
    private DateOnly _day;
    private ActivityState? _state;
    private WindowActivity? _window;

    internal ActivityState? State => _state;

    internal void Observe(
        DateTimeOffset now, WindowActivity? window, ActivityState? forcedState,
        bool paused, TimeSpan? idleFor, TimeSpan idleThreshold)
    {
        if (paused)
        {
            Stop(now);
            return;
        }

        ActivityState state = forcedState ?? (window is null ? ActivityState.Unavailable : ActivityState.Active);
        DateTimeOffset boundary = now;

        if (forcedState is null && idleFor is { } idle)
        {
            if (idle >= idleThreshold)
            {
                state = ActivityState.Idle;
                boundary = now - (idle - idleThreshold);
            }
            else if (_state == ActivityState.Idle)
            {
                boundary = now - idle;
            }
        }

        if (state != ActivityState.Active)
        {
            window = null;
        }

        if (_state is null)
        {
            Begin(now, state, window);
        }
        else if (state != _state || window != _window)
        {
            boundary = boundary < _start ? _start : boundary;
            Stop(boundary);
            Begin(boundary, state, window);
        }

        ClosePastDays(now);
    }

    internal void Stop(DateTimeOffset now)
    {
        ClosePastDays(now);
        if (Snapshot(now) is { } interval)
        {
            completed(interval);
        }

        _state = null;
        _window = null;
    }

    internal ActivityInterval? Snapshot(DateTimeOffset now) =>
        _state is { } state && now > _start ? new(_day, _start, now, state, _window) : null;

    private void Begin(DateTimeOffset start, ActivityState state, WindowActivity? window)
    {
        _start = start;
        _state = state;
        _window = window;
        _day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, timeZone).DateTime);
        _nextMidnight = StartOfDay(_day.AddDays(1));
    }

    private void ClosePastDays(DateTimeOffset now)
    {
        while (_state is { } state && now >= _nextMidnight)
        {
            if (Snapshot(_nextMidnight) is { } interval)
            {
                completed(interval);
            }

            Begin(_nextMidnight, state, _window);
        }
    }

    private DateTimeOffset StartOfDay(DateOnly day)
    {
        DateTime local = day.ToDateTime(TimeOnly.MinValue);
        while (timeZone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        TimeSpan offset = timeZone.IsAmbiguousTime(local)
            ? timeZone.GetAmbiguousTimeOffsets(local).Max()
            : timeZone.GetUtcOffset(local);
        return new(local, offset);
    }
}
