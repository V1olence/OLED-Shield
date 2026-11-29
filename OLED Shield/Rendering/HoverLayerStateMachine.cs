using System.Diagnostics;
using OledShield.Models;

namespace OledShield.Rendering;

/// <summary>
/// Pure, zero-allocation hover delay and smoothstep animation state machine for independent layers.
/// Caller is responsible for thread synchronization.
/// </summary>
internal sealed class HoverLayerStateMachine {
  internal readonly record struct PendingAnimationCommand(
      Guid LayerId,
      float FromOpacity,
      float ToOpacity,
      double DurationSeconds,
      int Epoch);

  private struct LayerHoverSlot {
    public Guid LayerId;
    public LayerAlphaHitMap HitMap;
    public float AnimFrom;
    public float AnimTo;
    public long AnimStartTicks;
    public double AnimDurationSec;
    public bool DesiredRevealed;
    public long PendingSinceTicks;
    public bool HasPending;
    public bool PendingTargetRevealed;

    public readonly float EvaluateCurrentOpacity(long nowTicks) {
      if (AnimDurationSec <= 0.0001) {
        return AnimTo;
      }

      double elapsed = (nowTicks - AnimStartTicks) / (double)Stopwatch.Frequency;
      if (elapsed <= 0.0) {
        return AnimFrom;
      }
      if (elapsed >= AnimDurationSec) {
        return AnimTo;
      }

      return GameAwareCursorSampler.SmoothStepLerp(AnimFrom, AnimTo, elapsed / AnimDurationSec);
    }
  }

  private LayerHoverSlot[] _slots = new LayerHoverSlot[8];
  private int _slotCount;
  private int _configEpoch;
  private PendingAnimationCommand[] _pendingCommands = new PendingAnimationCommand[16];
  private int _pendingCommandCount;
  private Guid[] _pendingResetIds = new Guid[16];
  private int _pendingResetCount;

  private double _fadeOutDelaySec = 0.15;
  private double _fadeInDelaySec = 0.15;
  private double _fadeDurationSec = 0.25;

  public int SlotCount => _slotCount;
  public int ConfigEpoch => _configEpoch;

  public void Configure(
      IReadOnlyList<IndependentLayerHoverController.TrackedLayer> trackedLayers,
      int fadeOutDelayMs,
      int fadeInDelayMs,
      int fadeDurationMs) {
    _configEpoch++;
    int count = trackedLayers.Count;
    if (_slots.Length < count) {
      _slots = new LayerHoverSlot[Math.Max(count, _slots.Length * 2)];
    }
    if (_pendingCommands.Length < count * 2) {
      _pendingCommands = new PendingAnimationCommand[Math.Max(16, count * 2)];
    }
    if (_pendingResetIds.Length < count) {
      _pendingResetIds = new Guid[Math.Max(16, count)];
    }

    _slotCount = count;
    _pendingCommandCount = 0;
    _fadeOutDelaySec = Math.Clamp(fadeOutDelayMs, 0, 5000) / 1000.0;
    _fadeInDelaySec = Math.Clamp(fadeInDelayMs, 0, 5000) / 1000.0;
    _fadeDurationSec = Math.Clamp(fadeDurationMs, 50, 3000) / 1000.0;

    for (int i = 0; i < count; i++) {
      IndependentLayerHoverController.TrackedLayer src = trackedLayers[i];
      _slots[i] = new LayerHoverSlot {
        LayerId = src.LayerId,
        HitMap = src.HitMap,
        AnimFrom = 1f,
        AnimTo = 1f
      };
    }
  }

  public PixelRect ComputeLocalUnionBounds() {
    PixelRect localUnion = PixelRect.Empty;
    ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
    for (int i = 0; i < slots.Length; i++) {
      localUnion = localUnion.Union(slots[i].HitMap.MonitorBounds);
    }
    return localUnion;
  }

  public void Clear() {
    _configEpoch++;
    Array.Clear(_slots, 0, _slotCount);
    _slotCount = 0;
    _pendingCommandCount = 0;
    _pendingResetCount = 0;
  }

