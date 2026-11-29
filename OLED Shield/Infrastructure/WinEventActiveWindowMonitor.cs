using System.IO;
using System.Windows.Threading;
using OledShield.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Accessibility;

namespace OledShield.Infrastructure;

/// <summary>
/// Zero-polling, event-driven foreground application monitor backed by <c>SetWinEventHook</c>
/// (<c>EVENT_SYSTEM_FOREGROUND</c>, <c>WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS</c>).
/// - Guards against hung/loading game windows via <c>IsHungAppWindow</c>.
/// - Skips <c>OpenProcess</c>/<c>GetWindowText</c> completely when no per-app profile bindings exist.
/// - Caches both positive <c>(PID, CreationTime)</c> metadata and negative <c>ERROR_ACCESS_DENIED</c> entries
///   for elevated/anti-cheat protected games so kernel syscalls are never spammed.
/// </summary>
public sealed unsafe class WinEventActiveWindowMonitor : IActiveWindowMonitor
{
    private const int MaxCachedProcesses = 64;
    private const int ObjIdWindow = 0;
    private const long AccessDeniedRetryTtlMs = 10_000;

    private readonly record struct CachedProcessEntry(
        ulong CreationTimeTicks,
        string ProcessName,
        string? ExecutablePath,
        bool IsAccessDenied,
        long DeniedExpiresTick64);

    private readonly Dispatcher _dispatcher;
    private readonly Func<bool>? _shouldQueryProcessMetadata;
    private readonly WINEVENTPROC _winEventProc;
    private readonly Action _startOnStaDelegate;
    private readonly Action _stopOnStaDelegate;
    private readonly Dictionary<uint, CachedProcessEntry> _processCache = new(capacity: 32);
    private readonly uint _ownProcessId;

    private HWINEVENTHOOK _hookHandle;
    private nint _lastWindowHandle;
    private uint _lastWindowPid;
    private string _lastProcessName = string.Empty;
    private string? _lastExecutablePath;
    private string _lastWindowTitle = string.Empty;
    private volatile bool _isRunning;
    private bool _disposed;

    public WinEventActiveWindowMonitor(Dispatcher dispatcher, Func<bool>? shouldQueryProcessMetadata = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _shouldQueryProcessMetadata = shouldQueryProcessMetadata;
        _winEventProc = OnWinEventCallback;
        _startOnStaDelegate = StartOnStaThread;
        _stopOnStaDelegate = StopOnStaThread;
        _ownProcessId = (uint)Environment.ProcessId;
    }

    public event EventHandler<ForegroundWindowInfo>? ForegroundWindowChanged;

