using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using OledHelper.Models;

namespace OledHelper.UI;

/// <summary>
/// Bindable wrapper around <see cref="MaskRegionLayer"/> enforcing strict Per-Region Override precedence
/// over Global Baseline defaults and mapping coordinates proportionally across monitor resolutions.
/// </summary>
public sealed class LayerItemViewModel : INotifyPropertyChanged
{
    private readonly MaskRegionLayer _model;
    private readonly Func<double> _getGlobalDimming;
    private readonly Func<int> _getGlobalFeatherSize;
    private readonly Func<double> _getGlobalFeatherStrength;
    private readonly Func<(int Width, int Height)> _getActiveMonitorSize;
    private readonly Action _onModified;

    public LayerItemViewModel(
        MaskRegionLayer model,
        Func<double> getGlobalDimming,
        Func<int> getGlobalFeatherSize,
        Func<double> getGlobalFeatherStrength,
        Func<(int Width, int Height)> getActiveMonitorSize,
        Action onModified)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _getGlobalDimming = getGlobalDimming ?? throw new ArgumentNullException(nameof(getGlobalDimming));
        _getGlobalFeatherSize = getGlobalFeatherSize ?? throw new ArgumentNullException(nameof(getGlobalFeatherSize));
        _getGlobalFeatherStrength = getGlobalFeatherStrength ?? throw new ArgumentNullException(nameof(getGlobalFeatherStrength));
        _getActiveMonitorSize = getActiveMonitorSize ?? throw new ArgumentNullException(nameof(getActiveMonitorSize));
        _onModified = onModified ?? throw new ArgumentNullException(nameof(onModified));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MaskRegionLayer Model => _model;
    public Guid Id => _model.Id;

    public string Name
    {
        get => _model.Name;
        set
        {
            if (_model.Name == value) return;
            _model.Name = value;
            OnPropertyChanged();
            _onModified();
        }
    }

