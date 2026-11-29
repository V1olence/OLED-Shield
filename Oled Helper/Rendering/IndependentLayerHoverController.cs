using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Models;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledHelper.Rendering;

/// <summary>
/// Zero-allocation adaptive background cursor hover controller for Independent Layers Mode.
/// - Polls <c>GetCursorInfo</c> on a lightweight background thread (0 WPF UI-thread wakeups while idle/moving!).
/// - Adaptive backoff: 35 ms while moving or waiting on a delay; 200 ms when mouse is stationary; 300 ms when cursor is hidden in games.
/// - Marshals to the UI thread ONLY on the single frame a layer begins fading out or fading back in.
/// </summary>
public sealed class IndependentLayerHoverController : IDisposable
{
    public sealed record TrackedLayer(Guid LayerId, LayerAlphaHitMap HitMap);

    private readonly record struct PendingAnimationCommand(
        Guid LayerId,
        float FromOpacity,
        float ToOpacity,
        double DurationSeconds);

    private sealed class LayerHoverState
    {
        public required Guid LayerId { get; init; }
        public required LayerAlphaHitMap HitMap { get; init; }

        public float AnimFrom { get; set; } = 1f;
        public float AnimTo { get; set; } = 1f;
        public long AnimStartTicks { get; set; }
        public double AnimDurationSec { get; set; }

        public bool DesiredRevealed { get; set; }
        public long? PendingSinceTicks { get; set; }
        public bool PendingTargetRevealed { get; set; }

        public float EvaluateCurrentOpacity(long nowTicks)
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

    private const int ActivePollIntervalMs = 35;
    private const int IdleMousePollIntervalMs = 200;
    private const int HiddenCursorPollIntervalMs = 300;
    private static readonly long IdleThresholdTicks = (long)(0.45 * Stopwatch.Frequency);

    private readonly Dispatcher _dispatcher;
    private readonly IOverlayRenderer _renderer;
    private readonly object _sync = new();
    private readonly List<LayerHoverState> _layers = [];

    private MonitorDescriptor? _monitor;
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
    }

    public bool IsRunning => _isRunning;

    public int TrackedLayerCount
    {
        get
        {
            lock (_sync)
            {
                return _layers.Count;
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
            _layers.Clear();
            _monitor = monitor;
            _fadeOutDelaySec = Math.Clamp(fadeOutDelayMs, 0, 5000) / 1000.0;
            _fadeInDelaySec = Math.Clamp(fadeInDelayMs, 0, 5000) / 1000.0;
            _fadeDurationSec = Math.Clamp(fadeDurationMs, 50, 3000) / 1000.0;

            foreach (TrackedLayer layer in trackedLayers)
            {
                _layers.Add(new LayerHoverState
                {
                    LayerId = layer.LayerId,
                    HitMap = layer.HitMap
                });
            }

            if (_layers.Count == 0 && _isRunning)
            {
                shouldStop = true;
            }
        }

        if (shouldStop)
        {
            Stop();
        }
    }

    public void Clear()
    {
        Stop();
        lock (_sync)
        {
            _layers.Clear();
            _monitor = null;
        }
    }

    public void Start()
    {
        if (_disposed) return;

        lock (_sync)
        {
            if (_isRunning || _layers.Count == 0 || _monitor is null)
            {
                return;
            }

            _isRunning = true;
            var stopSignal = new ManualResetEventSlim(false);
            _stopSignal = stopSignal;

            var thread = new Thread(() => WorkerLoop(stopSignal))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "OledHelperHoverTracker"
            };
            _workerThread = thread;
            thread.Start();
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
            List<Guid>? toReset = null;
            lock (_sync)
            {
                foreach (LayerHoverState state in _layers)
                {
                    state.PendingSinceTicks = null;
                    if (state.DesiredRevealed || state.AnimTo < 0.999f)
                    {
                        state.DesiredRevealed = false;
                        state.AnimFrom = 1f;
                        state.AnimTo = 1f;
                        state.AnimDurationSec = 0;
                        toReset ??= [];
                        toReset.Add(state.LayerId);
                    }
                }
            }

            if (toReset is { Count: > 0 })
            {
                void ApplyReset()
                {
                    if (_disposed || !_renderer.HasIndependentLayers) return;
                    foreach (Guid id in toReset)
                    {
                        _renderer.SetIndependentLayerOpacity(id, 1f, commit: false);
                    }
                    _renderer.CommitComposition();
                }

                if (_dispatcher.CheckAccess())
                {
                    ApplyReset();
                }
                else
                {
                    _dispatcher.BeginInvoke(ApplyReset);
                }
            }
        }
    }

