using System.Runtime;
using Windows.Win32;

namespace OledHelper.Infrastructure;

/// <summary>
/// Compacts managed heaps (including Large Object Heap) and optionally trims cold OS working-set pages
/// strictly when the application enters background <c>Overlay Active</c> runtime with all UI windows closed.
/// </summary>
public static class MemoryOptimizer
{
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
}