  public bool EvaluateAndQueueCommands(
      MonitorDescriptor monitor,
      bool isCursorVisible,
      int screenX,
      int screenY,
      long nowTicks,
      out bool anyPendingDelay,
      out bool anyRevealedOrPending) {
    anyPendingDelay = false;
    bool queuedAny = false;

    if (_slotCount == 0) {
      anyRevealedOrPending = false;
      return false;
    }

    bool onMonitor = isCursorVisible &&
                     screenX >= monitor.Left && screenX < monitor.Right &&
                     screenY >= monitor.Top && screenY < monitor.Bottom;

    int localX = screenX - monitor.Left;
    int localY = screenY - monitor.Top;
    bool anyRevealed = false;
    int epoch = _configEpoch;

    Span<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
    for (int i = 0; i < slots.Length; i++) {
      ref LayerHoverSlot slot = ref slots[i];
      bool isHovered = onMonitor && slot.HitMap.ContainsMonitorPoint(localX, localY);

      if (isHovered == slot.DesiredRevealed) {
        slot.HasPending = false;
        if (slot.DesiredRevealed) {
          anyRevealed = true;
        }
        continue;
      }

      double requiredDelaySec = isHovered ? _fadeOutDelaySec : _fadeInDelaySec;

      if (!slot.HasPending || slot.PendingTargetRevealed != isHovered) {
        slot.PendingSinceTicks = nowTicks;
        slot.PendingTargetRevealed = isHovered;
        slot.HasPending = true;
      }

      double waitedSec = (nowTicks - slot.PendingSinceTicks) / (double)Stopwatch.Frequency;
      if (waitedSec < requiredDelaySec) {
        anyPendingDelay = true;
        if (slot.DesiredRevealed) {
          anyRevealed = true;
        }
        continue;
      }

      float currentOpacity = slot.EvaluateCurrentOpacity(nowTicks);
      float targetOpacity = isHovered ? 0f : 1f;
      double scaledDurationSec = _fadeDurationSec * Math.Abs(targetOpacity - currentOpacity);

      slot.AnimFrom = currentOpacity;
      slot.AnimTo = targetOpacity;
      slot.AnimStartTicks = nowTicks;
      slot.AnimDurationSec = scaledDurationSec;
      slot.DesiredRevealed = isHovered;
      slot.HasPending = false;

      if (isHovered) {
        anyRevealed = true;
      }

      EnqueueCommand(new PendingAnimationCommand(slot.LayerId, currentOpacity, targetOpacity, scaledDurationSec, epoch));
      queuedAny = true;
    }

    anyRevealedOrPending = anyRevealed || anyPendingDelay;
    return queuedAny;
  }

  public bool CollectResetsToVisible() {
    _configEpoch++;
    _pendingCommandCount = 0;
    _pendingResetCount = 0;
    bool hasResets = false;

    Span<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
    for (int i = 0; i < slots.Length; i++) {
      ref LayerHoverSlot slot = ref slots[i];
      slot.HasPending = false;
      if (slot.DesiredRevealed || slot.AnimTo < 0.999f) {
        slot.DesiredRevealed = false;
        slot.AnimFrom = 1f;
        slot.AnimTo = 1f;
        slot.AnimDurationSec = 0;
        _pendingResetIds[_pendingResetCount++] = slot.LayerId;
        hasResets = true;
      }
    }

    return hasResets;
  }

  public int DrainPendingCommands(
      Span<PendingAnimationCommand> stackBuffer,
      out PendingAnimationCommand[]? overflowBuffer,
      out int currentEpoch) {
    currentEpoch = _configEpoch;
    int count = _pendingCommandCount;
    overflowBuffer = null;

    if (count == 0) {
      return 0;
    }

    if (count <= stackBuffer.Length) {
      _pendingCommands.AsSpan(0, count).CopyTo(stackBuffer);
    } else {
      overflowBuffer = new PendingAnimationCommand[count];
      _pendingCommands.AsSpan(0, count).CopyTo(overflowBuffer);
    }

    _pendingCommandCount = 0;
    return count;
  }

  public int DrainPendingResets(Span<Guid> stackBuffer, out Guid[]? overflowBuffer) {
    int count = _pendingResetCount;
    overflowBuffer = null;

    if (count == 0) {
      return 0;
    }

    if (count <= stackBuffer.Length) {
      _pendingResetIds.AsSpan(0, count).CopyTo(stackBuffer);
    } else {
      overflowBuffer = new Guid[count];
      _pendingResetIds.AsSpan(0, count).CopyTo(overflowBuffer);
    }

    _pendingResetCount = 0;
    return count;
  }

  public float GetLayerOpacity(Guid layerId, long nowTicks) {
    ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
    for (int i = 0; i < slots.Length; i++) {
      if (slots[i].LayerId == layerId) {
        return slots[i].EvaluateCurrentOpacity(nowTicks);
      }
    }
    return 1f;
  }

  public bool GetLayerDesiredRevealed(Guid layerId) {
    ReadOnlySpan<LayerHoverSlot> slots = _slots.AsSpan(0, _slotCount);
    for (int i = 0; i < slots.Length; i++) {
      if (slots[i].LayerId == layerId) {
        return slots[i].DesiredRevealed;
      }
    }
    return false;
  }

  private void EnqueueCommand(PendingAnimationCommand command) {
    for (int i = 0; i < _pendingCommandCount; i++) {
      if (_pendingCommands[i].LayerId == command.LayerId) {
        _pendingCommands[i] = command;
        return;
      }
    }

    if (_pendingCommands.Length <= _pendingCommandCount) {
      var grown = new PendingAnimationCommand[Math.Max(_pendingCommandCount + 1, _pendingCommands.Length * 2)];
      _pendingCommands.AsSpan(0, _pendingCommandCount).CopyTo(grown);
      _pendingCommands = grown;
    }

    _pendingCommands[_pendingCommandCount++] = command;
  }
}
