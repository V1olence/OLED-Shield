using System.Diagnostics;
using OledShield.Abstractions;
using OledShield.Models;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledShield.Rendering;

/// <summary>
/// Adaptive zero-allocation cursor hover tracker (<see cref="ICursorTracker"/>):
/// - Uses atomic 64-bit packed <see cref="PixelRect"/> bounds and <see cref="ReadOnlySpan{T}"/> region checks.
/// - Filters 3D game <c>ClipCursor</c> capture boxes, <c>SetCursorPos</c> center-snap loops, and ±2 px sensor jitter.
/// - Paces active fade steps at 50 Hz with a 1.2% opacity delta floor to avoid DWM contention in VRR games,
///   suspending to 0 Hz immediately when target opacity is reached, and restoring 1.0 opacity cleanly on <see cref="Stop"/>.
/// </summary>
public sealed unsafe class AdaptiveBakedCursorTracker : ICursorTracker
{
    private const int ActiveFadeFrameIntervalMs = 20;
    private const int NearRegionPollMs = 25;
    private const int OutsideRegionPollMs = 140;
    private const int StationaryInitialPollMs = 90;
    private const int StationaryMaxPollMs = 400;
    private const int HiddenCursorPollMs = 400;
    private const int BoundsPaddingPx = 96;
    private const int MicroJitterDeadzonePx = 2;
    private const float MinOpacityStepDelta = 0.012f;
    private static readonly uint CursorInfoByteSize = (uint)sizeof(CURSORINFO);

    private readonly object _sync = new();
    private PixelRect[] _hitRegions = new PixelRect[8];
    private int _regionCount;
    private MonitorDescriptor? _monitor;
    private long _packedPaddedBounds;
    private long _packedMonitorCenter;

    private double _fadeOutDelaySec = 0.15;
    private double _fadeInDelaySec = 0.15;
    private double _fadeDurationSec = 0.25;

    private ManualResetEventSlim? _stopSignal;
    private Thread? _workerThread;
    private volatile bool _isRunning;
    private volatile bool _wasRevealedBeforeStop;
    private bool _disposed;

    public event EventHandler<HoverRevealState>? HoverStateChanged;

    public bool IsRunning => _isRunning;

    public void ConfigureRegions(
        MonitorDescriptor monitor,
        ReadOnlySpan<PixelRect> monitorLocalRegions,
        int fadeOutDelayMs,
        int fadeInDelayMs,
        int fadeDurationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool shouldStop = false;
        lock (_sync)
        {
            _monitor = monitor;
            _fadeOutDelaySec = Math.Clamp(fadeOutDelayMs, 0, 5000) / 1000.0;
            _fadeInDelaySec = Math.Clamp(fadeInDelayMs, 0, 5000) / 1000.0;
            _fadeDurationSec = Math.Clamp(fadeDurationMs, 50, 3000) / 1000.0;

            int centerX = monitor.Left + (monitor.Width / 2);
            int centerY = monitor.Top + (monitor.Height / 2);
            Volatile.Write(ref _packedMonitorCenter, ((long)(uint)centerX) | ((long)(uint)centerY << 32));

            if (_hitRegions.Length < monitorLocalRegions.Length)
            {
                _hitRegions = new PixelRect[Math.Max(monitorLocalRegions.Length, _hitRegions.Length * 2)];
            }

            _regionCount = monitorLocalRegions.Length;
            PixelRect localUnion = PixelRect.Empty;
            for (int i = 0; i < monitorLocalRegions.Length; i++)
            {
                _hitRegions[i] = monitorLocalRegions[i];
                localUnion = localUnion.Union(monitorLocalRegions[i]);
            }

            PixelRect padded = localUnion.IsEmpty
                ? PixelRect.Empty
                : new PixelRect(
                    monitor.Left + localUnion.Left,
                    monitor.Top + localUnion.Top,
                    monitor.Left + localUnion.Right,
                    monitor.Top + localUnion.Bottom).Inflate(BoundsPaddingPx, BoundsPaddingPx);

            Volatile.Write(ref _packedPaddedBounds, padded.PackToInt64Clamped());

            if (_regionCount == 0 && _isRunning)
            {
                shouldStop = true;
            }
        }

        if (shouldStop)
        {
            Stop();
        }
    }

