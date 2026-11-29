using System.Windows.Controls;

namespace OledShield.UI.Controls;

public partial class HotkeysHelpButton : UserControl {
  public HotkeysHelpButton() {
    InitializeComponent();
  }

  public void ClosePopup() {
    HotkeysHelpToggle.IsChecked = false;
  }
}
