using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using OledHelper.Abstractions;
using OledHelper.Models;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledHelper.Rendering;

/// <summary>
/// Ultra-lightweight cursor hover controller for Independent Layers Mode.
/// Polls <c>GetCursorInfo</c> at ~30 Hz (0 mouse hooks, ignores hidden game cursors where CURSOR_SHOWING == 0),
/// hit-tests against each layer's downscaled alpha silhouette in O(1), and triggers native DirectComposition
/// GPU opacity animations via a single <c>Commit()</c> per transition (zero SwapChain.Present, VRR/OLED flicker-free).
/// </summary>
public sealed class IndependentLayerHoverController : IDisposable
{
    public sealed record TrackedLayer(Guid LayerId, LayerAlphaHitMap HitMap);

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

    private readonly IOverlayRenderer _renderer;
    private readonly DispatcherTimer _pollTimer;
    private readonly List<LayerHoverState> _layers = [];

    private MonitorDescriptor? _monitor;
    private double _fadeOutDelaySec = 0.15;
    private double _fadeInDelaySec = 0.15;
    private double _fadeDurationSec = 0.25;
    private bool _isRunning;
    private bool _disposed;

    public IndependentLayerHoverController(Dispatcher dispatcher, IOverlayRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));

        _pollTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(33),
            DispatcherPriority.Background,
            OnPollTick,
            dispatcher);
        _pollTimer.Stop();
    }

    public bool IsRunning => _isRunning;
    public int TrackedLayerCount => _layers.Count;

    public void Configure(
        IReadOnlyList<TrackedLayer> trackedLayers,
        MonitorDescriptor monitor,
        int fadeOutDelayMs,
        int fadeInDelayMs,
        int fadeDurationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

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
            Stop();
        }
    }

    public void Clear()
    {
        Stop();
        _layers.Clear();
        _monitor = null;
    }

    public void Start()
    {
        if (_disposed || _layers.Count == 0 || _monitor is null)
        {
            return;
        }

        if (!_isRunning)
        {
            _isRunning = true;
            _pollTimer.Start();
        }
    }

    public void Stop(bool resetOpacitiesToVisible = false)
    {
        if (_isRunning)
        {
            _isRunning = false;
            _pollTimer.Stop();
        }

        if (resetOpacitiesToVisible && _layers.Count > 0 && _renderer.HasIndependentLayers)
        {
            bool changed = false;
            foreach (LayerHoverState state in _layers)
            {
                state.PendingSinceTicks = null;
                if (state.DesiredRevealed || state.AnimTo < 0.999f)
                {
                    state.DesiredRevealed = false;
                    state.AnimFrom = 1f;
                    state.AnimTo = 1f;
                    state.AnimDurationSec = 0;
                    _renderer.SetIndependentLayerOpacity(state.LayerId, 1f, commit: false);
                    changed = true;
                }
            }

            if (changed)
            {
                _renderer.CommitComposition();
            }
        }
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isRunning || _monitor is null || _layers.Count == 0 || !_renderer.HasIndependentLayers)
        {
            return;
        }

        var cursorInfo = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
        bool cursorVisible = PInvoke.GetCursorInfo(ref cursorInfo) &&
                             (cursorInfo.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0;

        int screenX = cursorVisible ? cursorInfo.ptScreenPos.X : 0;
        int screenY = cursorVisible ? cursorInfo.ptScreenPos.Y : 0;

        EvaluateAtCursor(cursorVisible, screenX, screenY, Stopwatch.GetTimestamp());
    }

    internal float GetLayerOpacityForSelfTest(Guid layerId, long? nowTicks = null)
    {
        LayerHoverState? state = _layers.FirstOrDefault(l => l.LayerId == layerId);
        return state is null ? 1f : state.EvaluateCurrentOpacity(nowTicks ?? Stopwatch.GetTimestamp());
    }

    internal bool GetLayerDesiredRevealedForSelfTest(Guid layerId)
    {
        LayerHoverState? state = _layers.FirstOrDefault(l => l.LayerId == layerId);
        return state is { DesiredRevealed: true };
    }

    internal void EvaluateAtCursor(bool isCursorVisible, int screenX, int screenY, long nowTicks)
    {
        if (_monitor is null || _layers.Count == 0 || !_renderer.HasIndependentLayers)
        {
            return;
        }

        MonitorDescriptor mon = _monitor;
        bool onMonitor = isCursorVisible &&
                         screenX >= mon.Left && screenX < mon.Right &&
                         screenY >= mon.Top && screenY < mon.Bottom;

        int localX = screenX - mon.Left;
        int localY = screenY - mon.Top;
        bool anyAnimationStarted = false;

        foreach (LayerHoverState state in _layers)
        {
            bool isHovered = onMonitor && state.HitMap.ContainsMonitorPoint(localX, localY);

            if (isHovered == state.DesiredRevealed)
            {
                // Already in (or animating toward) the matching state; cancel any pending reversal delay.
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

            _renderer.AnimateIndependentLayerOpacity(
                state.LayerId,
                currentOpacity,
                targetOpacity,
                scaledDurationSec,
                commit: false);
            anyAnimationStarted = true;
        }

        if (anyAnimationStarted)
        {
            _renderer.CommitComposition();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _layers.Clear();
    }
}
