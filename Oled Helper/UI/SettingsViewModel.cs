using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using OledHelper.Abstractions;
using OledHelper.Infrastructure;
using OledHelper.Models;
using OledHelper.Rendering;

namespace OledHelper.UI;

public sealed record OptionItem<T>(T Value, string Label, string Description);

public sealed record MonitorChoice(string DeviceName, string Label, MonitorDescriptor? Descriptor);

/// <summary>
/// Presentation model for the Phase 1 Settings window, decoupled from the native overlay window.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly OverlayEngine _engine;
    private readonly IDisplayMonitorService _monitorService;
    private readonly IConfigStore _configStore;

    private string _maskFilePath = string.Empty;
    private MonitorChoice? _selectedMonitor;
    private int _masterDimmingPercent = 65;
    private OptionItem<MaskChannelMode> _selectedChannelMode;
    private OptionItem<MaskScaleMode> _selectedScaleMode;
    private bool _isOverlayEnabled = true;
    private bool _watchMaskFileChanges = true;
    private HotkeyBinding _toggleHotkey = HotkeyBinding.DefaultToggle;
    private bool _isCapturingHotkey;
    private string? _feedbackMessage;
    private bool _isFeedbackError;

    public SettingsViewModel(
        OverlayEngine engine,
        IDisplayMonitorService monitorService,
        IConfigStore configStore)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));

        ChannelModes =
        [
            new(MaskChannelMode.Auto, "Auto (Alpha or Luminance)", "Uses PNG alpha if transparency exists; otherwise treats white as dimmed and black as untouched."),
            new(MaskChannelMode.AlphaChannel, "Alpha Channel Only", "Strictly uses the PNG alpha channel (A=0 untouched, A=255 full dim)."),
            new(MaskChannelMode.LuminanceWhiteDims, "Luminance (White = Dim)", "Grayscale matte where white regions dim the screen and black stays untouched."),
            new(MaskChannelMode.LuminanceBlackDims, "Luminance (Black = Dim / Inverted)", "Inverted grayscale matte where dark regions dim the screen and white stays untouched.")
        ];

        ScaleModes =
        [
            new(MaskScaleMode.Stretch, "Stretch to Monitor Physical Bounds", "Maps mask edges directly onto the monitor's physical pixel dimensions."),
            new(MaskScaleMode.FitUniform, "Fit Uniform (Aspect Ratio)", "Scales uniformly inside the monitor without aspect distortion."),
            new(MaskScaleMode.CenterUnscaled, "Center 1:1 Physical Pixels", "Draws 1:1 unscaled pixels centered on the target monitor.")
        ];

        _selectedChannelMode = ChannelModes[0];
        _selectedScaleMode = ScaleModes[0];

        BrowseMaskCommand = new RelayCommand(BrowseMaskFile);
        GenerateSampleMaskCommand = new RelayCommand(GenerateSampleMask);
        ReloadMaskCommand = new RelayCommand(ReloadMaskNow);
        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        BeginCaptureHotkeyCommand = new RelayCommand(() => IsCapturingHotkey = !IsCapturingHotkey);
        ClearHotkeyCommand = new RelayCommand(() =>
        {
            IsCapturingHotkey = false;
            ToggleHotkey = HotkeyBinding.Empty;
        });
        ResetDefaultHotkeyCommand = new RelayCommand(() =>
        {
            IsCapturingHotkey = false;
            ToggleHotkey = HotkeyBinding.DefaultToggle;
        });
        ApplyAndSaveCommand = new RelayCommand(ApplyAndSave);
        ToggleOverlayNowCommand = new RelayCommand(() => _engine.ToggleOverlay());

        _engine.StateChanged += OnEngineStateChanged;
        LoadFromEngine();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<MonitorChoice> AvailableMonitors { get; } = [];
    public IReadOnlyList<OptionItem<MaskChannelMode>> ChannelModes { get; }
    public IReadOnlyList<OptionItem<MaskScaleMode>> ScaleModes { get; }

    public RelayCommand BrowseMaskCommand { get; }
    public RelayCommand GenerateSampleMaskCommand { get; }
    public RelayCommand ReloadMaskCommand { get; }
    public RelayCommand RefreshMonitorsCommand { get; }
    public RelayCommand BeginCaptureHotkeyCommand { get; }
    public RelayCommand ClearHotkeyCommand { get; }
    public RelayCommand ResetDefaultHotkeyCommand { get; }
    public RelayCommand ApplyAndSaveCommand { get; }
    public RelayCommand ToggleOverlayNowCommand { get; }

    public string MaskFilePath
    {
        get => _maskFilePath;
        set => SetField(ref _maskFilePath, value);
    }

    public MonitorChoice? SelectedMonitor
    {
        get => _selectedMonitor;
        set => SetField(ref _selectedMonitor, value);
    }

    public int MasterDimmingPercent
    {
        get => _masterDimmingPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (SetField(ref _masterDimmingPercent, clamped))
            {
                // Live hardware preview on DirectComposition overlay without disk I/O
                _engine.PreviewMasterDimmingStrength(clamped / 100.0);
                OnPropertyChanged(nameof(MasterDimmingDisplay));
            }
        }
    }

    public string MasterDimmingDisplay => $"{MasterDimmingPercent}%";

    public OptionItem<MaskChannelMode> SelectedChannelMode
    {
        get => _selectedChannelMode;
        set
        {
            if (SetField(ref _selectedChannelMode, value))
            {
                OnPropertyChanged(nameof(SelectedChannelDescription));
            }
        }
    }

    public string SelectedChannelDescription => _selectedChannelMode.Description;

    public OptionItem<MaskScaleMode> SelectedScaleMode
    {
        get => _selectedScaleMode;
        set => SetField(ref _selectedScaleMode, value);
    }

    public bool IsOverlayEnabled
    {
        get => _isOverlayEnabled;
        set => SetField(ref _isOverlayEnabled, value);
    }

    public bool WatchMaskFileChanges
    {
        get => _watchMaskFileChanges;
        set => SetField(ref _watchMaskFileChanges, value);
    }

    public HotkeyBinding ToggleHotkey
    {
        get => _toggleHotkey;
        set
        {
            if (SetField(ref _toggleHotkey, value))
            {
                OnPropertyChanged(nameof(HotkeyBoxDisplay));
            }
        }
    }

    public bool IsCapturingHotkey
    {
        get => _isCapturingHotkey;
        set
        {
            if (SetField(ref _isCapturingHotkey, value))
            {
                OnPropertyChanged(nameof(HotkeyBoxDisplay));
                OnPropertyChanged(nameof(CaptureButtonLabel));
            }
        }
    }

    public string HotkeyBoxDisplay => IsCapturingHotkey
        ? "Press shortcut (e.g. Ctrl + Alt + D), or Esc to cancel..."
        : ToggleHotkey.ToDisplayString();

    public string CaptureButtonLabel => IsCapturingHotkey ? "Cancel" : "Record Hotkey";

    public string EngineStatusText => _engine.StatusSummary;

    public string PipelineDiagnosticsText
    {
        get
        {
            MonitorDescriptor mon = _engine.ActiveMonitor;
            string colorSpace = _engine.IsHdrColorSpaceActive
                ? "DXGI_FORMAT_R16G16B16A16_FLOAT • scRGB Linear (HDR & SDR Safe)"
                : "DXGI_FORMAT_R16G16B16A16_FLOAT • Premultiplied Linear";

            string maskInfo = _engine.CurrentMask is { } m
                ? $"Loaded Mask: {m.Width}×{m.Height} ({m.ResolvedChannelMode})"
                : "Loaded Mask: None";

            return $"Target Surface: {mon.Width}×{mon.Height} px @ ({mon.Left}, {mon.Top}) • {colorSpace} • {maskInfo}";
        }
    }

    public string ConfigPathText => $"Config: {_configStore.ConfigFilePath}";

    public string? FeedbackMessage
    {
        get => _feedbackMessage;
        private set
        {
            if (SetField(ref _feedbackMessage, value))
            {
                OnPropertyChanged(nameof(HasFeedback));
            }
        }
    }

    public bool IsFeedbackError
    {
        get => _isFeedbackError;
        private set => SetField(ref _isFeedbackError, value);
    }

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public void LoadFromEngine()
    {
        DimmingProfile profile = _engine.ActiveProfile;
        RefreshMonitorsCore(profile.TargetMonitorDeviceName);

        MaskFilePath = profile.MaskFilePath;
        _masterDimmingPercent = (int)Math.Round(profile.MasterDimmingStrength * 100.0);
        OnPropertyChanged(nameof(MasterDimmingPercent));
        OnPropertyChanged(nameof(MasterDimmingDisplay));

        SelectedChannelMode = ChannelModes.FirstOrDefault(c => c.Value == profile.ChannelMode) ?? ChannelModes[0];
        SelectedScaleMode = ScaleModes.FirstOrDefault(s => s.Value == profile.ScaleMode) ?? ScaleModes[0];

        IsOverlayEnabled = _engine.IsOverlayEnabled;
        WatchMaskFileChanges = _engine.Config.WatchMaskFileChanges;
        ToggleHotkey = _engine.Config.ToggleOverlayHotkey;

        RefreshStatusFromEngine();
    }

    public void CommitCapturedHotkey(HotkeyBinding binding)
    {
        IsCapturingHotkey = false;
        ToggleHotkey = binding;
    }

    public void CancelHotkeyCapture() => IsCapturingHotkey = false;

    public void ApplyAndSave()
    {
        IsCapturingHotkey = false;

        DimmingProfile updated = _engine.ActiveProfile.Clone();
        updated.MaskFilePath = MaskFilePath.Trim();
        updated.TargetMonitorDeviceName = SelectedMonitor?.DeviceName ?? string.Empty;
        updated.MasterDimmingStrength = MasterDimmingPercent / 100.0;
        updated.ChannelMode = SelectedChannelMode.Value;
        updated.ScaleMode = SelectedScaleMode.Value;

        _engine.ApplySettings(
            updated,
            ToggleHotkey,
            WatchMaskFileChanges,
            IsOverlayEnabled);

        if (_engine.LastMaskError is not null)
        {
            SetFeedback(_engine.LastMaskError, isError: true);
        }
        else if (_engine.LastHotkeyWarning is not null)
        {
            SetFeedback($"Settings saved, with warning: {_engine.LastHotkeyWarning}", isError: true);
        }
        else
        {
            SetFeedback("Settings applied and saved to config.json.", isError: false);
        }

        RefreshStatusFromEngine();
    }

    private void BrowseMaskFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select OLED Dimming Mask Image",
            Filter = "Mask Images (*.png;*.bmp;*.tif;*.tiff;*.jpg;*.jpeg)|*.png;*.bmp;*.tif;*.tiff;*.jpg;*.jpeg|PNG Files (*.png)|*.png|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(MaskFilePath))
        {
            string? existingDir = Path.GetDirectoryName(MaskFilePath);
            if (!string.IsNullOrEmpty(existingDir) && Directory.Exists(existingDir))
            {
                dialog.InitialDirectory = existingDir;
            }
        }
        else if (Directory.Exists(_configStore.DefaultMasksDirectory))
        {
            dialog.InitialDirectory = _configStore.DefaultMasksDirectory;
        }

        if (dialog.ShowDialog() == true)
        {
            MaskFilePath = dialog.FileName;
            ApplyAndSave();
        }
    }

    private void GenerateSampleMask()
    {
        MonitorDescriptor targetMon = SelectedMonitor?.Descriptor
            ?? _monitorService.ResolveTargetMonitor(SelectedMonitor?.DeviceName);

        var saveDialog = new SaveFileDialog
        {
            Title = "Generate Sample OLED Taskbar & HUD Mask",
            Filter = "PNG Mask Image (*.png)|*.png",
            InitialDirectory = _configStore.DefaultMasksDirectory,
            FileName = $"oled_sample_mask_{targetMon.Width}x{targetMon.Height}.png"
        };

        if (saveDialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            SampleMaskGenerator.GenerateHudAndTaskbarMaskPng(saveDialog.FileName, targetMon.Width, targetMon.Height);
            MaskFilePath = saveDialog.FileName;
            IsOverlayEnabled = true;
            ApplyAndSave();
            SetFeedback($"Generated {targetMon.Width}×{targetMon.Height} feathered HUD/taskbar mask and activated overlay.", isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback($"Failed to generate sample mask: {ex.Message}", isError: true);
        }
    }

    private void ReloadMaskNow()
    {
        bool ok = _engine.ReloadMask();
        if (ok)
        {
            SetFeedback("Mask reloaded onto GPU composition surface.", isError: false);
        }
        else
        {
            SetFeedback(_engine.LastMaskError ?? "Failed to reload mask.", isError: true);
        }

        RefreshStatusFromEngine();
    }

    private void RefreshMonitors()
    {
        string currentDevice = SelectedMonitor?.DeviceName ?? _engine.ActiveProfile.TargetMonitorDeviceName;
        RefreshMonitorsCore(currentDevice);
        SetFeedback("Monitor list refreshed.", isError: false);
    }

    private void RefreshMonitorsCore(string? preferredDeviceName)
    {
        IReadOnlyList<MonitorDescriptor> monitors = _monitorService.GetMonitors();
        MonitorDescriptor? primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();

        AvailableMonitors.Clear();
        string autoLabel = primary is not null
            ? $"Primary Monitor (Auto — {primary.FriendlyName} {primary.Width}×{primary.Height})"
            : "Primary Monitor (Auto)";

        AvailableMonitors.Add(new MonitorChoice(string.Empty, autoLabel, primary));

        foreach (MonitorDescriptor mon in monitors)
        {
            AvailableMonitors.Add(new MonitorChoice(mon.DeviceName, mon.DisplayLabel, mon));
        }

        SelectedMonitor = AvailableMonitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, preferredDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            ?? AvailableMonitors[0];
    }

    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        _isOverlayEnabled = _engine.IsOverlayEnabled;
        OnPropertyChanged(nameof(IsOverlayEnabled));
        RefreshStatusFromEngine();
    }

    private void RefreshStatusFromEngine()
    {
        OnPropertyChanged(nameof(EngineStatusText));
        OnPropertyChanged(nameof(PipelineDiagnosticsText));
    }

    private void SetFeedback(string message, bool isError)
    {
        IsFeedbackError = isError;
        FeedbackMessage = message;
    }

    public void Detach()
    {
        _engine.StateChanged -= OnEngineStateChanged;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
