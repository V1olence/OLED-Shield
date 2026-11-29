using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace OledShield.UI.Controls;

public partial class NumericSpinner : UserControl {
  public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
      nameof(Text),
      typeof(string),
      typeof(NumericSpinner),
      new FrameworkPropertyMetadata(
          string.Empty,
          FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
          null,
          null,
          false,
          UpdateSourceTrigger.LostFocus));

  public static readonly DependencyProperty StepUpCommandProperty = DependencyProperty.Register(
      nameof(StepUpCommand),
      typeof(ICommand),
      typeof(NumericSpinner),
      new PropertyMetadata(null));

  public static readonly DependencyProperty StepDownCommandProperty = DependencyProperty.Register(
      nameof(StepDownCommand),
      typeof(ICommand),
      typeof(NumericSpinner),
      new PropertyMetadata(null));

  public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
      nameof(Suffix),
      typeof(string),
      typeof(NumericSpinner),
      new PropertyMetadata(string.Empty));

  public static readonly DependencyProperty IsAccentTextProperty = DependencyProperty.Register(
      nameof(IsAccentText),
      typeof(bool),
      typeof(NumericSpinner),
      new PropertyMetadata(false));

  public static readonly DependencyProperty IsOverrideActiveProperty = DependencyProperty.Register(
      nameof(IsOverrideActive),
      typeof(bool),
      typeof(NumericSpinner),
      new PropertyMetadata(false));

  public static readonly DependencyProperty SpinnerBackgroundProperty = DependencyProperty.Register(
      nameof(SpinnerBackground),
      typeof(Brush),
      typeof(NumericSpinner),
      new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x14))));

  public static readonly DependencyProperty SpinnerHeightProperty = DependencyProperty.Register(
      nameof(SpinnerHeight),
      typeof(double),
      typeof(NumericSpinner),
      new PropertyMetadata(24.0));

  public NumericSpinner() {
    InitializeComponent();
  }

  public string Text {
    get => (string)GetValue(TextProperty);
    set => SetValue(TextProperty, value);
  }

  public ICommand? StepUpCommand {
    get => (ICommand?)GetValue(StepUpCommandProperty);
    set => SetValue(StepUpCommandProperty, value);
  }

  public ICommand? StepDownCommand {
    get => (ICommand?)GetValue(StepDownCommandProperty);
    set => SetValue(StepDownCommandProperty, value);
  }

  public string Suffix {
    get => (string)GetValue(SuffixProperty);
    set => SetValue(SuffixProperty, value);
  }

  public bool IsAccentText {
    get => (bool)GetValue(IsAccentTextProperty);
    set => SetValue(IsAccentTextProperty, value);
  }

  public bool IsOverrideActive {
    get => (bool)GetValue(IsOverrideActiveProperty);
    set => SetValue(IsOverrideActiveProperty, value);
  }

  public Brush SpinnerBackground {
    get => (Brush)GetValue(SpinnerBackgroundProperty);
    set => SetValue(SpinnerBackgroundProperty, value);
  }

  public double SpinnerHeight {
    get => (double)GetValue(SpinnerHeightProperty);
    set => SetValue(SpinnerHeightProperty, value);
  }

  private void ValueTextBox_KeyDown(object sender, KeyEventArgs e) {
    if (e.Key == Key.Enter && sender is TextBox tb) {
      tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
      Keyboard.ClearFocus();
      e.Handled = true;
    }
  }
}