    private void WorkerLoop(ManualResetEventSlim stopSignal)
    {
        int lastX = int.MinValue;
        int lastY = int.MinValue;
        long lastMoveTicks = Stopwatch.GetTimestamp();
        int currentSleepMs = ActivePollIntervalMs;

        while (!stopSignal.Wait(currentSleepMs))
        {
            if (!_isRunning || _disposed)
            {
                break;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            var cursorInfo = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
            bool cursorVisible = PInvoke.GetCursorInfo(ref cursorInfo) &&
                                 (cursorInfo.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0;

            int screenX = cursorVisible ? cursorInfo.ptScreenPos.X : 0;
            int screenY = cursorVisible ? cursorInfo.ptScreenPos.Y : 0;

            if (cursorVisible && (screenX != lastX || screenY != lastY))
            {
                lastX = screenX;
                lastY = screenY;
                lastMoveTicks = nowTicks;
            }

            List<PendingAnimationCommand>? commands = EvaluateCore(
                cursorVisible,
                screenX,
                screenY,
                nowTicks,
                out bool anyPendingDelay);

            if (commands is { Count: > 0 })
            {
                List<PendingAnimationCommand> batch = commands;
                _dispatcher.BeginInvoke(() => ApplyAnimationsOnUiThread(batch));
            }

            if (anyPendingDelay || (cursorVisible && (nowTicks - lastMoveTicks) < IdleThresholdTicks))
            {
                currentSleepMs = ActivePollIntervalMs;
            }
            else if (!cursorVisible)
            {
                currentSleepMs = HiddenCursorPollIntervalMs;
            }
            else
            {
                currentSleepMs = IdleMousePollIntervalMs;
            }
        }
    }

    private void ApplyAnimationsOnUiThread(List<PendingAnimationCommand> batch)
    {
        if (_disposed || !_renderer.HasIndependentLayers)
        {
            return;
        }

        foreach (PendingAnimationCommand cmd in batch)
        {
            _renderer.AnimateIndependentLayerOpacity(
                cmd.LayerId,
                cmd.FromOpacity,
                cmd.ToOpacity,
                cmd.DurationSeconds,
                commit: false);
        }

        _renderer.CommitComposition();
    }

    internal float GetLayerOpacityForSelfTest(Guid layerId, long? nowTicks = null)
    {
        lock (_sync)
        {
            LayerHoverState? state = _layers.FirstOrDefault(l => l.LayerId == layerId);
            return state is null ? 1f : state.EvaluateCurrentOpacity(nowTicks ?? Stopwatch.GetTimestamp());
        }
    }

    internal bool GetLayerDesiredRevealedForSelfTest(Guid layerId)
    {
        lock (_sync)
        {
            LayerHoverState? state = _layers.FirstOrDefault(l => l.LayerId == layerId);
            return state is { DesiredRevealed: true };
        }
    }

    internal void EvaluateAtCursor(bool isCursorVisible, int screenX, int screenY, long nowTicks)
    {
        List<PendingAnimationCommand>? commands = EvaluateCore(isCursorVisible, screenX, screenY, nowTicks, out _);
        if (commands is { Count: > 0 })
        {
            if (_dispatcher.CheckAccess())
            {
                ApplyAnimationsOnUiThread(commands);
            }
            else
            {
                _dispatcher.Invoke(() => ApplyAnimationsOnUiThread(commands));
            }
        }
    }

    private List<PendingAnimationCommand>? EvaluateCore(
        bool isCursorVisible,
        int screenX,
        int screenY,
        long nowTicks,
        out bool anyPendingDelay)
    {
        anyPendingDelay = false;
        List<PendingAnimationCommand>? commands = null;

        lock (_sync)
        {
            if (_monitor is null || _layers.Count == 0 || !_renderer.HasIndependentLayers)
            {
                return null;
            }

            MonitorDescriptor mon = _monitor;
            bool onMonitor = isCursorVisible &&
                             screenX >= mon.Left && screenX < mon.Right &&
                             screenY >= mon.Top && screenY < mon.Bottom;

            int localX = screenX - mon.Left;
            int localY = screenY - mon.Top;

            foreach (LayerHoverState state in _layers)
            {
                bool isHovered = onMonitor && state.HitMap.ContainsMonitorPoint(localX, localY);

                if (isHovered == state.DesiredRevealed)
                {
                    state.PendingSinceTicks = null;
                    continue;
                }

                double requiredDelaySec = isHovered ? _fadeOutDelaySec : _fadeInDelaySec;

                if (state.PendingSinceTicks is null || state.PendingTargetRevealed != isHovered)
                {
                    state.PendingSinceTicks = nowTicks;
                    state.PendingTargetRevealed = isHovered;
                }

                double waitedSec = (nowTicks - state.PendingSinceTicks.Value) / (double)Stopwatch.Frequency;
                if (waitedSec < requiredDelaySec)
                {
                    anyPendingDelay = true;
                    continue;
                }

                float currentOpacity = state.EvaluateCurrentOpacity(nowTicks);
                float targetOpacity = isHovered ? 0f : 1f;
                double scaledDurationSec = _fadeDurationSec * Math.Abs(targetOpacity - currentOpacity);

                state.AnimFrom = currentOpacity;
                state.AnimTo = targetOpacity;
                state.AnimStartTicks = nowTicks;
                state.AnimDurationSec = scaledDurationSec;
                state.DesiredRevealed = isHovered;
                state.PendingSinceTicks = null;

                commands ??= [];
                commands.Add(new PendingAnimationCommand(state.LayerId, currentOpacity, targetOpacity, scaledDurationSec));
            }
        }

        return commands;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        lock (_sync)
        {
            _layers.Clear();
        }
    }
}
