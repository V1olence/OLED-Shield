using System.Diagnostics;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Models;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledHelper.Rendering;

/// <summary>
/// Zero-allocation adaptive background cursor hover controller for Independent Layers Mode.
/// - Value-type <see cref="LayerHoverSlot"/> array iterated via <see cref="Span{T}"/> (0 heap allocations per check).
/// - Precomputed padded screen-space union bounding box (<see cref="PixelRect"/>) rejects out-of-region mouse movement
///   in O(1) without locking or per-layer grid lookups, backing off polling frequency automatically.
/// - Coalesced pre-allocated command ring + cached delegate dispatches to the UI thread with 0 closures or List allocations.
/// </summary>
public sealed unsafe class IndependentLayerHoverController : IDisposable
{
    public readonly record struct TrackedLayer(Guid LayerId, LayerAlphaHitMap HitMap);

    private readonly record struct PendingAnimationCommand(
        Guid LayerId,
        float FromOpacity,
        float ToOpacity,
        double DurationSeconds);

    private struct LayerHoverSlot
    {
        public Guid LayerId;
        public LayerAlphaHitMap HitMap;
        public float AnimFrom;
        public float AnimTo;
        public long AnimStartTicks;
        public double AnimDurationSec;
        public bool DesiredRevealed;
        public long PendingSinceTicks;
        public bool HasPending;
        public bool PendingTargetRevealed;

        public readonly float EvaluateCurrentOpacity(long nowTicks)
        {
            if (AnimDurationSec <= 0.0001)
            {
                return AnimTo;
            }

            double elapsed = (nowTicks - AnimStartTicks) / (double)Stopwatch.Frequency;
            if (elapsed <= 0.0) return AnimFrom;
            if (elapsed >= AnimDurationSec) return AnimTo;

            double u = elapsed / AnimDurationSec;
            double smooth = u * u * (3.0 - (2.0 * u));
            return (float)Math.Clamp(AnimFrom + ((AnimTo - AnimFrom) * smooth), 0.0, 1.0);
        }
    }

    private const int InsideRegionPollMs = 20;
    private const int OutsideRegionMovingPollMs = 120;
    private const int StationaryInitialPollMs = 80;
    private const int StationaryMaxPollMs = 350;
    private const int HiddenCursorPollMs = 400;
    private const int UnionBoundsPaddingPx = 96;
    private static readonly uint CursorInfoByteSize = (uint)sizeof(CURSORINFO);

    private readonly Dispatcher _dispatcher;
    private readonly IOverlayRenderer _renderer;
    private readonly object _sync = new();
    private readonly Action _dispatchAnimationsDelegate;
    private readonly Action _dispatchResetDelegate;

    private LayerHoverSlot[] _slots = new LayerHoverSlot[8];
    private int _slotCount;

    private PendingAnimationCommand[] _pendingCommands = new PendingAnimationCommand[16];
    private int _pendingCommandCount;
    private Guid[] _pendingResetIds = new Guid[16];
    private int _pendingResetCount;

    private int _uiAnimDispatchQueued;
    private int _uiResetDispatchQueued;

    private MonitorDescriptor? _monitor;
    private PixelRect _paddedScreenUnionBounds;
    private volatile bool _anyRevealedOrPending;
    private double _fadeOutDelaySec = 0.15;
    private double _fadeInDelaySec = 0.15;
    private double _fadeDurationSec = 0.25;

    private ManualResetEventSlim? _stopSignal;
    private Thread? _workerThread;
    private volatile bool _isRunning;
    private bool _disposed;

