namespace OccipLab.Connector.Presentation;

/// <summary>Where an action of the window is: asked of the service and not answered yet, finished, or refused.</summary>
public enum ActivityPhase
{
    Running,
    Done,
    Failed,
}

/// <summary>What the bell in the window's header shows: nothing, a spinner, a green check, or a red dot.</summary>
public enum BellState
{
    Idle,
    Busy,
    Done,
    Failed,
}

/// <summary>The words of one kind of action, kept apart from the code that runs it so the window, the popup and the tests say the same thing.</summary>
/// <param name="Key">Names the action for the repeat-click guard: a second request with the key of one that is still running is ignored.</param>
/// <param name="RunningText">"Pausing new work...".</param>
/// <param name="RunningDetail">One line under it while it runs.</param>
/// <param name="RunningFooter">The short sentence at the foot of the popup while it runs.</param>
/// <param name="DoneText">"Paused new work".</param>
/// <param name="DoneDetail">One line of outcome under it.</param>
/// <param name="FailedText">"Could not pause new work".</param>
public sealed record ActivitySpec(
    string Key,
    string RunningText,
    string RunningDetail,
    string RunningFooter,
    string DoneText,
    string DoneDetail,
    string FailedText);

/// <summary>The action the bell and the popup are about: its words, how far it got and, when it failed, the service's own sentence.</summary>
public sealed class CurrentAction
{
    internal CurrentAction(ActivitySpec spec, DateTimeOffset startedAt)
    {
        Spec = spec;
        StartedAt = startedAt;
    }

    public ActivitySpec Spec { get; }

    public ActivityPhase Phase { get; internal set; } = ActivityPhase.Running;

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset? FinishedAt { get; internal set; }

    /// <summary>The sentence a refused action ended with; null while it runs and after it worked.</summary>
    public string? Problem { get; internal set; }
}

/// <summary>What the popup draws, worked out from the tracker at one moment.</summary>
public sealed record ActivityView(
    BellState Bell,
    string BellName,
    ActivityPhase? Phase,
    string Title,
    string? Detail,
    string? Elapsed,
    string? Footer,
    bool CanClear,
    bool CanRetry)
{
    /// <summary>True when there is an action to show; false for the empty popup.</summary>
    public bool HasAction => Phase is not null;
}

/// <summary>
/// The window's one in-progress model (bug 59). Every action the window sends goes through <see cref="Begin"/> and <see cref="Complete"/>, so there is one place
/// that says what is happening: the bell, the popup, the label on the pressed button and the repeat-click guard all read it. It holds the latest action; a
/// finished one stays until it is cleared or another starts, but the green check on the bell lasts <see cref="CheckLifetime"/> and waits while the popup is open.
/// It never touches a control, so it is tested without a desktop and a later Linux window can use it.
/// </summary>
public sealed class ActivityTracker(Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long the green check stays on the bell after an action finished (the time the popup is open does not count).</summary>
    public static readonly TimeSpan CheckLifetime = TimeSpan.FromSeconds(8);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private bool _popupOpen;
    private TimeSpan _checkLeft;
    private DateTimeOffset? _checkCountingSince;

    /// <summary>Raised on the thread that changed something, so a window can redraw the bell and the buttons.</summary>
    public event Action? Changed;

    /// <summary>The latest action, or null when nothing was started or the last one was cleared.</summary>
    public CurrentAction? Current { get; private set; }

    /// <summary>True while an action with this key is running (the repeat-click guard).</summary>
    public bool IsRunning(string key) => _running.Contains(key);

    /// <summary>Starts an action. Answers null, and changes nothing, when one with the same key is still running.</summary>
    public CurrentAction? Begin(ActivitySpec spec)
    {
        if (!_running.Add(spec.Key))
        {
            return null;
        }

        Current = new CurrentAction(spec, _clock());
        _checkLeft = TimeSpan.Zero;
        _checkCountingSince = null;
        Changed?.Invoke();
        return Current;
    }

    /// <summary>Ends an action: with the service's sentence when it was refused, with null when it worked.</summary>
    public void Complete(CurrentAction action, string? problem)
    {
        _running.Remove(action.Spec.Key);
        action.FinishedAt = _clock();
        action.Problem = problem;
        action.Phase = problem is null ? ActivityPhase.Done : ActivityPhase.Failed;

        // A newer action that is still running keeps the bell; this one's outcome is not lost on the screen, the window shows a refusal in its band.
        if (ReferenceEquals(Current, action) || Current is not { Phase: ActivityPhase.Running })
        {
            Current = action;
            _checkLeft = problem is null ? CheckLifetime : TimeSpan.Zero;
            _checkCountingSince = problem is null && !_popupOpen ? _clock() : null;
        }

        Changed?.Invoke();
    }

    /// <summary>Forgets a finished action ("Clear", "Dismiss"). An action that is still running cannot be cleared.</summary>
    public void Clear()
    {
        if (Current is null or { Phase: ActivityPhase.Running })
        {
            return;
        }

        Current = null;
        _checkLeft = TimeSpan.Zero;
        _checkCountingSince = null;
        Changed?.Invoke();
    }

    /// <summary>Tells the tracker the popup opened or closed: the check on the bell does not run down while it is open.</summary>
    public void SetPopupOpen(bool open)
    {
        if (open == _popupOpen)
        {
            return;
        }

        var now = _clock();
        if (open)
        {
            _checkLeft = CheckRemaining(now);
            _checkCountingSince = null;
        }
        else if (Current is { Phase: ActivityPhase.Done } && _checkLeft > TimeSpan.Zero)
        {
            _checkCountingSince = now;
        }

        _popupOpen = open;
        Changed?.Invoke();
    }

    /// <summary>What the bell and the popup show now.</summary>
    public ActivityView View()
    {
        var now = _clock();
        if (Current is not { } action)
        {
            return new ActivityView(BellState.Idle, "Activity", null, string.Empty, null, null, null, false, false);
        }

        var left = CheckRemaining(now);
        switch (action.Phase)
        {
            case ActivityPhase.Running:
                return new ActivityView(
                    BellState.Busy, "Activity, working", action.Phase, action.Spec.RunningText, action.Spec.RunningDetail,
                    ElapsedText(now - action.StartedAt), action.Spec.RunningFooter, false, false);
            case ActivityPhase.Failed:
                return new ActivityView(
                    BellState.Failed, "Activity, something failed", action.Phase, action.Spec.FailedText, action.Problem, null,
                    "The red band above keeps this text.", true, true);
            default:
                var seconds = (int)Math.Ceiling(left.TotalSeconds);
                return new ActivityView(
                    left > TimeSpan.Zero ? BellState.Done : BellState.Idle,
                    left > TimeSpan.Zero ? "Activity, done" : "Activity",
                    action.Phase, action.Spec.DoneText, action.Spec.DoneDetail, null,
                    left > TimeSpan.Zero ? $"The check on the bell clears by itself in {seconds} s." : null,
                    true, false);
        }
    }

    /// <summary>m:ss, with minutes past nine as they come ("12:05").</summary>
    public static string ElapsedText(TimeSpan elapsed)
    {
        var seconds = (int)Math.Max(0, elapsed.TotalSeconds);
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    private TimeSpan CheckRemaining(DateTimeOffset now)
    {
        if (_checkCountingSince is not { } since)
        {
            return _checkLeft;
        }

        var left = _checkLeft - (now - since);
        return left < TimeSpan.Zero ? TimeSpan.Zero : left;
    }
}
