using System.Windows;

namespace OledHelper.UI;

/// <summary>
/// Separate toggleable Live Preview window. Completely closed and disposed when hidden or when Bake completes,
/// freeing all downscaled preview thumbnails from RAM and VRAM.
/// </summary>
public partial class LivePreviewWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private bool _suppressScrollSync;

    public LivePreviewWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        PreviewSurface.AttachViewModel(_viewModel);
        PreviewSurface.ViewportChanged += OnPreviewViewportChanged;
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
        SyncScrollBars();
    }

    private void OnPreviewViewportChanged(object? sender, EventArgs e)
    {
        SyncScrollBars();
    }

    private void SyncScrollBars()
    {
        LivePreviewCanvas.PreviewScrollState state = PreviewSurface.GetScrollState();
        _suppressScrollSync = true;
        try
        {
            if (!state.IsZoomed)
            {
                VerticalPreviewScroll.Visibility = Visibility.Collapsed;
                HorizontalPreviewScroll.Visibility = Visibility.Collapsed;
                ScrollCornerSpacer.Visibility = Visibility.Collapsed;
                return;
            }

            VerticalPreviewScroll.Visibility = Visibility.Visible;
            HorizontalPreviewScroll.Visibility = Visibility.Visible;
            ScrollCornerSpacer.Visibility = Visibility.Visible;

            VerticalPreviewScroll.Minimum = 0;
            VerticalPreviewScroll.Maximum = state.MaxScrollY;
            VerticalPreviewScroll.ViewportSize = state.ViewportHeight;
            VerticalPreviewScroll.SmallChange = Math.Max(20, state.ViewportHeight * 0.10);
            VerticalPreviewScroll.LargeChange = Math.Max(40, state.ViewportHeight * 0.50);
            VerticalPreviewScroll.Value = state.ScrollOffsetY;
            VerticalPreviewScroll.IsEnabled = state.MaxScrollY > 0.5;

            HorizontalPreviewScroll.Minimum = 0;
            HorizontalPreviewScroll.Maximum = state.MaxScrollX;
            HorizontalPreviewScroll.ViewportSize = state.ViewportWidth;
            HorizontalPreviewScroll.SmallChange = Math.Max(20, state.ViewportWidth * 0.10);
            HorizontalPreviewScroll.LargeChange = Math.Max(40, state.ViewportWidth * 0.50);
            HorizontalPreviewScroll.Value = state.ScrollOffsetX;
            HorizontalPreviewScroll.IsEnabled = state.MaxScrollX > 0.5;
        }
        finally
        {
            _suppressScrollSync = false;
        }
    }

    private void VerticalPreviewScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollSync) return;
        PreviewSurface.SetScrollOffset(scrollOffsetX: null, scrollOffsetY: e.NewValue);
    }

    private void HorizontalPreviewScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollSync) return;
        PreviewSurface.SetScrollOffset(scrollOffsetX: e.NewValue, scrollOffsetY: null);
    }

    private void ClosePreview_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        PreviewSurface.ViewportChanged -= OnPreviewViewportChanged;
        _viewModel.PreviewInvalidated -= OnPreviewInvalidated;
        PreviewSurface.Dispose();
        DataContext = null;
        base.OnClosed(e);
    }
}
