using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using OledShield.Abstractions;
using OledShield.Models;

namespace OledShield.Rendering;

/// <summary>
/// Zero-allocation adaptive background cursor hover controller for Independent Layers Mode.
/// Coordinates background polling (<see cref="GameAwareCursorSampler"/>), hover state transitions
/// (<see cref="HoverLayerStateMachine"/>), and coalesced UI-thread DirectComposition animation dispatch.
/// </summary>
public sealed class IndependentLayerHoverController : IDisposable {
  public readonly record struct TrackedLayer(Guid LayerId, LayerAlphaHitMap HitMap);

  internal struct CenterLockDetectorState {
    private bool _visitedExactCenter;
    private bool _displacedFromCenter;
    private int _snapBackCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool UpdateAndCheckLocked(int screenX, int screenY, int monCenterX, int monCenterY) {
      int dx = Math.Abs(screenX - monCenterX);
      int dy = Math.Abs(screenY - monCenterY);

      if (dx > 28 || dy > 28) {
        Reset();
        return false;
      }

      if (dx == 0 && dy == 0) {
        if (_visitedExactCenter && _displacedFromCenter) {
          _snapBackCount = Math.Min(8, _snapBackCount + 1);
          _displacedFromCenter = false;
        }
        _visitedExactCenter = true;
      } else if (_visitedExactCenter) {
        _displacedFromCenter = true;
      }

      return _snapBackCount >= 1;
    }

    public void Reset() {
      _visitedExactCenter = false;
      _displacedFromCenter = false;
      _snapBackCount = 0;
    }
  }

  private const int InsideRegionPollMs = 20;
  private const int OutsideRegionMovingPollMs = 120;
  private const int StationaryInitialPollMs = 80;
  private const int StationaryMaxPollMs = 350;
  private const int HiddenOrLockedCursorPollMs = 350;
  private const int UnionBoundsPaddingPx = 96;

  private readonly Dispatcher _dispatcher;
  private readonly IOverlayRenderer _renderer;
  private readonly object _sync = new();
  private readonly HoverLayerStateMachine _stateMachine = new();
  private readonly UiDispatcherCoalescer _animationDrainCoalescer;
  private readonly UiDispatcherCoalescer _resetDrainCoalescer;

  private MonitorDescriptor? _monitor;
  private long _packedPaddedScreenBounds;
  private long _packedMonitorCenter;
  private volatile bool _anyRevealedOrPending;

  private ManualResetEventSlim? _stopSignal;
  private Thread? _workerThread;
  private volatile bool _isRunning;
  private bool _disposed;

  public IndependentLayerHoverController(Dispatcher dispatcher, IOverlayRenderer renderer) {
    _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    _animationDrainCoalescer = new UiDispatcherCoalescer(_dispatcher, DrainPendingAnimationsOnUiThread);
    _resetDrainCoalescer = new UiDispatcherCoalescer(_dispatcher, DrainPendingResetsOnUiThread);
  }

  public bool IsRunning => _isRunning;

  public int TrackedLayerCount {
    get {
      lock (_sync) {
        return _stateMachine.SlotCount;
      }
    }
  }

  public void Configure(
      IReadOnlyList<TrackedLayer> trackedLayers,
      MonitorDescriptor monitor,
      int fadeOutDelayMs,
      int fadeInDelayMs,
      int fadeDurationMs) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    bool shouldStop = false;
    lock (_sync) {
      _stateMachine.Configure(trackedLayers, fadeOutDelayMs, fadeInDelayMs, fadeDurationMs);
      _anyRevealedOrPending = false;
      _monitor = monitor;
      PublishMonitorGeometryLocked(monitor);

      if (_stateMachine.SlotCount == 0 && _isRunning) {
        shouldStop = true;
      }
    }

