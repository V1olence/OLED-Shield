using System.Windows.Controls;
using System.Windows.Input;

namespace OledShield.UI.Modals;

public partial class ThirdPartyLicensesModal : UserControl {
  public ThirdPartyLicensesModal() {
    InitializeComponent();
  }

  private void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    if (DataContext is SettingsViewModel vm) {
      vm.IsThirdPartyLicensesPopupOpen = false;
    }
  }

  private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    e.Handled = true;
  }
}
