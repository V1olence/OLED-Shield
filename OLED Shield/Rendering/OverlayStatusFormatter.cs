using OledShield.Models;

namespace OledShield.Rendering;

/// <summary>
/// Pure formatter producing the human-readable status summary shown in SettingsWindow and the system tray tooltip.
/// </summary>
internal static class OverlayStatusFormatter {
  public static string Format(
      DimmingProfile activeProfile,
      DimmingProfile? workingEditProfile,
      MonitorDescriptor activeMonitor,
      bool isEditMode,
      bool showUnbakedOnMonitor,
      bool isOverlayEnabled,
      bool isRendererInitialized,
      bool hasActiveOverlay,
      bool hasIndependentLayers,
      int independentLayerCount,
      bool isHdrActive) {
    string profileBadge = $"[{activeProfile.Name}]";
    if (isEditMode) {
      int editActive = LayerBoundsCalculator.CountEnabledLayers(workingEditProfile?.Layers);
      string syncNote = showUnbakedOnMonitor ? "Live Target Monitor Sync ON" : "Target Monitor Showing Previous Bake";
      return $"{profileBadge} EDIT MODE • {editActive} Active Layer(s) • {syncNote}";
    }

    if (!isOverlayEnabled) {
      return isRendererInitialized
          ? $"{profileBadge} Overlay Paused (Baked Texture Retained)"
          : $"{profileBadge} Overlay Paused (GPU Standby)";
    }

    if (!hasActiveOverlay) {
      return $"{profileBadge} Standby — Click 'Edit Overlay' to add PNG layers and Save";
    }

    string hdrBadge = isHdrActive ? "HDR" : "SDR";
    if (activeProfile.UseIndependentLayers && hasIndependentLayers) {
      return $"{profileBadge} Independent Layers • {activeMonitor.Width}×{activeMonitor.Height} {hdrBadge} • {independentLayerCount} Live Layer(s) • Hover Reveal";
    }

    int bakedCount = LayerBoundsCalculator.CountEnabledLayers(activeProfile.Layers);
    return $"{profileBadge} Baked Runtime • {activeMonitor.Width}×{activeMonitor.Height} {hdrBadge} • {bakedCount} Layer(s) • Compact Surface";
  }
}
