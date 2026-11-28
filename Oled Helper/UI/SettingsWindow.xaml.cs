using System.Windows;
using System.Windows.Input;
using OledHelper.Models;

namespace OledHelper.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private LivePreviewWindow? _livePreviewWindow;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        _viewModel.RequestLivePreviewToggle += OnRequestLivePreviewToggle;
        _viewModel.RequestCloseLivePreview += OnRequestCloseLivePreview;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkWindowChrome.Apply(this);
    }

    public bool IsLivePreviewWindowOpen => _livePreviewWindow is not null;
    public LivePreviewWindow? ActiveLivePreviewWindow => _livePreviewWindow;

    public void ToggleLivePreviewWindow()
    {
        if (_livePreviewWindow is not null)
        {
            CloseLivePreviewWindow();
            return;
        }

        _livePreviewWindow = new LivePreviewWindow(_viewModel)
        {
            Left = Left + Width + 12,
            Top = Top
        };
        _livePreviewWindow.Closed += (_, _) =>
        {
            _livePreviewWindow = null;
            _viewModel.IsLivePreviewOpen = false;
        };

        _viewModel.IsLivePreviewOpen = true;
        _livePreviewWindow.Show();
    }

    public void CloseLivePreviewWindow()
    {
        if (_livePreviewWindow is null)
        {
            _viewModel.IsLivePreviewOpen = false;
            return;
        }

        LivePreviewWindow toClose = _livePreviewWindow;
        _livePreviewWindow = null;
        _viewModel.IsLivePreviewOpen = false;
        toClose.Close();
    }

    private void OnRequestLivePreviewToggle(object? sender, EventArgs e) => ToggleLivePreviewWindow();

    private void OnRequestCloseLivePreview(object? sender, EventArgs e) => CloseLivePreviewWindow();

    protected override void OnClosed(EventArgs e)
    {
        CloseLivePreviewWindow();
        _viewModel.RequestLivePreviewToggle -= OnRequestLivePreviewToggle;
        _viewModel.RequestCloseLivePreview -= OnRequestCloseLivePreview;
        _viewModel.Detach();
        base.OnClosed(e);
    }

    private void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void SettingsPopupBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsSettingsPopupOpen = false;
    }

    private void SettingsPopupCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void ProfilePopupBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsProfilePopupOpen = false;
    }

    private void ProfilePopupCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_viewModel.IsCapturingHotkey)
        {
            if (_viewModel.IsProfilePopupOpen)
            {
                if (e.Key == Key.Escape)
                {
                    _viewModel.IsProfilePopupOpen = false;
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    _viewModel.ConfirmProfilePopup();
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.Escape && _viewModel.IsSettingsPopupOpen)
            {
                _viewModel.IsSettingsPopupOpen = false;
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _viewModel.CancelHotkeyCapture();
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin)
        {
            return;
        }

        ModifierKeys wpfMods = Keyboard.Modifiers;
        if (wpfMods == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            _viewModel.CommitCapturedHotkey(HotkeyBinding.Empty);
            return;
        }

        HotkeyModifiers mods = HotkeyModifiers.None;
        if (wpfMods.HasFlag(ModifierKeys.Control)) mods |= HotkeyModifiers.Control;
        if (wpfMods.HasFlag(ModifierKeys.Alt)) mods |= HotkeyModifiers.Alt;
        if (wpfMods.HasFlag(ModifierKeys.Shift)) mods |= HotkeyModifiers.Shift;
        if (wpfMods.HasFlag(ModifierKeys.Windows)) mods |= HotkeyModifiers.Win;

        uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0)
        {
            return;
        }

        _viewModel.CommitCapturedHotkey(new HotkeyBinding(mods, virtualKey, key.ToString()));
    }
}
