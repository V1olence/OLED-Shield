using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace OledShield.UI.Controls;

public partial class LayerCardView : UserControl {
  private bool _isNameEditUndoBatchOpen;

  public LayerCardView() {
    InitializeComponent();
  }

  private void LayerNameTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
    if (!_isNameEditUndoBatchOpen &&
        Window.GetWindow(this)?.DataContext is SettingsViewModel vm) {
      _isNameEditUndoBatchOpen = true;
      vm.BeginUndoBatch();
    }
  }

  private void LayerNameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
    if (_isNameEditUndoBatchOpen) {
      _isNameEditUndoBatchOpen = false;
      if (Window.GetWindow(this)?.DataContext is SettingsViewModel vm) {
        vm.EndUndoBatch();
      }
    }
  }

  private void LayerNameTextBox_KeyDown(object sender, KeyEventArgs e) {
    if (e.Key == Key.Enter && sender is TextBox tb) {
      tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
      Keyboard.ClearFocus();
      e.Handled = true;
    }
  }
}
