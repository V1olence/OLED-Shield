using System.Windows;
using System.Windows.Input;
using OledHelper.Models;

namespace OledHelper.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Detach();
        base.OnClosed(e);
    }

    private void CloseToTray_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_viewModel.IsCapturingHotkey)
        {
            return;
        }

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _viewModel.CancelHotkeyCapture();
            return;
        }

        // Wait until a non-modifier trigger key is pressed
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