    public IndependentLayerHoverController(Dispatcher dispatcher, IOverlayRenderer renderer)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _dispatchAnimationsDelegate = DrainPendingAnimationsOnUiThread;
        _dispatchResetDelegate = DrainPendingResetsOnUiThread;
    }

    public bool IsRunning => _isRunning;

    public int TrackedLayerCount
    {
        get
        {
            lock (_sync)
            {
                return _slotCount;
            }
        }
    }

    public void Configure(
        IReadOnlyList<TrackedLayer> trackedLayers,
        MonitorDescriptor monitor,
        int fadeOutDelayMs,
        int fadeInDelayMs,
        int fadeDurationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool shouldStop = false;
        lock (_sync)
        {
            int count = trackedLayers.Count;
            if (_slots.Length < count)
            {
                _slots = new LayerHoverSlot[Math.Max(count, _slots.Length * 2)];
            }
            if (_pendingCommands.Length < count * 2)
            {
                _pendingCommands = new PendingAnimationCommand[Math.Max(16, count * 2)];
            }
            if (_pendingResetIds.Length < count)
            {
                _pendingResetIds = new Guid[Math.Max(16, count)];
            }

            _slotCount = count;
            _pendingCommandCount = 0;
            _anyRevealedOrPending = false;
            _monitor = monitor;
            _fadeOutDelaySec = Math.Clamp(fadeOutDelayMs, 0, 5000) / 1000.0;
            _fadeInDelaySec = Math.Clamp(fadeInDelayMs, 0, 5000) / 1000.0;
            _fadeDurationSec = Math.Clamp(fadeDurationMs, 50, 3000) / 1000.0;

            for (int i = 0; i < count; i++)
            {
                TrackedLayer src = trackedLayers[i];
                _slots[i] = new LayerHoverSlot
                {
                    LayerId = src.LayerId,
                    HitMap = src.HitMap,
                    AnimFrom = 1f,
                    AnimTo = 1f
                };
            }

            RecomputePaddedScreenUnionBoundsLocked(monitor);

            if (_slotCount == 0 && _isRunning)
            {
                shouldStop = true;
            }
        }

        if (shouldStop)
        {
            Stop();
        }
    }

    public void UpdateMonitorOffset(MonitorDescriptor monitor)
    {
        lock (_sync)
        {
            _monitor = monitor;
            RecomputePaddedScreenUnionBoundsLocked(monitor);
        }
    }

    private void RecomputePaddedScreenUnionBoundsLocked(MonitorDescriptor monitor)
    {
        PixelRect localUnion = PixelRect.Empty;
        ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
        for (int i = 0; i < slots.Length; i++)
        {
            localUnion = localUnion.Union(slots[i].HitMap.MonitorBounds);
        }

        if (localUnion.IsEmpty)
        {
            _paddedScreenUnionBounds = PixelRect.Empty;
            return;
        }

        var screenUnion = new PixelRect(
            monitor.Left + localUnion.Left,
            monitor.Top + localUnion.Top,
            monitor.Left + localUnion.Right,
            monitor.Top + localUnion.Bottom);

        _paddedScreenUnionBounds = screenUnion.Inflate(UnionBoundsPaddingPx, UnionBoundsPaddingPx);
    }

    public void Clear()
    {
        Stop();
        lock (_sync)
        {
            Array.Clear(_slots, 0, _slotCount);
            _slotCount = 0;
            _pendingCommandCount = 0;
            _anyRevealedOrPending = false;
            _monitor = null;
            _paddedScreenUnionBounds = PixelRect.Empty;
        }
    }

    public void Start()
    {
        if (_disposed) return;

        lock (_sync)
        {
            if (_isRunning || _slotCount == 0 || _monitor is null)
            {
                return;
            }

            _isRunning = true;
            var stopSignal = new ManualResetEventSlim(false);
            _stopSignal = stopSignal;

            var thread = new Thread(WorkerEntryPoint)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "OledHelperHoverTracker"
            };
            _workerThread = thread;
            thread.Start(stopSignal);
        }
    }

    public void Stop(bool resetOpacitiesToVisible = false)
    {
        ManualResetEventSlim? signalToSet = null;
        Thread? threadToJoin = null;

        lock (_sync)
        {
            if (_isRunning)
            {
                _isRunning = false;
                signalToSet = _stopSignal;
                threadToJoin = _workerThread;
                _stopSignal = null;
                _workerThread = null;
            }
        }

        if (signalToSet is not null)
        {
            signalToSet.Set();
            if (threadToJoin is not null && threadToJoin != Thread.CurrentThread)
            {
                threadToJoin.Join(millisecondsTimeout: 150);
            }
            signalToSet.Dispose();
        }

        if (resetOpacitiesToVisible && _renderer.HasIndependentLayers)
        {
            bool hasResets = false;
            lock (_sync)
            {
                _pendingCommandCount = 0;
                _pendingResetCount = 0;
                _anyRevealedOrPending = false;
                Span<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
                for (int i = 0; i < slots.Length; i++)
                {
                    ref LayerHoverSlot slot = ref slots[i];
                    slot.HasPending = false;
                    if (slot.DesiredRevealed || slot.AnimTo < 0.999f)
                    {
                        slot.DesiredRevealed = false;
                        slot.AnimFrom = 1f;
                        slot.AnimTo = 1f;
                        slot.AnimDurationSec = 0;
                        _pendingResetIds[_pendingResetCount++] = slot.LayerId;
                        hasResets = true;
                    }
                }
            }

            if (hasResets)
            {
                if (_dispatcher.CheckAccess())
                {
                    DrainPendingResetsOnUiThread();
                }
                else if (Interlocked.CompareExchange(ref _uiResetDispatchQueued, 1, 0) == 0)
                {
                    _dispatcher.BeginInvoke(_dispatchResetDelegate);
                }
            }
        }
    }

    private void WorkerEntryPoint(object? state)
    {
        if (state is ManualResetEventSlim stopSignal)
        {
            WorkerLoop(stopSignal);
        }
    }

    private void WorkerLoop(ManualResetEventSlim stopSignal)
    {
        int lastX = int.MinValue;
        int lastY = int.MinValue;
        bool wasCursorVisible = true;
        int currentSleepMs = StationaryInitialPollMs;

        while (!stopSignal.Wait(currentSleepMs))
        {
            if (!_isRunning || _disposed)
            {
                break;
            }

            var cursorInfo = new CURSORINFO { cbSize = CursorInfoByteSize };
            bool cursorVisible = PInvoke.GetCursorInfo(ref cursorInfo) &&
                                 (cursorInfo.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0;

            if (!cursorVisible)
            {
                if (wasCursorVisible || _anyRevealedOrPending)
                {
                    long hiddenTicks = Stopwatch.GetTimestamp();
                    if (EvaluateAndQueueCommands(false, 0, 0, hiddenTicks, out bool pendingWhenHidden))
                    {
                        ScheduleUiAnimationDrain();
                    }
                    currentSleepMs = pendingWhenHidden ? InsideRegionPollMs : HiddenCursorPollMs;
                }
                else
                {
                    currentSleepMs = HiddenCursorPollMs;
                }

                wasCursorVisible = false;
                continue;
            }

            int screenX = cursorInfo.ptScreenPos.X;
            int screenY = cursorInfo.ptScreenPos.Y;
            bool cursorMoved = !wasCursorVisible || screenX != lastX || screenY != lastY;
            wasCursorVisible = true;

            // Fast path 1: Stationary cursor with no pending delay timer -> zero hit-testing, progressive sleep backoff!
            if (!cursorMoved && !_anyRevealedOrPending)
            {
                currentSleepMs = Math.Min(StationaryMaxPollMs, currentSleepMs + 60);
                continue;
            }

            // Fast path 2: Stationary cursor over an already-revealed layer with no pending timer -> back off cleanly!
            if (!cursorMoved)
            {
                long checkTicks = Stopwatch.GetTimestamp();
                if (EvaluateAndQueueCommands(true, screenX, screenY, checkTicks, out bool stillPending))
                {
                    ScheduleUiAnimationDrain();
                }

                currentSleepMs = stillPending
                    ? InsideRegionPollMs
                    : Math.Min(StationaryMaxPollMs, Math.Max(StationaryInitialPollMs, currentSleepMs + 60));
                continue;
            }

            lastX = screenX;
            lastY = screenY;

            // Fast path 3: Cursor moved, but is outside the padded union bounding box of all dimmed layers
            // and no layer is currently revealed or waiting on a delay -> O(1) bounds reject without lock or grid reads!
            PixelRect paddedBounds = _paddedScreenUnionBounds;
            if (!_anyRevealedOrPending && !paddedBounds.Contains(screenX, screenY))
            {
                currentSleepMs = OutsideRegionMovingPollMs;
                continue;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            if (EvaluateAndQueueCommands(true, screenX, screenY, nowTicks, out bool anyPendingDelay))
            {
                ScheduleUiAnimationDrain();
            }

            currentSleepMs = (anyPendingDelay || paddedBounds.Contains(screenX, screenY))
                ? InsideRegionPollMs
                : OutsideRegionMovingPollMs;
        }
    }

    private void ScheduleUiAnimationDrain()
    {
        if (Interlocked.CompareExchange(ref _uiAnimDispatchQueued, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(_dispatchAnimationsDelegate);
        }
    }

    private void DrainPendingAnimationsOnUiThread()
    {
        Interlocked.Exchange(ref _uiAnimDispatchQueued, 0);
        if (_disposed || !_renderer.HasIndependentLayers)
        {
            return;
        }

        Span<PendingAnimationCommand> localCommands = stackalloc PendingAnimationCommand[32];
        PendingAnimationCommand[]? overflowArray = null;
        int count;

        lock (_sync)
        {
            count = _pendingCommandCount;
            if (count == 0)
            {
                return;
            }

            if (count <= localCommands.Length)
            {
                _pendingCommands.AsSpan(0, count).CopyTo(localCommands);
            }
            else
            {
                overflowArray = new PendingAnimationCommand[count];
                _pendingCommands.AsSpan(0, count).CopyTo(overflowArray);
            }
            _pendingCommandCount = 0;
        }

        ReadOnlySpan<PendingAnimationCommand> batch = overflowArray is not null
            ? overflowArray.AsSpan(0, count)
            : localCommands[..count];

        for (int i = 0; i < batch.Length; i++)
        {
            ref readonly PendingAnimationCommand cmd = ref batch[i];
            _renderer.AnimateIndependentLayerOpacity(
                cmd.LayerId,
                cmd.FromOpacity,
                cmd.ToOpacity,
                cmd.DurationSeconds,
                commit: false);
        }

        _renderer.CommitComposition();
    }

    private void DrainPendingResetsOnUiThread()
    {
        Interlocked.Exchange(ref _uiResetDispatchQueued, 0);
        if (_disposed || !_renderer.HasIndependentLayers)
        {
            return;
        }

        Span<Guid> localIds = stackalloc Guid[32];
        Guid[]? overflowIds = null;
        int count;

        lock (_sync)
        {
            count = _pendingResetCount;
            if (count == 0)
            {
                return;
            }

            if (count <= localIds.Length)
            {
                _pendingResetIds.AsSpan(0, count).CopyTo(localIds);
            }
            else
            {
                overflowIds = new Guid[count];
                _pendingResetIds.AsSpan(0, count).CopyTo(overflowIds);
            }
            _pendingResetCount = 0;
        }

        ReadOnlySpan<Guid> ids = overflowIds is not null ? overflowIds.AsSpan(0, count) : localIds[..count];
        for (int i = 0; i < ids.Length; i++)
        {
            _renderer.SetIndependentLayerOpacity(ids[i], 1f, commit: false);
        }
        _renderer.CommitComposition();
    }

    internal float GetLayerOpacityForSelfTest(Guid layerId, long? nowTicks = null)
    {
        lock (_sync)
        {
            ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].LayerId == layerId)
                {
                    return slots[i].EvaluateCurrentOpacity(nowTicks ?? Stopwatch.GetTimestamp());
                }
            }
            return 1f;
        }
    }

    internal bool GetLayerDesiredRevealedForSelfTest(Guid layerId)
    {
        lock (_sync)
        {
            ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].LayerId == layerId)
                {
                    return slots[i].DesiredRevealed;
                }
            }
            return false;
        }
    }

    internal void EvaluateAtCursor(bool isCursorVisible, int screenX, int screenY, long nowTicks)
    {
        if (EvaluateAndQueueCommands(isCursorVisible, screenX, screenY, nowTicks, out _))
        {
            if (_dispatcher.CheckAccess())
            {
                DrainPendingAnimationsOnUiThread();
            }
            else
            {
                _dispatcher.Invoke(_dispatchAnimationsDelegate);
            }
        }
    }

    private bool EvaluateAndQueueCommands(
        bool isCursorVisible,
        int screenX,
        int screenY,
        long nowTicks,
        out bool anyPendingDelay)
    {
        anyPendingDelay = false;
        bool queuedAny = false;

        lock (_sync)
        {
            if (_monitor is null || _slotCount == 0 || !_renderer.HasIndependentLayers)
            {
                _anyRevealedOrPending = false;
                return false;
            }

            MonitorDescriptor mon = _monitor;
            bool onMonitor = isCursorVisible &&
                             screenX >= mon.Left && screenX < mon.Right &&
                             screenY >= mon.Top && screenY < mon.Bottom;

            int localX = screenX - mon.Left;
            int localY = screenY - mon.Top;
            bool anyRevealed = false;

            Span<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
            for (int i = 0; i < slots.Length; i++)
            {
                ref LayerHoverSlot slot = ref slots[i];
                bool isHovered = onMonitor && slot.HitMap.ContainsMonitorPoint(localX, localY);

                if (isHovered == slot.DesiredRevealed)
                {
                    slot.HasPending = false;
                    if (slot.DesiredRevealed)
                    {
                        anyRevealed = true;
                    }
                    continue;
                }

                double requiredDelaySec = isHovered ? _fadeOutDelaySec : _fadeInDelaySec;

                if (!slot.HasPending || slot.PendingTargetRevealed != isHovered)
                {
                    slot.PendingSinceTicks = nowTicks;
                    slot.PendingTargetRevealed = isHovered;
                    slot.HasPending = true;
                }

                double waitedSec = (nowTicks - slot.PendingSinceTicks) / (double)Stopwatch.Frequency;
                if (waitedSec < requiredDelaySec)
                {
                    anyPendingDelay = true;
                    if (slot.DesiredRevealed)
                    {
                        anyRevealed = true;
                    }
                    continue;
                }

                float currentOpacity = slot.EvaluateCurrentOpacity(nowTicks);
                float targetOpacity = isHovered ? 0f : 1f;
                double scaledDurationSec = _fadeDurationSec * Math.Abs(targetOpacity - currentOpacity);

                slot.AnimFrom = currentOpacity;
                slot.AnimTo = targetOpacity;
                slot.AnimStartTicks = nowTicks;
                slot.AnimDurationSec = scaledDurationSec;
                slot.DesiredRevealed = isHovered;
                slot.HasPending = false;

                if (isHovered)
                {
                    anyRevealed = true;
                }

                EnqueueCommandLocked(new PendingAnimationCommand(slot.LayerId, currentOpacity, targetOpacity, scaledDurationSec));
                queuedAny = true;
            }

            _anyRevealedOrPending = anyRevealed || anyPendingDelay;
        }

        return queuedAny;
    }

    private void EnsureCommandCapacityLocked(int needed)
    {
        if (_pendingCommands.Length >= needed)
        {
            return;
        }

        var grown = new PendingAnimationCommand[Math.Max(needed, _pendingCommands.Length * 2)];
        _pendingCommands.AsSpan(0, _pendingCommandCount).CopyTo(grown);
        _pendingCommands = grown;
    }

    private void EnqueueCommandLocked(PendingAnimationCommand command)
    {
        // Replace any un-drained command for the same layer so rapid reversals coalesce cleanly.
        for (int i = 0; i < _pendingCommandCount; i++)
        {
            if (_pendingCommands[i].LayerId == command.LayerId)
            {
                _pendingCommands[i] = command;
                return;
            }
        }

        EnsureCommandCapacityLocked(_pendingCommandCount + 1);
        _pendingCommands[_pendingCommandCount++] = command;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        lock (_sync)
        {
            Array.Clear(_slots, 0, _slotCount);
            _slotCount = 0;
            _pendingCommandCount = 0;
        }
    }
}