    public bool IsRunning => _isRunning;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isRunning)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            StartOnStaThread();
        }
        else
        {
            _dispatcher.Invoke(_startOnStaDelegate);
        }
    }

    public void Stop()
    {
        if (!_isRunning && _hookHandle.IsNull)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            StopOnStaThread();
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.Invoke(_stopOnStaDelegate);
        }
    }

    private void StartOnStaThread()
    {
        if (_disposed || _isRunning)
        {
            return;
        }

        uint flags = PInvoke.WINEVENT_OUTOFCONTEXT | PInvoke.WINEVENT_SKIPOWNPROCESS;
        _hookHandle = PInvoke.SetWinEventHook(
            PInvoke.EVENT_SYSTEM_FOREGROUND,
            PInvoke.EVENT_SYSTEM_FOREGROUND,
            HMODULE.Null,
            _winEventProc,
            0,
            0,
            flags);

        _isRunning = !_hookHandle.IsNull;
    }

    private void StopOnStaThread()
    {
        _isRunning = false;
        if (!_hookHandle.IsNull)
        {
            PInvoke.UnhookWinEvent(_hookHandle);
            _hookHandle = default;
        }
    }

    private void OnWinEventCallback(
        HWINEVENTHOOK hWinEventHook,
        uint @event,
        HWND hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || !_isRunning || hwnd.IsNull || idObject != ObjIdWindow)
        {
            return;
        }

        EventHandler<ForegroundWindowInfo>? handler = ForegroundWindowChanged;
        if (handler is null)
        {
            return;
        }

        // Never block or query a hung / shader-compiling unresponsive game window on the STA thread.
        if (PInvoke.IsHungAppWindow(hwnd))
        {
            return;
        }

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0 || pid == _ownProcessId)
        {
            return;
        }

        nint rawHwnd = (nint)hwnd.Value;

        // Fast path when no per-app profile bindings exist: emit HWND/PID for topmost enforcement with 0 OpenProcess/GetWindowText syscalls!
        if (_shouldQueryProcessMetadata is not null && !_shouldQueryProcessMetadata())
        {
            handler.Invoke(this, new ForegroundWindowInfo(rawHwnd, pid, string.Empty, null, string.Empty));
            return;
        }

        string processName;
        string? executablePath;

        // L1 (HWND, PID) cache hit avoids even OpenProcess + GetProcessTimes when Alt-Tabbing back to the exact same window!
        if (rawHwnd == _lastWindowHandle && pid == _lastWindowPid && _lastProcessName.Length > 0)
        {
            processName = _lastProcessName;
            executablePath = _lastExecutablePath;
        }
        else
        {
            (processName, executablePath) = ResolveCachedProcessMetadata(pid);
            _lastWindowHandle = rawHwnd;
            _lastWindowPid = pid;
            _lastProcessName = processName;
            _lastExecutablePath = executablePath;
        }

        string windowTitle = ReadWindowTitleZeroAllocIfUnchanged(hwnd);

        handler.Invoke(
            this,
            new ForegroundWindowInfo(
                rawHwnd,
                pid,
                processName,
                executablePath,
                windowTitle));
    }

    internal (string ProcessName, string? ExecutablePath) ResolveProcessMetadataForTest(uint pid) =>
        ResolveCachedProcessMetadata(pid);

    private (string ProcessName, string? ExecutablePath) ResolveCachedProcessMetadata(uint pid)
    {
        long nowTick64 = Environment.TickCount64;
        if (_processCache.TryGetValue(pid, out CachedProcessEntry existingEntry) &&
            existingEntry.IsAccessDenied &&
            nowTick64 < existingEntry.DeniedExpiresTick64)
        {
            return (existingEntry.ProcessName, existingEntry.ExecutablePath);
        }

        HANDLE hProcess = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess.IsNull)
        {
            // Cache negative result (e.g. kernel anti-cheat stripped handle or protected system process) with bounded TTL.
            if (_processCache.Count >= MaxCachedProcesses)
            {
                _processCache.Clear();
            }

            string fallbackName = existingEntry.ProcessName ?? string.Empty;
            _processCache[pid] = new CachedProcessEntry(
                CreationTimeTicks: 0,
                ProcessName: fallbackName,
                ExecutablePath: existingEntry.ExecutablePath,
                IsAccessDenied: true,
                DeniedExpiresTick64: nowTick64 + AccessDeniedRetryTtlMs);

            return (fallbackName, existingEntry.ExecutablePath);
        }

        try
        {
            ulong creationTicks = 0;
            System.Runtime.InteropServices.ComTypes.FILETIME creationTime = default;
            System.Runtime.InteropServices.ComTypes.FILETIME exitTime = default;
            System.Runtime.InteropServices.ComTypes.FILETIME kernelTime = default;
            System.Runtime.InteropServices.ComTypes.FILETIME userTime = default;

            if (PInvoke.GetProcessTimes(hProcess, &creationTime, &exitTime, &kernelTime, &userTime))
            {
                creationTicks = ((ulong)(uint)creationTime.dwHighDateTime << 32) | (uint)creationTime.dwLowDateTime;
            }

            if (creationTicks != 0 &&
                !existingEntry.IsAccessDenied &&
                existingEntry.CreationTimeTicks == creationTicks &&
                existingEntry.ProcessName is not null)
            {
                return (existingEntry.ProcessName, existingEntry.ExecutablePath);
            }

            const int MaxPathChars = 512;
            char* pathBuf = stackalloc char[MaxPathChars];
            uint size = MaxPathChars;
            string? fullExePath = null;
            string procName = string.Empty;

            if (PInvoke.QueryFullProcessImageName(hProcess, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(pathBuf), &size) && size > 0)
            {
                ReadOnlySpan<char> pathSpan = new(pathBuf, (int)size);
                fullExePath = new string(pathSpan);
                ReadOnlySpan<char> fileNameNoExt = Path.GetFileNameWithoutExtension(pathSpan);
                procName = fileNameNoExt.Length > 0 ? new string(fileNameNoExt) : string.Empty;
            }

            if (_processCache.Count >= MaxCachedProcesses)
            {
                _processCache.Clear();
            }

            _processCache[pid] = new CachedProcessEntry(
                creationTicks,
                procName,
                fullExePath,
                IsAccessDenied: false,
                DeniedExpiresTick64: 0);
            return (procName, fullExePath);
        }
        finally
        {
            PInvoke.CloseHandle(hProcess);
        }
    }

    private string ReadWindowTitleZeroAllocIfUnchanged(HWND hwnd)
    {
        const int MaxTitleChars = 256;
        char* titleBuf = stackalloc char[MaxTitleChars];
        int len = PInvoke.GetWindowText(hwnd, titleBuf, MaxTitleChars);
        if (len <= 0)
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = new(titleBuf, len);
        if (span.SequenceEqual(_lastWindowTitle.AsSpan()))
        {
            return _lastWindowTitle;
        }

        string allocated = new(span);
        _lastWindowTitle = allocated;
        return allocated;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
        _processCache.Clear();
    }
}
