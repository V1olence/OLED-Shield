namespace OledHelper.Abstractions;

/// <summary>
/// Represents the instantaneous state of dynamic cursor hover reveal (Phase 5).
/// </summary>
public readonly record struct HoverRevealState(
    bool IsActive,
    float CursorPhysicalX,
    float CursorPhysicalY,
    float FeatherRadiusPx,
    float RevealOpacityMultiplier)
{
    public static HoverRevealState Inactive => new(false, 0f, 0f, 0f, 1f);
}

/// <summary>
/// Phase 5 Extension Point: Tracks global cursor movement and emits smooth hover-reveal transitions
/// when the pointer enters dimmed mask zones.
/// </summary>
public interface ICursorTracker : IDisposable
{
    event EventHandler<HoverRevealState>? HoverStateChanged;

    bool IsRunning { get; }
    void Start();
    void Stop();
}
