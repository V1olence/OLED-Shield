namespace OledShield.UI.ViewModels;

/// <summary>
/// Narrow presentation host contract consumed by <see cref="LivePreviewCanvas"/> (ISP).
/// </summary>
public interface ILivePreviewSurfaceHost {
  bool IsEditMode { get; }
  bool ConstrainMasksToPreviewBounds { get; }
  string? PreviewBackgroundImagePath { get; }
  IReadOnlyList<LayerItemViewModel> DisplayLayers { get; }
  LayerItemViewModel? SelectedEditLayer { get; set; }
  double CurrentGlobalDimmingFraction { get; }
  double CurrentGlobalFeatherStrengthFraction { get; }
  int ActiveMonitorWidth { get; }
  int ActiveMonitorHeight { get; }
  string ResolveLayerFilePath(string storedPath);
  void BeginUndoBatch();
  void EndUndoBatch();
  void NotifyInteractiveDragChanged();
}
