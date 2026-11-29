using System.Windows.Threading;

namespace OledShield.Rendering;

/// <summary>
/// Zero-allocation coalescing dispatcher for parameterless UI-thread notifications.
/// Guarantees at most one queued <see cref="Dispatcher.BeginInvoke(Delegate, object[])"/> per burst.
/// </summary>
internal sealed class UiDispatcherCoalescer {
  private readonly Dispatcher _dispatcher;
  private readonly Action _callback;
  private readonly Action _drainDelegate;
  private int _queued;

  public UiDispatcherCoalescer(Dispatcher dispatcher, Action callback) {
    _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    _drainDelegate = Drain;
  }

  public void Post() {
    if (Interlocked.CompareExchange(ref _queued, 1, 0) == 0) {
      _dispatcher.BeginInvoke(_drainDelegate);
    }
  }

  private void Drain() {
    Interlocked.Exchange(ref _queued, 0);
    _callback();
  }
}

/// <summary>
/// Zero-allocation coalescing dispatcher carrying the latest payload <typeparamref name="T"/> to the UI thread.
/// Executes synchronously when already on the UI thread to avoid unnecessary dispatch overhead.
/// </summary>
internal sealed class UiDispatcherCoalescer<T> {
  private readonly Dispatcher _dispatcher;
  private readonly Action<T> _callback;
  private readonly Action _drainDelegate;
  private readonly object _sync = new();
  private int _queued;
  private bool _hasValue;
  private T _latest = default!;

  public UiDispatcherCoalescer(Dispatcher dispatcher, Action<T> callback) {
    _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    _drainDelegate = Drain;
  }

  public void Post(T value, bool executeInlineIfOnUiThread = true) {
    if (executeInlineIfOnUiThread && _dispatcher.CheckAccess()) {
      _callback(value);
      return;
    }

    lock (_sync) {
      _latest = value;
      _hasValue = true;
    }

    if (Interlocked.CompareExchange(ref _queued, 1, 0) == 0) {
      _dispatcher.BeginInvoke(_drainDelegate);
    }
  }

  public void ResetPending(T resetValue) {
    lock (_sync) {
      _latest = resetValue;
      _hasValue = false;
    }
  }

  private void Drain() {
    Interlocked.Exchange(ref _queued, 0);
    T value;
    lock (_sync) {
      if (!_hasValue) {
        return;
      }
      value = _latest;
      _latest = default!;
      _hasValue = false;
    }
    _callback(value);
  }
}
