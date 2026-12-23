namespace Kobracharmer;

/// <summary>
/// When to look at the plate while the queue waits for it, and when an empty plate may confirm itself.
/// The first look comes shortly after the print, and is all there is without automatic continuing. With it,
/// the camera keeps looking every minute while a job is waiting, and two empty plates in a row confirm: one
/// could be a moment in which someone is still busy at the printer.
/// </summary>
internal sealed class PlateWatch(DateTimeOffset waitingFrom)
{
    /// <summary>Lets the printer finish moving first.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    /// <summary>Two looks further apart than this don't count as "in a row".</summary>
    internal static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(3);

    private DateTimeOffset? _lastLook;
    private bool _lastWasEmpty;

    public bool Due(DateTimeOffset now, bool autoConfirm, bool jobWaiting) => _lastLook is { } last
        ? autoConfirm && jobWaiting && now - last >= Interval
        : now - waitingFrom >= SettleDelay;

    /// <summary>Notes what the camera saw; true when the plate may be confirmed.</summary>
    public bool Record(string status, DateTimeOffset now, bool autoConfirm)
    {
        var empty = status == PlateCheckResult.Empty;
        var confirm = autoConfirm && empty && _lastWasEmpty && now - _lastLook <= MaxGap;
        _lastWasEmpty = empty;
        _lastLook = now;
        return confirm;
    }
}