    public string PngFilePath
    {
        get => _model.PngFilePath;
        set
        {
            if (_model.PngFilePath == value) return;
            _model.PngFilePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PngFileNameDisplay));
            _onModified();
        }
    }

    public void ForceReloadPng(string filePath)
    {
        _model.PngFilePath = filePath;
        OnPropertyChanged(nameof(PngFilePath));
        OnPropertyChanged(nameof(PngFileNameDisplay));
        _onModified();
    }

    public string PngFileNameDisplay =>
        string.IsNullOrWhiteSpace(_model.PngFilePath) ? "(No PNG loaded)" : Path.GetFileName(_model.PngFilePath);

    public int ImageWidth
    {
        get => _model.CachedImageWidth;
        set
        {
            if (_model.CachedImageWidth == value) return;
            _model.CachedImageWidth = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScaledImageWidth));
            OnPropertyChanged(nameof(ImageDimensionsDisplay));
        }
    }

    public int ImageHeight
    {
        get => _model.CachedImageHeight;
        set
        {
            if (_model.CachedImageHeight == value) return;
            _model.CachedImageHeight = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScaledImageHeight));
            OnPropertyChanged(nameof(ImageDimensionsDisplay));
        }
    }

    public int ScaledImageWidth
    {
        get
        {
            (float sx, _, _) = GetCurrentMonitorScale();
            int baseW = ImageWidth > 0 ? ImageWidth : 400;
            return Math.Max(1, (int)Math.Round(baseW * sx));
        }
    }

    public int ScaledImageHeight
    {
        get
        {
            (_, float sy, _) = GetCurrentMonitorScale();
            int baseH = ImageHeight > 0 ? ImageHeight : 200;
            return Math.Max(1, (int)Math.Round(baseH * sy));
        }
    }

    public string ImageDimensionsDisplay =>
        ImageWidth > 0 && ImageHeight > 0 ? $"{ScaledImageWidth}×{ScaledImageHeight} px" : "Unloaded";

    public bool IsEnabled
    {
        get => _model.IsEnabled;
        set
        {
            if (_model.IsLocked || _model.IsEnabled == value) return;
            _model.IsEnabled = value;
            OnPropertyChanged();
            _onModified();
        }
    }

    public bool IsLocked
    {
        get => _model.IsLocked;
        set
        {
            if (_model.IsLocked == value) return;
            _model.IsLocked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsUnlocked));
            _onModified();
        }
    }

    public bool IsUnlocked => !_model.IsLocked;

    /// <summary>
    /// Physical X coordinate mapped proportionally to the currently selected target monitor.
    /// </summary>
    public int OffsetX
    {
        get
        {
            (float sx, _, _) = GetCurrentMonitorScale();
            return (int)Math.Round(_model.OffsetX * sx);
        }
        set
        {
            if (value == OffsetX) return;
            (float sx, _, _) = GetCurrentMonitorScale();
            _model.OffsetX = (int)Math.Round(value / Math.Max(0.0001f, sx));
            OnPropertyChanged();
            OnPropertyChanged(nameof(CoordinatesDisplay));
            _onModified();
        }
    }

    /// <summary>
    /// Physical Y coordinate mapped proportionally to the currently selected target monitor.
    /// </summary>
    public int OffsetY
    {
        get
        {
            (_, float sy, _) = GetCurrentMonitorScale();
            return (int)Math.Round(_model.OffsetY * sy);
        }
        set
        {
            if (value == OffsetY) return;
            (_, float sy, _) = GetCurrentMonitorScale();
            _model.OffsetY = (int)Math.Round(value / Math.Max(0.0001f, sy));
            OnPropertyChanged();
            OnPropertyChanged(nameof(CoordinatesDisplay));
            _onModified();
        }
    }

    public void SetOffsetsFromDrag(int targetMonitorX, int targetMonitorY)
    {
        if (_model.IsLocked) return;
        (float sx, float sy, _) = GetCurrentMonitorScale();
        int newRefX = (int)Math.Round(targetMonitorX / Math.Max(0.0001f, sx));
        int newRefY = (int)Math.Round(targetMonitorY / Math.Max(0.0001f, sy));

        bool changed = false;
        if (_model.OffsetX != newRefX)
        {
            _model.OffsetX = newRefX;
            OnPropertyChanged(nameof(OffsetX));
            changed = true;
        }
        if (_model.OffsetY != newRefY)
        {
            _model.OffsetY = newRefY;
            OnPropertyChanged(nameof(OffsetY));
            changed = true;
        }
        if (changed)
        {
            OnPropertyChanged(nameof(CoordinatesDisplay));
            _onModified();
        }
    }

    public string CoordinatesDisplay => $"({OffsetX}, {OffsetY})";

    public MaskChannelMode ChannelMode
    {
        get => _model.ChannelMode;
        set
        {
            if (_model.ChannelMode == value) return;
            _model.ChannelMode = value;
            OnPropertyChanged();
            _onModified();
        }
    }

    // --- Hierarchical Dimming (Region Override Strictly Takes Priority Over Global) ---

    public bool OverrideDimming
    {
        get => _model.OverrideDimming;
        set
        {
            if (_model.OverrideDimming == value) return;
            if (value && !_model.OverrideDimming)
            {
                _model.DimmingStrength = _getGlobalDimming();
            }
            _model.OverrideDimming = value;
            NotifyDimmingProperties();
            _onModified();
        }
    }

    public bool IsInheritingGlobalDimming => !_model.OverrideDimming;

    public int DisplayDimmingPercent
    {
        get => (int)Math.Round(ResolveEffectiveDimming(_getGlobalDimming()) * 100.0);
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped == DisplayDimmingPercent)
            {
                return;
            }

            _model.OverrideDimming = true;
            _model.DimmingStrength = clamped / 100.0;
            NotifyDimmingProperties();
            _onModified();
        }
    }

    public string DimmingValueLabel => $"{DisplayDimmingPercent}%";
    public string DimmingShortValueText => OverrideDimming ? $"{DisplayDimmingPercent}%" : $"G:{DisplayDimmingPercent}%";
    public string DimmingBadgeText => OverrideDimming ? $"⚡{DisplayDimmingPercent}%" : $"G:{DisplayDimmingPercent}%";
    public string DimmingPriorityStatusText => OverrideDimming ? "PRIORITY OVERRIDE" : $"Following Global ({DisplayDimmingPercent}%)";

    // --- Hierarchical Outward Feathering (Region Override Takes Priority Over Global) ---

    public bool OverrideFeather
    {
        get => _model.OverrideFeather;
        set
        {
            if (_model.OverrideFeather == value) return;
            if (value && !_model.OverrideFeather)
            {
                _model.FeatherSizePx = _getGlobalFeatherSize();
                _model.FeatherStrength = _getGlobalFeatherStrength();
            }
            _model.OverrideFeather = value;
            NotifyFeatherProperties();
            _onModified();
        }
    }

    public bool IsInheritingGlobalFeather => !_model.OverrideFeather;

    public int DisplayFeatherSizePx
    {
        get => ResolveEffectiveFeatherSize(_getGlobalFeatherSize());
        set
        {
            int clamped = Math.Clamp(value, 0, 200);
            if (clamped == DisplayFeatherSizePx)
            {
                return;
            }

            if (!_model.OverrideFeather)
            {
                _model.FeatherStrength = _getGlobalFeatherStrength();
                _model.OverrideFeather = true;
            }
            _model.FeatherSizePx = clamped;
            NotifyFeatherProperties();
            _onModified();
        }
    }

    public int ScaledEffectiveFeatherSizePx
    {
        get
        {
            (_, _, float su) = GetCurrentMonitorScale();
            return (int)Math.Round(DisplayFeatherSizePx * su);
        }
    }

    public int DisplayFeatherStrengthPercent
    {
        get => (int)Math.Round(ResolveEffectiveFeatherStrength(_getGlobalFeatherStrength()) * 100.0);
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped == DisplayFeatherStrengthPercent)
            {
                return;
            }

            if (!_model.OverrideFeather)
            {
                _model.FeatherSizePx = _getGlobalFeatherSize();
                _model.OverrideFeather = true;
            }
            _model.FeatherStrength = clamped / 100.0;
            NotifyFeatherProperties();
            _onModified();
        }
    }

    public string FeatherSizeLabel => $"{DisplayFeatherSizePx} px";
    public string FeatherShortValueText => $"{ScaledEffectiveFeatherSizePx}px";
    public string FeatherStrengthLabel => $"{DisplayFeatherStrengthPercent}%";
    public string FeatherBadgeText => OverrideFeather ? $"⚡{ScaledEffectiveFeatherSizePx}px" : $"{ScaledEffectiveFeatherSizePx}px";
    public string FeatherPriorityStatusText => OverrideFeather ? "PRIORITY OVERRIDE" : "Following Global";

    public double ResolveEffectiveDimming(double globalDimming) => _model.ResolveEffectiveDimming(globalDimming);
    public int ResolveEffectiveFeatherSize(int globalSize) => _model.ResolveEffectiveFeatherSize(globalSize);
    public double ResolveEffectiveFeatherStrength(double globalStrength) => _model.ResolveEffectiveFeatherStrength(globalStrength);

    public void RefreshInheritedBindings()
    {
        if (!_model.OverrideDimming)
        {
            NotifyDimmingProperties();
        }
        if (!_model.OverrideFeather)
        {
            NotifyFeatherProperties();
        }
    }

    public void RefreshMonitorScaleBindings()
    {
        OnPropertyChanged(nameof(OffsetX));
        OnPropertyChanged(nameof(OffsetY));
        OnPropertyChanged(nameof(CoordinatesDisplay));
        OnPropertyChanged(nameof(ScaledImageWidth));
        OnPropertyChanged(nameof(ScaledImageHeight));
        OnPropertyChanged(nameof(ImageDimensionsDisplay));
        OnPropertyChanged(nameof(ScaledEffectiveFeatherSizePx));
        OnPropertyChanged(nameof(FeatherShortValueText));
        OnPropertyChanged(nameof(FeatherBadgeText));
    }

    private (float ScaleX, float ScaleY, float UniformScale) GetCurrentMonitorScale()
    {
        (int monW, int monH) = _getActiveMonitorSize();
        return _model.ComputeScaleForMonitor(monW, monH);
    }

    private void NotifyDimmingProperties()
    {
        OnPropertyChanged(nameof(OverrideDimming));
        OnPropertyChanged(nameof(IsInheritingGlobalDimming));
        OnPropertyChanged(nameof(DisplayDimmingPercent));
        OnPropertyChanged(nameof(DimmingValueLabel));
        OnPropertyChanged(nameof(DimmingShortValueText));
        OnPropertyChanged(nameof(DimmingBadgeText));
        OnPropertyChanged(nameof(DimmingPriorityStatusText));
    }

    private void NotifyFeatherProperties()
    {
        OnPropertyChanged(nameof(OverrideFeather));
        OnPropertyChanged(nameof(IsInheritingGlobalFeather));
        OnPropertyChanged(nameof(DisplayFeatherSizePx));
        OnPropertyChanged(nameof(ScaledEffectiveFeatherSizePx));
        OnPropertyChanged(nameof(DisplayFeatherStrengthPercent));
        OnPropertyChanged(nameof(FeatherSizeLabel));
        OnPropertyChanged(nameof(FeatherShortValueText));
        OnPropertyChanged(nameof(FeatherStrengthLabel));
        OnPropertyChanged(nameof(FeatherBadgeText));
        OnPropertyChanged(nameof(FeatherPriorityStatusText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
