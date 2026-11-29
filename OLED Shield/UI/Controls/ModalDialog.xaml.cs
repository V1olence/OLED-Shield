using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;

namespace OledShield.UI.Controls;

[ContentProperty(nameof(DialogContent))]
public partial class ModalDialog : UserControl {
  public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
      nameof(Title),
      typeof(string),
      typeof(ModalDialog),
      new PropertyMetadata(string.Empty));

  public static readonly DependencyProperty DialogWidthProperty = DependencyProperty.Register(
      nameof(DialogWidth),
      typeof(double),
      typeof(ModalDialog),
      new PropertyMetadata(520.0));

  public static readonly DependencyProperty CloseCommandProperty = DependencyProperty.Register(
      nameof(CloseCommand),
      typeof(ICommand),
      typeof(ModalDialog),
      new PropertyMetadata(null));

  public static readonly DependencyProperty DialogContentProperty = DependencyProperty.Register(
      nameof(DialogContent),
      typeof(object),
      typeof(ModalDialog),
      new PropertyMetadata(null));

  public ModalDialog() {
    InitializeComponent();
  }

  public string Title {
    get => (string)GetValue(TitleProperty);
    set => SetValue(TitleProperty, value);
  }

  public double DialogWidth {
    get => (double)GetValue(DialogWidthProperty);
    set => SetValue(DialogWidthProperty, value);
  }

  public ICommand? CloseCommand {
    get => (ICommand?)GetValue(CloseCommandProperty);
    set => SetValue(CloseCommandProperty, value);
  }

  public object? DialogContent {
    get => GetValue(DialogContentProperty);
    set => SetValue(DialogContentProperty, value);
  }

  private void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    if (CloseCommand is { } cmd && cmd.CanExecute(null)) {
      cmd.Execute(null);
    }
  }

  private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
    e.Handled = true;
  }
}