    public void Start()
    {
        if (_disposed) return;

        lock (_sync)
        {
            if (_isRunning || _regionCount == 0 || _monitor is null)
            {
                return;
            }

            _isRunning = true;
            _wasRevealedBeforeStop = false;
            var stopSignal = new ManualResetEventSlim(false);
            _stopSignal = stopSignal;

            var thread = new Thread(WorkerEntryPoint)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "OledShieldAdaptiveCursorTracker"
            };
            _workerThread = thread;
            thread.Start(stopSignal);
        }
    }

    public void Stop()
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

        if (_wasRevealedBeforeStop)
        {
            _wasRevealedBeforeStop = false;
            HoverStateChanged?.Invoke(this, HoverRevealState.Inactive);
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
        int anchorX = int.MinValue;
        int anchorY = int.MinValue;
        bool desiredRevealed = false;
        bool hasPendingDelay = false;
        bool pendingTargetRevealed = false;
        long pendingStartTicks = 0;

        bool isFadeAnimating = false;
        float currentOpacity = 1f;
        float lastEmittedOpacity = 1f;
        float animFromOpacity = 1f;
        float animTargetOpacity = 1f;
        long animStartTicks = 0;
        double animDurationSec = 0;

        int sleepMs = StationaryInitialPollMs;
        IndependentLayerHoverController.CenterLockDetectorState centerLock = default;

        while (!stopSignal.Wait(sleepMs))
        {
            if (!_isRunning || _disposed)
            {
                break;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            var cursorInfo = new CURSORINFO { cbSize = CursorInfoByteSize };
            bool cursorVisible = PInvoke.GetCursorInfo(ref cursorInfo) &&
                                 (cursorInfo.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0;

            int screenX = cursorVisible ? cursorInfo.ptScreenPos.X : int.MinValue;
            int screenY = cursorVisible ? cursorInfo.ptScreenPos.Y : int.MinValue;

            bool lockedByGame = false;
            if (cursorVisible)
            {
                long packedCenter = Volatile.Read(ref _packedMonitorCenter);
                int monCenterX = (int)(uint)(packedCenter & 0xFFFFFFFF);
                int monCenterY = (int)(uint)((ulong)packedCenter >> 32);
                lockedByGame = IndependentLayerHoverController.IsCursorClippedToGameCaptureBox() ||
                               centerLock.UpdateAndCheckLocked(screenX, screenY, monCenterX, monCenterY);
            }
            else
            {
                centerLock.Reset();
            }

            bool cursorUsable = cursorVisible && !lockedByGame;
            bool cursorMoved = cursorUsable &&
                               (anchorX == int.MinValue ||
                                Math.Abs(screenX - anchorX) > MicroJitterDeadzonePx ||
                                Math.Abs(screenY - anchorY) > MicroJitterDeadzonePx);

            if (!isFadeAnimating && !hasPendingDelay && !cursorMoved && (!desiredRevealed || cursorUsable))
            {
                sleepMs = cursorUsable
                    ? Math.Min(StationaryMaxPollMs, sleepMs + 60)
                    : HiddenCursorPollMs;
                continue;
            }

            if (cursorUsable && cursorMoved)
            {
                anchorX = screenX;
                anchorY = screenY;
            }
            else if (!cursorUsable)
            {
                anchorX = int.MinValue;
                anchorY = int.MinValue;
            }

            PixelRect paddedBounds = PixelRect.UnpackFromInt64(Volatile.Read(ref _packedPaddedBounds));
            bool insidePadded = cursorUsable && paddedBounds.Contains(screenX, screenY);

            if (!isFadeAnimating && !hasPendingDelay && !desiredRevealed && !insidePadded)
            {
                sleepMs = cursorUsable ? OutsideRegionPollMs : HiddenCursorPollMs;
                continue;
            }

            float localX = 0f;
            float localY = 0f;
            bool isHovered = insidePadded && HitTestRegions(screenX, screenY, out localX, out localY);

            if (isHovered != desiredRevealed)
            {
                double requiredDelay = isHovered ? _fadeOutDelaySec : _fadeInDelaySec;
                if (!hasPendingDelay || pendingTargetRevealed != isHovered)
                {
                    hasPendingDelay = true;
                    pendingTargetRevealed = isHovered;
                    pendingStartTicks = nowTicks;
                }

                double waited = (nowTicks - pendingStartTicks) / (double)Stopwatch.Frequency;
                if (waited >= requiredDelay)
                {
                    desiredRevealed = isHovered;
                    hasPendingDelay = false;
                    animFromOpacity = currentOpacity;
                    animTargetOpacity = isHovered ? 0f : 1f;
                    animDurationSec = _fadeDurationSec * Math.Abs(animTargetOpacity - animFromOpacity);
                    animStartTicks = nowTicks;
                    isFadeAnimating = animDurationSec > 0.005;

                    if (!isFadeAnimating)
                    {
                        currentOpacity = animTargetOpacity;
                        lastEmittedOpacity = currentOpacity;
                        _wasRevealedBeforeStop = currentOpacity < 0.999f;
                        EmitHoverState(_wasRevealedBeforeStop, localX, localY, currentOpacity);
                    }
                }
            }
            else
            {
                hasPendingDelay = false;
            }

            if (isFadeAnimating)
            {
                double elapsed = (nowTicks - animStartTicks) / (double)Stopwatch.Frequency;
                bool finished = elapsed >= animDurationSec;
                if (finished)
                {
                    currentOpacity = animTargetOpacity;
                    isFadeAnimating = false;
                }
                else
                {
                    double u = Math.Clamp(elapsed / animDurationSec, 0.0, 1.0);
                    double smooth = u * u * (3.0 - (2.0 * u));
                    currentOpacity = (float)Math.Clamp(animFromOpacity + ((animTargetOpacity - animFromOpacity) * smooth), 0.0, 1.0);
                }

                if (finished || MathF.Abs(currentOpacity - lastEmittedOpacity) >= MinOpacityStepDelta)
                {
                    lastEmittedOpacity = currentOpacity;
                    _wasRevealedBeforeStop = currentOpacity < 0.999f;
                    EmitHoverState(_wasRevealedBeforeStop, localX, localY, currentOpacity);
                }
            }

            if (isFadeAnimating)
            {
                sleepMs = ActiveFadeFrameIntervalMs;
            }
            else if (hasPendingDelay || insidePadded)
            {
                sleepMs = NearRegionPollMs;
            }
            else if (!cursorUsable)
            {
                sleepMs = HiddenCursorPollMs;
            }
            else
            {
                sleepMs = OutsideRegionPollMs;
            }
        }
    }

    private bool HitTestRegions(int screenX, int screenY, out float localX, out float localY)
    {
        lock (_sync)
        {
            if (_monitor is null || _regionCount == 0)
            {
                localX = 0f;
                localY = 0f;
                return false;
            }

            int lx = screenX - _monitor.Left;
            int ly = screenY - _monitor.Top;
            localX = lx;
            localY = ly;

            ReadOnlySpan<PixelRect> regions = _hitRegions.AsSpan(0, _regionCount);
            for (int i = 0; i < regions.Length; i++)
            {
                if (regions[i].Contains(lx, ly))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void EmitHoverState(bool isActive, float localX, float localY, float opacityMultiplier)
    {
        if (!_isRunning)
        {
            return;
        }

        HoverStateChanged?.Invoke(
            this,
            isActive
                ? new HoverRevealState(true, localX, localY, 0f, opacityMultiplier)
                : HoverRevealState.Inactive);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
