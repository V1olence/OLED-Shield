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
    private readonly Action<LayerItemViewModel>? _onDeleteRequested;
    private readonly Func<bool>? _isPositionConstrainedToBounds;

    private bool _isSelected;
    private bool _isSettingsExpanded = true;

    private RelayCommand? _toggleLockCommand;
    private RelayCommand? _deleteLayerCommand;
    private RelayCommand? _toggleSettingsExpandedCommand;
    private RelayCommand? _toggleDimmingModeCommand;
    private RelayCommand? _toggleFeatherSizeModeCommand;
    private RelayCommand? _toggleFeatherStrengthModeCommand;
    private RelayCommand? _stepOffsetXUpCommand;
    private RelayCommand? _stepOffsetXDownCommand;
    private RelayCommand? _stepOffsetYUpCommand;
    private RelayCommand? _stepOffsetYDownCommand;
    private RelayCommand? _stepDimmingUpCommand;
    private RelayCommand? _stepDimmingDownCommand;
    private RelayCommand? _stepFeatherSizeUpCommand;
    private RelayCommand? _stepFeatherSizeDownCommand;
    private RelayCommand? _stepFeatherStrengthUpCommand;
    private RelayCommand? _stepFeatherStrengthDownCommand;

    public LayerItemViewModel(
        MaskRegionLayer model,
        Func<double> getGlobalDimming,
        Func<int> getGlobalFeatherSize,
        Func<double> getGlobalFeatherStrength,
        Func<(int Width, int Height)> getActiveMonitorSize,
        Action onModified,
        Action<LayerItemViewModel>? onDeleteRequested = null,
        Func<bool>? isPositionConstrainedToBounds = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _model.ChannelMode = MaskChannelMode.AlphaChannel;
        _getGlobalDimming = getGlobalDimming ?? throw new ArgumentNullException(nameof(getGlobalDimming));
        _getGlobalFeatherSize = getGlobalFeatherSize ?? throw new ArgumentNullException(nameof(getGlobalFeatherSize));
        _getGlobalFeatherStrength = getGlobalFeatherStrength ?? throw new ArgumentNullException(nameof(getGlobalFeatherStrength));
        _getActiveMonitorSize = getActiveMonitorSize ?? throw new ArgumentNullException(nameof(getActiveMonitorSize));
        _onModified = onModified ?? throw new ArgumentNullException(nameof(onModified));
        _onDeleteRequested = onDeleteRequested;
        _isPositionConstrainedToBounds = isPositionConstrainedToBounds;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MaskRegionLayer Model => _model;
    public Guid Id => _model.Id;

    public RelayCommand ToggleLockCommand => _toggleLockCommand ??= new RelayCommand(() => IsLocked = !IsLocked);
    public RelayCommand DeleteLayerCommand => _deleteLayerCommand ??= new RelayCommand(() => _onDeleteRequested?.Invoke(this), () => IsUnlocked);
    public RelayCommand ToggleSettingsExpandedCommand => _toggleSettingsExpandedCommand ??= new RelayCommand(() => IsSettingsExpanded = !IsSettingsExpanded);

    public RelayCommand ToggleDimmingModeCommand => _toggleDimmingModeCommand ??= new RelayCommand(() => { if (IsUnlocked) OverrideDimming = !OverrideDimming; }, () => IsUnlocked);
    public RelayCommand ToggleFeatherSizeModeCommand => _toggleFeatherSizeModeCommand ??= new RelayCommand(() => { if (IsUnlocked) OverrideFeatherSize = !OverrideFeatherSize; }, () => IsUnlocked);
    public RelayCommand ToggleFeatherStrengthModeCommand => _toggleFeatherStrengthModeCommand ??= new RelayCommand(() => { if (IsUnlocked) OverrideFeatherStrength = !OverrideFeatherStrength; }, () => IsUnlocked);

    public RelayCommand StepOffsetXUpCommand => _stepOffsetXUpCommand ??= new RelayCommand(() => { if (IsUnlocked) OffsetX += 1; }, () => IsUnlocked);
    public RelayCommand StepOffsetXDownCommand => _stepOffsetXDownCommand ??= new RelayCommand(() => { if (IsUnlocked) OffsetX -= 1; }, () => IsUnlocked);
    public RelayCommand StepOffsetYUpCommand => _stepOffsetYUpCommand ??= new RelayCommand(() => { if (IsUnlocked) OffsetY += 1; }, () => IsUnlocked);
    public RelayCommand StepOffsetYDownCommand => _stepOffsetYDownCommand ??= new RelayCommand(() => { if (IsUnlocked) OffsetY -= 1; }, () => IsUnlocked);

    public RelayCommand StepDimmingUpCommand => _stepDimmingUpCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayDimmingPercent += 1; }, () => IsUnlocked);
    public RelayCommand StepDimmingDownCommand => _stepDimmingDownCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayDimmingPercent -= 1; }, () => IsUnlocked);
    public RelayCommand StepFeatherSizeUpCommand => _stepFeatherSizeUpCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayFeatherSizePx += 1; }, () => IsUnlocked);
    public RelayCommand StepFeatherSizeDownCommand => _stepFeatherSizeDownCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayFeatherSizePx -= 1; }, () => IsUnlocked);
    public RelayCommand StepFeatherStrengthUpCommand => _stepFeatherStrengthUpCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayFeatherStrengthPercent += 1; }, () => IsUnlocked);
    public RelayCommand StepFeatherStrengthDownCommand => _stepFeatherStrengthDownCommand ??= new RelayCommand(() => { if (IsUnlocked) DisplayFeatherStrengthPercent -= 1; }, () => IsUnlocked);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public bool IsSettingsExpanded
    {
        get => _isSettingsExpanded;
        set
        {
            if (_isSettingsExpanded == value) return;
            _isSettingsExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSettingsCollapsed));
        }
    }

    public bool IsSettingsCollapsed => !_isSettingsExpanded;

    public string Name
    {
        get => _model.Name;
        set
        {
            if (_model.IsLocked || _model.Name == value) return;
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
            RaiseLockDependentCommands();
            _onModified();
        }
    }

    public bool IsUnlocked => !_model.IsLocked;

    public bool IgnoreHover
    {
        get => _model.IgnoreHover;
        set
        {
            if (_model.IsLocked || _model.IgnoreHover == value) return;
            _model.IgnoreHover = value;
            OnPropertyChanged();
            _onModified();
        }
    }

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
            if (_model.IsLocked) return;
            (int clampedX, _) = ClampMonitorPosition(value, OffsetY);
            if (clampedX == OffsetX)
            {
                OnPropertyChanged();
                return;
            }
            (float sx, _, _) = GetCurrentMonitorScale();
            _model.OffsetX = (int)Math.Round(clampedX / Math.Max(0.0001f, sx));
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
            if (_model.IsLocked) return;
            (_, int clampedY) = ClampMonitorPosition(OffsetX, value);
            if (clampedY == OffsetY)
            {
                OnPropertyChanged();
                return;
            }
            (_, float sy, _) = GetCurrentMonitorScale();
            _model.OffsetY = (int)Math.Round(clampedY / Math.Max(0.0001f, sy));
            OnPropertyChanged();
            OnPropertyChanged(nameof(CoordinatesDisplay));
            _onModified();
        }
    }

    public bool SetOffsetsFromDrag(int targetMonitorX, int targetMonitorY, bool notifyModified = true)
    {
        if (_model.IsLocked) return false;
        (targetMonitorX, targetMonitorY) = ClampMonitorPosition(targetMonitorX, targetMonitorY);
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
            if (notifyModified)
            {
                _onModified();
            }
        }

        return changed;
    }

    private (int X, int Y) ClampMonitorPosition(int x, int y)
    {
        if (_isPositionConstrainedToBounds?.Invoke() != true)
        {
            return (x, y);
        }

        (int monW, int monH) = _getActiveMonitorSize();
        int maxX = Math.Max(0, monW - Math.Max(0, (int)MathF.Round(ScaledImageWidth)));
        int maxY = Math.Max(0, monH - Math.Max(0, (int)MathF.Round(ScaledImageHeight)));
        return (Math.Clamp(x, 0, maxX), Math.Clamp(y, 0, maxY));
    }

    public string CoordinatesDisplay => $"({OffsetX}, {OffsetY})";

    public MaskChannelMode ChannelMode => MaskChannelMode.AlphaChannel;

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

    public int DisplayDimmingPercent
    {
        get => (int)Math.Round(ResolveEffectiveDimming(_getGlobalDimming()) * 100.0);
        set
        {
            if (_model.IsLocked) return;
            int clamped = Math.Clamp(value, 0, 100);
            if (_model.OverrideDimming && clamped == DisplayDimmingPercent)
            {
                return;
            }

            _model.OverrideDimming = true;
            _model.DimmingStrength = clamped / 100.0;
            NotifyDimmingProperties();
            _onModified();
        }
    }

    public string DimmingModeBadgeText => OverrideDimming ? "[⚡ Override]" : "[Global]";
    public string DimmingShortValueText => OverrideDimming ? $"{DisplayDimmingPercent}%" : $"G:{DisplayDimmingPercent}%";

    // --- Hierarchical Gradient Size (Independent Per-Region Override) ---

    public bool OverrideFeatherSize
    {
        get => _model.OverrideFeatherSize;
        set
        {
            if (_model.OverrideFeatherSize == value) return;
            if (value && !_model.OverrideFeatherSize)
            {
                _model.FeatherSizePx = _getGlobalFeatherSize();
            }
            _model.OverrideFeatherSize = value;
            NotifyFeatherSizeProperties();
            _onModified();
        }
    }

    public int DisplayFeatherSizePx
    {
        get => ResolveEffectiveFeatherSize(_getGlobalFeatherSize());
        set
        {
            if (_model.IsLocked) return;
            int clamped = Math.Clamp(value, 0, 200);
            if (_model.OverrideFeatherSize && clamped == DisplayFeatherSizePx)
            {
                return;
            }

            _model.OverrideFeatherSize = true;
            _model.FeatherSizePx = clamped;
            NotifyFeatherSizeProperties();
            _onModified();
        }
    }

    public string FeatherSizeModeBadgeText => OverrideFeatherSize ? "[⚡ Override]" : "[Global]";

    public int ScaledEffectiveFeatherSizePx
    {
        get
        {
            (_, _, float su) = GetCurrentMonitorScale();
            return (int)Math.Round(DisplayFeatherSizePx * su);
        }
    }

    // --- Hierarchical Gradient Strength (Independent Per-Region Override) ---

    public bool OverrideFeatherStrength
    {
        get => _model.OverrideFeatherStrength;
        set
        {
            if (_model.OverrideFeatherStrength == value) return;
            if (value && !_model.OverrideFeatherStrength)
            {
                _model.FeatherStrength = _getGlobalFeatherStrength();
            }
            _model.OverrideFeatherStrength = value;
            NotifyFeatherStrengthProperties();
            _onModified();
        }
    }

    public int DisplayFeatherStrengthPercent
    {
        get => (int)Math.Round(ResolveEffectiveFeatherStrength(_getGlobalFeatherStrength()) * 100.0);
        set
        {
            if (_model.IsLocked) return;
            int clamped = Math.Clamp(value, 0, 100);
            if (_model.OverrideFeatherStrength && clamped == DisplayFeatherStrengthPercent)
            {
                return;
            }

            _model.OverrideFeatherStrength = true;
            _model.FeatherStrength = clamped / 100.0;
            NotifyFeatherStrengthProperties();
            _onModified();
        }
    }

    public string FeatherStrengthModeBadgeText => OverrideFeatherStrength ? "[⚡ Override]" : "[Global]";

    public bool HasAnyFeatherOverride => OverrideFeatherSize || OverrideFeatherStrength;
    public string FeatherShortValueText => $"{ScaledEffectiveFeatherSizePx}px";

    public double ResolveEffectiveDimming(double globalDimming) => _model.ResolveEffectiveDimming(globalDimming);
    public int ResolveEffectiveFeatherSize(int globalSize) => _model.ResolveEffectiveFeatherSize(globalSize);
    public double ResolveEffectiveFeatherStrength(double globalStrength) => _model.ResolveEffectiveFeatherStrength(globalStrength);

    public void RefreshInheritedBindings()
    {
        if (!_model.OverrideDimming)
        {
            NotifyDimmingProperties();
        }
        if (!_model.OverrideFeatherSize)
        {
            NotifyFeatherSizeProperties();
        }
        if (!_model.OverrideFeatherStrength)
        {
            NotifyFeatherStrengthProperties();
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
    }

    private (float ScaleX, float ScaleY, float UniformScale) GetCurrentMonitorScale()
    {
        (int monW, int monH) = _getActiveMonitorSize();
        return _model.ComputeScaleForMonitor(monW, monH);
    }

    private void RaiseLockDependentCommands()
    {
        _deleteLayerCommand?.RaiseCanExecuteChanged();
        _toggleDimmingModeCommand?.RaiseCanExecuteChanged();
        _toggleFeatherSizeModeCommand?.RaiseCanExecuteChanged();
        _toggleFeatherStrengthModeCommand?.RaiseCanExecuteChanged();
        _stepOffsetXUpCommand?.RaiseCanExecuteChanged();
        _stepOffsetXDownCommand?.RaiseCanExecuteChanged();
        _stepOffsetYUpCommand?.RaiseCanExecuteChanged();
        _stepOffsetYDownCommand?.RaiseCanExecuteChanged();
        _stepDimmingUpCommand?.RaiseCanExecuteChanged();
        _stepDimmingDownCommand?.RaiseCanExecuteChanged();
        _stepFeatherSizeUpCommand?.RaiseCanExecuteChanged();
        _stepFeatherSizeDownCommand?.RaiseCanExecuteChanged();
        _stepFeatherStrengthUpCommand?.RaiseCanExecuteChanged();
        _stepFeatherStrengthDownCommand?.RaiseCanExecuteChanged();
    }

    private void NotifyDimmingProperties()
    {
        OnPropertyChanged(nameof(OverrideDimming));
        OnPropertyChanged(nameof(DisplayDimmingPercent));
        OnPropertyChanged(nameof(DimmingModeBadgeText));
        OnPropertyChanged(nameof(DimmingShortValueText));
    }

    private void NotifyFeatherSizeProperties()
    {
        OnPropertyChanged(nameof(OverrideFeatherSize));
        OnPropertyChanged(nameof(HasAnyFeatherOverride));
        OnPropertyChanged(nameof(DisplayFeatherSizePx));
        OnPropertyChanged(nameof(FeatherSizeModeBadgeText));
        OnPropertyChanged(nameof(ScaledEffectiveFeatherSizePx));
        OnPropertyChanged(nameof(FeatherShortValueText));
    }

    private void NotifyFeatherStrengthProperties()
    {
        OnPropertyChanged(nameof(OverrideFeatherStrength));
        OnPropertyChanged(nameof(HasAnyFeatherOverride));
        OnPropertyChanged(nameof(DisplayFeatherStrengthPercent));
        OnPropertyChanged(nameof(FeatherStrengthModeBadgeText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
