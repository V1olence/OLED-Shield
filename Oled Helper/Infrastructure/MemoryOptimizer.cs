using System.Runtime;
using System.Windows.Threading;
using Windows.Win32;

namespace OledHelper.Infrastructure;

/// <summary>
/// Compacts managed heaps (including Large Object Heap) and optionally trims cold OS working-set pages
/// once UI windows or Edit Mode buffers have finished tearing down off the WPF dispatcher/MediaContext stack.
/// </summary>
public static class MemoryOptimizer
{
    private static DispatcherTimer? _deferredTrimTimer;
    private static bool _pendingTrimWorkingSet;

    public static void CompactAndTrimForActiveBackgroundRuntime(bool trimWorkingSet)
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            if (trimWorkingSet)
            {
                _ = PInvoke.SetProcessWorkingSetSize(PInvoke.GetCurrentProcess(), unchecked((nuint)(-1)), unchecked((nuint)(-1)));
            }
        }
        catch
        {
            // Best-effort memory compaction.
        }
    }

    /// <summary>
    /// Schedules a coalesced, one-shot heap compaction + optional OS working-set trim after <paramref name="delayMs"/>
    /// at <see cref="DispatcherPriority.ApplicationIdle"/>. Running asynchronously guarantees that <c>Window.Close()</c>
    /// has unwound off the call stack and WPF's <c>MediaContext</c> has released native software backbuffers first.
    /// </summary>
    public static void ScheduleDeferredCompactAndTrim(Dispatcher dispatcher, bool trimWorkingSet = true, int delayMs = 200)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => ScheduleDeferredCompactAndTrim(dispatcher, trimWorkingSet, delayMs)));
            return;
        }

        _pendingTrimWorkingSet |= trimWorkingSet;

        if (_deferredTrimTimer is not null)
        {
            _deferredTrimTimer.Stop();
            _deferredTrimTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, delayMs));
            _deferredTrimTimer.Start();
            return;
        }

        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(Math.Max(50, delayMs)),
            DispatcherPriority.ApplicationIdle,
            OnDeferredTrimTick,
            dispatcher);
        _deferredTrimTimer = timer;
        timer.Start();
    }

    private static void OnDeferredTrimTick(object? sender, EventArgs e)
    {
        if (_deferredTrimTimer is not null)
        {
            _deferredTrimTimer.Stop();
            _deferredTrimTimer.Tick -= OnDeferredTrimTick;
            _deferredTrimTimer = null;
        }

        bool trimWs = _pendingTrimWorkingSet;
        _pendingTrimWorkingSet = false;
        CompactAndTrimForActiveBackgroundRuntime(trimWorkingSet: trimWs);
    }
}
