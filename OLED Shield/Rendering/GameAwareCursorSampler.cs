using System.Runtime.CompilerServices;
using OledShield.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OledShield.Rendering;

/// <summary>
/// Shared Win32 cursor sampling, 3D game capture-box/center-lock filtering, and smoothstep math
/// used by both <see cref="IndependentLayerHoverController"/> and <see cref="AdaptiveBakedCursorTracker"/>.
/// </summary>
internal static unsafe class GameAwareCursorSampler {
  public const int MicroJitterDeadzonePx = 2;
  private const int MaxClipCaptureBoxSizePx = 64;
  private static readonly uint CursorInfoByteSize = (uint)sizeof(CURSORINFO);

  public readonly record struct CursorSample(bool IsUsable, int ScreenX, int ScreenY);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static long PackMonitorCenter(MonitorDescriptor monitor) {
    int centerX = monitor.Left + (monitor.Width / 2);
    int centerY = monitor.Top + (monitor.Height / 2);
    return ((long)(uint)centerX) | ((long)(uint)centerY << 32);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool IsCursorClippedToGameCaptureBox() {
    if (!PInvoke.GetClipCursor(out RECT clip)) {
      return false;
    }

    int w = clip.right - clip.left;
    int h = clip.bottom - clip.top;
    return w > 0 && h > 0 && w <= MaxClipCaptureBoxSizePx && h <= MaxClipCaptureBoxSizePx;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static CursorSample Sample(
      long packedMonitorCenter,
      ref IndependentLayerHoverController.CenterLockDetectorState centerLock) {
    var cursorInfo = new CURSORINFO { cbSize = CursorInfoByteSize };
    bool cursorVisible = PInvoke.GetCursorInfo(ref cursorInfo) &&
                         (cursorInfo.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0;

    if (!cursorVisible) {
      centerLock.Reset();
      return new CursorSample(false, int.MinValue, int.MinValue);
    }

    int screenX = cursorInfo.ptScreenPos.X;
    int screenY = cursorInfo.ptScreenPos.Y;
    int monCenterX = (int)(uint)(packedMonitorCenter & 0xFFFFFFFF);
    int monCenterY = (int)(uint)((ulong)packedMonitorCenter >> 32);

    bool lockedByGame = IsCursorClippedToGameCaptureBox() ||
                        centerLock.UpdateAndCheckLocked(screenX, screenY, monCenterX, monCenterY);

    return lockedByGame
        ? new CursorSample(false, int.MinValue, int.MinValue)
        : new CursorSample(true, screenX, screenY);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static float SmoothStepLerp(float from, float to, double u) {
    double clamped = Math.Clamp(u, 0.0, 1.0);
    double smooth = clamped * clamped * (3.0 - (2.0 * clamped));
    return (float)Math.Clamp(from + ((to - from) * smooth), 0.0, 1.0);
  }
}
