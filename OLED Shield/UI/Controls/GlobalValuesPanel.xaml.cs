using System.Windows.Controls;
using System.Windows.Input;

namespace OledShield.UI.Controls;

public partial class GlobalValuesPanel : UserControl {
  public GlobalValuesPanel() {
    InitializeComponent();
  }

  private void NumericTextBox_KeyDown(object sender, KeyEventArgs e) {
    LivePreviewWindow.CommitNumericTextBoxOnEnter(sender, e);
  }
}
