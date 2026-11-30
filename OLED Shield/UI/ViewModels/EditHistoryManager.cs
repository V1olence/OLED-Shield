using OledShield.Models;

namespace OledShield.UI.ViewModels;

/// <summary>
/// Manages a bounded 20-step Undo/Redo snapshot history and batch coalescing for Edit Mode.
/// Pure model-level state machine decoupled from WPF and <see cref="Rendering.OverlayEngine"/>.
/// </summary>
internal sealed class EditHistoryManager {
  public const int MaxHistory = 20;

  internal sealed record Snapshot(DimmingProfile Profile, Guid? SelectedLayerId);

  private readonly List<Snapshot> _undoStack = [];
  private readonly List<Snapshot> _redoStack = [];
  private Snapshot? _lastCommittedSnapshot;
  private int _batchDepth;
  private bool _isRestoring;

  public event EventHandler? HistoryChanged;

  public int UndoCount => _undoStack.Count;
  public int RedoCount => _redoStack.Count;
  public bool IsInBatch => _batchDepth > 0;
  public bool IsRestoring => _isRestoring;

  public bool CanUndo => !_isRestoring && _batchDepth == 0 && _undoStack.Count > 0;
  public bool CanRedo => !_isRestoring && _batchDepth == 0 && _redoStack.Count > 0;

  public void Reset(DimmingProfile initialProfile, Guid? selectedLayerId) {
    _undoStack.Clear();
    _redoStack.Clear();
    _batchDepth = 0;
    _lastCommittedSnapshot = new Snapshot(initialProfile.Clone(), selectedLayerId);
    RaiseHistoryChanged();
  }

  public void Clear() {
    _undoStack.Clear();
    _redoStack.Clear();
    _batchDepth = 0;
    _lastCommittedSnapshot = null;
    RaiseHistoryChanged();
  }

  public void BeginBatch() {
    if (_isRestoring) {
      return;
    }

    bool wasInBatch = _batchDepth > 0;
    _batchDepth++;
    if (!wasInBatch) {
      RaiseHistoryChanged();
    }
  }

  public void EndBatch(DimmingProfile? currentProfile, Guid? selectedLayerId) {
    if (_batchDepth <= 0) {
      return;
    }

    _batchDepth--;
    if (_batchDepth == 0 && !_isRestoring && currentProfile is not null) {
      CommitIfChanged(currentProfile, selectedLayerId);
      RaiseHistoryChanged();
    }
  }

  public void UpdateCurrentSelection(Guid? selectedLayerId) {
    if (_isRestoring || _batchDepth > 0 || _lastCommittedSnapshot is null) {
      return;
    }

    _lastCommittedSnapshot = _lastCommittedSnapshot with { SelectedLayerId = selectedLayerId };
  }

  public void CommitIfChanged(DimmingProfile currentProfile, Guid? selectedLayerId) {
    if (_isRestoring) {
      return;
    }

    if (_lastCommittedSnapshot is null) {
      _lastCommittedSnapshot = new Snapshot(currentProfile.Clone(), selectedLayerId);
      return;
    }

    if (AreProfilesEquivalent(_lastCommittedSnapshot.Profile, currentProfile)) {
      return;
    }

    PushBounded(_undoStack, _lastCommittedSnapshot);
    _redoStack.Clear();
    _lastCommittedSnapshot = new Snapshot(currentProfile.Clone(), selectedLayerId);
    RaiseHistoryChanged();
  }

  public bool TryUndo(DimmingProfile currentProfile, Guid? currentSelectedLayerId, out Snapshot? restored) =>
      TryStepHistory(_undoStack, _redoStack, currentProfile, currentSelectedLayerId, out restored);

  public bool TryRedo(DimmingProfile currentProfile, Guid? currentSelectedLayerId, out Snapshot? restored) =>
      TryStepHistory(_redoStack, _undoStack, currentProfile, currentSelectedLayerId, out restored);

  public void RunRestore(Action restoreAction) {
    ArgumentNullException.ThrowIfNull(restoreAction);
    _isRestoring = true;
    try {
      restoreAction();
    } finally {
      _isRestoring = false;
      RaiseHistoryChanged();
    }
  }