    if (shouldStop) {
      Stop();
    }
  }

  public void UpdateMonitorOffset(MonitorDescriptor monitor) {
    lock (_sync) {
      _monitor = monitor;
      PublishMonitorGeometryLocked(monitor);
    }
  }

  public void Clear() {
    Stop();
    lock (_sync) {
      _stateMachine.Clear();
      _anyRevealedOrPending = false;
      _monitor = null;
      Volatile.Write(ref _packedPaddedScreenBounds, 0L);
    }
  }

  public void Start() {
    if (_disposed) {
      return;
    }

    lock (_sync) {
      if (_isRunning || _stateMachine.SlotCount == 0 || _monitor is null) {
        return;
      }

      _isRunning = true;
      var stopSignal = new ManualResetEventSlim(false);
      _stopSignal = stopSignal;

      var thread = new Thread(WorkerEntryPoint) {
        IsBackground = true,
        Priority = ThreadPriority.BelowNormal,
        Name = "OledShieldHoverTracker"
      };
      _workerThread = thread;
      thread.Start(stopSignal);
    }
  }

  public void Stop(bool resetOpacitiesToVisible = false) {
    ManualResetEventSlim? signalToSet = null;
    Thread? threadToJoin = null;

    lock (_sync) {
      if (_isRunning) {
        _isRunning = false;
        signalToSet = _stopSignal;
        threadToJoin = _workerThread;
        _stopSignal = null;
        _workerThread = null;
      }
    }

    if (signalToSet is not null) {
      try { signalToSet.Set(); } catch (ObjectDisposedException) { /* Worker already disposed signal */ }
      if (threadToJoin is not null && threadToJoin != Thread.CurrentThread) {
        threadToJoin.Join(millisecondsTimeout: 150);
      }
    }

    if (resetOpacitiesToVisible && _renderer.HasIndependentLayers) {
      bool hasResets;
      lock (_sync) {
        _anyRevealedOrPending = false;
        hasResets = _stateMachine.CollectResetsToVisible();
      }

      if (hasResets) {
        if (_dispatcher.CheckAccess()) {
          DrainPendingResetsOnUiThread();
        } else {
          _resetDrainCoalescer.Post();
        }
      }
    }
  }

  internal float GetLayerOpacityForSelfTest(Guid layerId, long? nowTicks = null) {
    lock (_sync) {
      return _stateMachine.GetLayerOpacity(layerId, nowTicks ?? Stopwatch.GetTimestamp());
    }
  }

  internal bool GetLayerDesiredRevealedForSelfTest(Guid layerId) {
    lock (_sync) {
      return _stateMachine.GetLayerDesiredRevealed(layerId);
    }
  }

  internal void EvaluateAtCursor(bool isCursorVisible, int screenX, int screenY, long nowTicks) {
    if (EvaluateAndQueueCommands(isCursorVisible, screenX, screenY, nowTicks, out _)) {
      if (_dispatcher.CheckAccess()) {
        DrainPendingAnimationsOnUiThread();
      } else {
        _dispatcher.Invoke(DrainPendingAnimationsOnUiThread);
      }
    }
  }

  private void PublishMonitorGeometryLocked(MonitorDescriptor monitor) {
    Volatile.Write(ref _packedMonitorCenter, GameAwareCursorSampler.PackMonitorCenter(monitor));

    PixelRect localUnion = _stateMachine.ComputeLocalUnionBounds();
    if (localUnion.IsEmpty) {
      Volatile.Write(ref _packedPaddedScreenBounds, 0L);
      return;
    }

    PixelRect padded = new PixelRect(
        monitor.Left + localUnion.Left,
        monitor.Top + localUnion.Top,
        monitor.Left + localUnion.Right,
        monitor.Top + localUnion.Bottom).Inflate(UnionBoundsPaddingPx, UnionBoundsPaddingPx);

    Volatile.Write(ref _packedPaddedScreenBounds, padded.PackToInt64Clamped());
  }

  private void WorkerEntryPoint(object? state) {
    if (state is not ManualResetEventSlim stopSignal) {
      return;
    }

    try {
      WorkerLoop(stopSignal);
    } finally {
      stopSignal.Dispose();
    }
  }

  private void WorkerLoop(ManualResetEventSlim stopSignal) {
    int anchorX = int.MinValue;
    int anchorY = int.MinValue;
    bool wasCursorUsable = true;
    int currentSleepMs = StationaryInitialPollMs;
    CenterLockDetectorState centerLock = default;

    while (!stopSignal.Wait(currentSleepMs)) {
      if (!_isRunning || _disposed) {
        break;
      }

      GameAwareCursorSampler.CursorSample sample = GameAwareCursorSampler.Sample(
          Volatile.Read(ref _packedMonitorCenter),
          ref centerLock);

      if (!sample.IsUsable) {
        if (wasCursorUsable || _anyRevealedOrPending) {
          if (EvaluateAndQueueCommands(false, 0, 0, Stopwatch.GetTimestamp(), out bool pendingWhenHidden)) {
            _animationDrainCoalescer.Post();
          }
          currentSleepMs = pendingWhenHidden ? InsideRegionPollMs : HiddenOrLockedCursorPollMs;
        } else {
          currentSleepMs = HiddenOrLockedCursorPollMs;
        }

        wasCursorUsable = false;
        continue;
      }

      int screenX = sample.ScreenX;
      int screenY = sample.ScreenY;

      bool cursorMoved = !wasCursorUsable ||
                         anchorX == int.MinValue ||
                         Math.Abs(screenX - anchorX) > GameAwareCursorSampler.MicroJitterDeadzonePx ||
                         Math.Abs(screenY - anchorY) > GameAwareCursorSampler.MicroJitterDeadzonePx;
      wasCursorUsable = true;

      if (!cursorMoved && !_anyRevealedOrPending) {
        currentSleepMs = Math.Min(StationaryMaxPollMs, currentSleepMs + 60);
        continue;
      }

      if (!cursorMoved) {
        if (EvaluateAndQueueCommands(true, screenX, screenY, Stopwatch.GetTimestamp(), out bool stillPending)) {
          _animationDrainCoalescer.Post();
        }

        currentSleepMs = stillPending
            ? InsideRegionPollMs
            : Math.Min(StationaryMaxPollMs, Math.Max(StationaryInitialPollMs, currentSleepMs + 60));
        continue;
      }

      anchorX = screenX;
      anchorY = screenY;

      PixelRect paddedBounds = PixelRect.UnpackFromInt64(Volatile.Read(ref _packedPaddedScreenBounds));
      if (!_anyRevealedOrPending && !paddedBounds.Contains(screenX, screenY)) {
        currentSleepMs = OutsideRegionMovingPollMs;
        continue;
      }

      if (EvaluateAndQueueCommands(true, screenX, screenY, Stopwatch.GetTimestamp(), out bool anyPendingDelay)) {
        _animationDrainCoalescer.Post();
      }

      currentSleepMs = (anyPendingDelay || paddedBounds.Contains(screenX, screenY))
          ? InsideRegionPollMs
          : OutsideRegionMovingPollMs;
    }
  }

  private bool EvaluateAndQueueCommands(
      bool isCursorVisible,
      int screenX,
      int screenY,
      long nowTicks,
      out bool anyPendingDelay) {
    lock (_sync) {
      if (_monitor is null || !_renderer.HasIndependentLayers) {
        anyPendingDelay = false;
        _anyRevealedOrPending = false;
        return false;
      }

      bool queued = _stateMachine.EvaluateAndQueueCommands(
          _monitor,
          isCursorVisible,
          screenX,
          screenY,
          nowTicks,
          out anyPendingDelay,
          out bool anyRevealedOrPending);

      _anyRevealedOrPending = anyRevealedOrPending;
      return queued;
    }
  }

  private void DrainPendingAnimationsOnUiThread() {
    if (_disposed || !_renderer.HasIndependentLayers) {
      return;
    }

    Span<HoverLayerStateMachine.PendingAnimationCommand> localCommands =
        stackalloc HoverLayerStateMachine.PendingAnimationCommand[32];
    HoverLayerStateMachine.PendingAnimationCommand[]? overflow;
    int count;
    int currentEpoch;

    lock (_sync) {
      count = _stateMachine.DrainPendingCommands(localCommands, out overflow, out currentEpoch);
    }

    if (count == 0) {
      return;
    }

    ReadOnlySpan<HoverLayerStateMachine.PendingAnimationCommand> batch = overflow is not null
        ? overflow.AsSpan(0, count)
        : localCommands[..count];

    bool anyApplied = false;
    for (int i = 0; i < batch.Length; i++) {
      ref readonly HoverLayerStateMachine.PendingAnimationCommand cmd = ref batch[i];
      if (cmd.Epoch != currentEpoch) {
        continue;
      }

      _renderer.AnimateIndependentLayerOpacity(
          cmd.LayerId,
          cmd.FromOpacity,
          cmd.ToOpacity,
          cmd.DurationSeconds,
          commit: false);
      anyApplied = true;
    }

    if (anyApplied) {
      _renderer.CommitComposition();
    }
  }

  private void DrainPendingResetsOnUiThread() {
    if (_disposed || !_renderer.HasIndependentLayers) {
      return;
    }

    Span<Guid> localIds = stackalloc Guid[32];
    Guid[]? overflow;
    int count;

    lock (_sync) {
      count = _stateMachine.DrainPendingResets(localIds, out overflow);
    }

    if (count == 0) {
      return;
    }

    ReadOnlySpan<Guid> ids = overflow is not null ? overflow.AsSpan(0, count) : localIds[..count];
    for (int i = 0; i < ids.Length; i++) {
      _renderer.SetIndependentLayerOpacity(ids[i], 1f, commit: false);
    }
    _renderer.CommitComposition();
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    Stop();
    lock (_sync) {
      _stateMachine.Clear();
    }
  }
}
