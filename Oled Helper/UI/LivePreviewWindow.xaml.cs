using System.Windows;

namespace OledHelper.UI;

/// <summary>
/// Separate toggleable Live Preview window. Completely closed and disposed when hidden or when Bake completes,
/// freeing all downscaled preview thumbnails from RAM and VRAM.
/// </summary>
public partial class LivePreviewWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public LivePreviewWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        PreviewSurface.AttachViewModel(_viewModel);
        _viewModel.PreviewInvalidated += OnPreviewInvalidated;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkWindowChrome.Apply(this);
    }

    public LivePreviewCanvas Canvas => PreviewSurface;

    private void OnPreviewInvalidated(object? sender, EventArgs e)
    {
        PreviewSurface.RefreshPreview();
    }

    private void ClosePreview_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PreviewInvalidated -= OnPreviewInvalidated;
        PreviewSurface.Dispose();
        DataContext = null;
        base.OnClosed(e);
    }
}