  public static void ApplyEditableFields(DimmingProfile source, DimmingProfile target) {
    target.GlobalDimmingStrength = source.GlobalDimmingStrength;
    target.GlobalFeatherSizePx = source.GlobalFeatherSizePx;
    target.GlobalFeatherStrength = source.GlobalFeatherStrength;
    target.UseIndependentLayers = source.UseIndependentLayers;
    target.HoverFadeOutDelayMs = source.HoverFadeOutDelayMs;
    target.HoverFadeInDelayMs = source.HoverFadeInDelayMs;
    target.LinkHoverDelays = source.LinkHoverDelays;
    target.HoverFadeDurationMs = source.HoverFadeDurationMs;
    target.Layers.Clear();
    foreach (MaskRegionLayer layer in source.Layers) {
      target.Layers.Add(layer.Clone());
    }
  }

  public static bool AreProfilesEquivalent(DimmingProfile a, DimmingProfile b) {
    if (Math.Abs(a.GlobalDimmingStrength - b.GlobalDimmingStrength) > 1e-6 ||
        a.GlobalFeatherSizePx != b.GlobalFeatherSizePx ||
        Math.Abs(a.GlobalFeatherStrength - b.GlobalFeatherStrength) > 1e-6 ||
        a.UseIndependentLayers != b.UseIndependentLayers ||
        a.HoverFadeOutDelayMs != b.HoverFadeOutDelayMs ||
        a.HoverFadeInDelayMs != b.HoverFadeInDelayMs ||
        a.LinkHoverDelays != b.LinkHoverDelays ||
        a.HoverFadeDurationMs != b.HoverFadeDurationMs ||
        a.Layers.Count != b.Layers.Count) {
      return false;
    }

    for (int i = 0; i < a.Layers.Count; i++) {
      MaskRegionLayer la = a.Layers[i];
      MaskRegionLayer lb = b.Layers[i];
      if (la.Id != lb.Id ||
          la.Name != lb.Name ||
          la.PngFilePath != lb.PngFilePath ||
          la.IsEnabled != lb.IsEnabled ||
          la.IsLocked != lb.IsLocked ||
          la.IgnoreHover != lb.IgnoreHover ||
          la.OffsetX != lb.OffsetX ||
          la.OffsetY != lb.OffsetY ||
          la.ReferenceMonitorWidth != lb.ReferenceMonitorWidth ||
          la.ReferenceMonitorHeight != lb.ReferenceMonitorHeight ||
          la.CachedImageWidth != lb.CachedImageWidth ||
          la.CachedImageHeight != lb.CachedImageHeight ||
          Math.Abs(la.EffectiveScaleX - lb.EffectiveScaleX) > 1e-4f ||
          Math.Abs(la.EffectiveScaleY - lb.EffectiveScaleY) > 1e-4f ||
          la.IsGeometricShape != lb.IsGeometricShape ||
          la.OverrideDimming != lb.OverrideDimming ||
          Math.Abs(la.DimmingStrength - lb.DimmingStrength) > 1e-6 ||
          la.OverrideFeatherSize != lb.OverrideFeatherSize ||
          la.OverrideFeatherStrength != lb.OverrideFeatherStrength ||
          la.FeatherSizePx != lb.FeatherSizePx ||
          Math.Abs(la.FeatherStrength - lb.FeatherStrength) > 1e-6) {
        return false;
      }
    }

    return true;
  }

  private bool TryStepHistory(
      List<Snapshot> sourceStack,
      List<Snapshot> oppositeStack,
      DimmingProfile currentProfile,
      Guid? currentSelectedLayerId,
      out Snapshot? restored) {
    if (_isRestoring || _batchDepth > 0 || sourceStack.Count == 0) {
      restored = null;
      return false;
    }

    restored = sourceStack[^1];
    sourceStack.RemoveAt(sourceStack.Count - 1);
    PushBounded(oppositeStack, new Snapshot(currentProfile.Clone(), currentSelectedLayerId));
    return true;
  }

  private static void PushBounded(List<Snapshot> stack, Snapshot item) {
    stack.Add(item);
    while (stack.Count > MaxHistory) {
      stack.RemoveAt(0);
    }
  }

  private void RaiseHistoryChanged() => HistoryChanged?.Invoke(this, EventArgs.Empty);
}
