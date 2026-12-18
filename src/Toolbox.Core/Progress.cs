namespace Toolbox.Core;

/// <summary>
/// Structured progress for the run's progress bar. Tools that don't use it still compile and run
/// (the run context defaults to <see cref="NullStepProgress"/>). Log lines are separate: keep writing them.
/// </summary>
public interface IStepProgress
{
    /// <summary>A countable step: <paramref name="current"/> of <paramref name="total"/> are finished (0..total).</summary>
    void Report(string step, int current, int total);

    /// <summary>A step with no count (waiting on Claude, reading a PDF): the bar shows as indeterminate.</summary>
    void Working(string step);
}

/// <summary>Ignores every report (tests and hosts without a progress bar).</summary>
public sealed class NullStepProgress : IStepProgress
{
    public static readonly NullStepProgress Instance = new();
    private NullStepProgress() { }
    public void Report(string step, int current, int total) { }
    public void Working(string step) { }
}

public enum ProgressState { Idle, Running, Complete, Failed, Cancelled }

/// <summary>
/// The progress bar's math: percent, elapsed time and estimated time left. No UI types, so it is tested headless.
/// The estimate uses the pace of the current countable phase (same total, count not going back), including any
/// indeterminate waits inside it, e.g. the Claude call between "sheet 1 of 5" and "sheet 2 of 5".
/// </summary>
public sealed class ProgressModel(Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.Now);
    private DateTimeOffset _start, _end, _phaseStart;
    private int _phaseTotal, _phaseBase, _phaseLast;
    private bool _structured, _waiting;
    private double? _legacyFraction;

    public ProgressState State { get; private set; } = ProgressState.Idle;
    public string Step { get; private set; } = "";
    public int Current { get; private set; }
    /// <summary>0 while the step has no count.</summary>
    public int Total { get; private set; }

    public bool IsRunning => State == ProgressState.Running;
    public bool HasCount => Total > 0;

    /// <summary>True while running and nothing gives a fraction (no count, no legacy fraction).</summary>
    public bool IsIndeterminate => IsRunning && !HasCount && (_waiting || _structured || _legacyFraction is null);

    /// <summary>0..1.</summary>
    public double Percent =>
        State == ProgressState.Complete ? 1 :
        HasCount ? Math.Clamp((double)Current / Total, 0, 1) :
        !_structured && !_waiting && _legacyFraction is { } f ? Math.Clamp(f, 0, 1) :
        0;

    public TimeSpan Elapsed => State == ProgressState.Idle ? TimeSpan.Zero : ((IsRunning ? _now() : _end) - _start);

    /// <summary>Estimated time left in the current countable step, or null when it can't be estimated yet.</summary>
    public TimeSpan? Remaining
    {
        get
        {
            if (!IsRunning || !HasCount || Current >= Total) return null;
            var done = Current - _phaseBase;
            if (done <= 0) return null;
            var spent = _now() - _phaseStart;
            if (spent <= TimeSpan.Zero) return null;
            return TimeSpan.FromTicks(spent.Ticks / done * (Total - Current));
        }
    }

    public void Start(string step = "Starting")
    {
        _start = _now();
        _end = _start;
        State = ProgressState.Running;
        Step = step;
        Current = Total = 0;
        _phaseTotal = _phaseBase = _phaseLast = 0;
        _structured = _waiting = false;
        _legacyFraction = null;
    }

    public void Report(string step, int current, int total)
    {
        if (!IsRunning) return;
        _structured = true;
        _waiting = false;
        Step = step;
        if (total <= 0) { Total = 0; Current = 0; return; }
        current = Math.Clamp(current, 0, total);
        if (total != _phaseTotal || current < _phaseLast)
        {
            _phaseTotal = total;
            _phaseBase = current;
            _phaseStart = _now();
        }
        _phaseLast = current;
        Current = current;
        Total = total;
    }

    public void Working(string step)
    {
        if (!IsRunning) return;
        _structured = true;
        _waiting = false;
        Step = step;
        Current = Total = 0; // the phase is remembered, so a count that resumes keeps its pace
    }

    /// <summary>The tool is waiting on the user (a question or a review): no count, no estimate.</summary>
    public void WaitForUser(string step)
    {
        if (!IsRunning) return;
        _waiting = true;
        Step = step;
        Current = Total = 0;
    }

    /// <summary>The user answered: the tool works on until its next report.</summary>
    public void Resume()
    {
        if (!IsRunning || !_waiting) return;
        _waiting = false;
        Step = "Working";
    }

    public bool IsWaitingForUser => IsRunning && _waiting;

    /// <summary>
    /// A log line from <c>IToolHost.Progress</c>. Until the tool sends structured progress it becomes the step text
    /// and its overall fraction moves the bar; after that the structured steps own the card (log lines stay in the log).
    /// </summary>
    public void Message(string message, double? fraction)
    {
        if (!IsRunning || _structured) return;
        if (!string.IsNullOrWhiteSpace(message)) { Step = message; _waiting = false; }
        if (fraction is { } f) _legacyFraction = f;
    }

    public void Finish(ProgressState state, string? step = null)
    {
        if (state is ProgressState.Idle or ProgressState.Running) throw new ArgumentOutOfRangeException(nameof(state));
        if (State == ProgressState.Idle) _start = _now();
        _end = _now();
        _waiting = false;
        State = state;
        if (step is not null) Step = step;
        if (state == ProgressState.Complete && HasCount) Current = Total;
    }

    public void Reset()
    {
        State = ProgressState.Idle;
        Step = "";
        Current = Total = 0;
        _structured = _waiting = false;
        _legacyFraction = null;
    }

    /// <summary>"0:42", "12:05", "1:02:09".</summary>
    public static string FormatElapsed(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    /// <summary>"less than a minute left", "about 3 min left", "about 1 h 20 min left".</summary>
    public static string FormatRemaining(TimeSpan t)
    {
        if (t < TimeSpan.FromSeconds(60)) return "less than a minute left";
        var mins = (int)Math.Round(t.TotalMinutes);
        if (mins < 60) return $"about {mins} min left";
        return $"about {mins / 60} h {mins % 60} min left";
    }
}
