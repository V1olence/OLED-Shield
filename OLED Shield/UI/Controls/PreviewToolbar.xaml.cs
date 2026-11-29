using System.Windows.Controls;

namespace OledShield.UI.Controls;

public partial class PreviewToolbar : UserControl {
  public PreviewToolbar() {
    InitializeComponent();
  }

  public void CloseHotkeysPopup() {
    HotkeysHelpButtonControl.ClosePopup();
  }
}
