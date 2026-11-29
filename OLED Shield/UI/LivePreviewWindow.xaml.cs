using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace OledShield.UI;

/// <summary>
/// Dedicated Overlay Editor &amp; Live Layer Preview window.
/// Hosts Global Settings, draggable/collapsible per-layer cards, background controls, Save/Bake,
/// and the event-driven <see cref="LivePreviewCanvas"/>. Completely disposed upon close or Save,
/// freeing all downscaled preview thumbnails and GPU editing buffers from RAM and VRAM.
/// </summary>
public partial class LivePreviewWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private bool _suppressScrollSync;

    private LayerItemViewModel? _reorderCandidateLayer;
    private Point _reorderStartPoint;
    private bool _isReorderingLayer;
    private bool _isSliderUndoBatchOpen;
    private bool _isNameEditUndoBatchOpen;

    public LivePreviewWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnAnyThumbDragStarted));
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnAnyThumbDragCompleted));

        PreviewSurface.AttachViewModel(_viewModel);
        PreviewSurface.ViewportChanged += OnPreviewViewportChanged;
        _viewModel.PreviewInvalidated += OnPreviewInvalidated;

        Loaded += (_, _) => UpdateMinimumWindowSize();
        RootGrid.LayoutUpdated += (_, _) => UpdateMinimumWindowSize();
    }

    private void UpdateMinimumWindowSize()
    {
        if (!IsLoaded || WindowState != WindowState.Normal || RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0)
        {
            return;
        }

        double targetScrollMinHeight;
        if (LayersItemsControl.Items.Count > 0)
        {
            double collapsedCardHeight = 52.0;
            if (LayersItemsControl.ItemContainerGenerator.ContainerFromIndex(0) is DependencyObject firstContainer &&
                VisualTreeHelper.GetChildrenCount(firstContainer) > 0 &&
                VisualTreeHelper.GetChild(firstContainer, 0) is Border cardBorder &&
                cardBorder.Child is StackPanel cardStack &&
                cardStack.Children.Count > 0 &&
                cardStack.Children[0] is FrameworkElement headerGrid &&
                headerGrid.DesiredSize.Height > 0)
            {
                collapsedCardHeight = headerGrid.DesiredSize.Height
                                      + cardBorder.Padding.Top + cardBorder.Padding.Bottom
                                      + cardBorder.BorderThickness.Top + cardBorder.BorderThickness.Bottom
                                      + cardBorder.Margin.Top + cardBorder.Margin.Bottom;
            }

            targetScrollMinHeight = Math.Ceiling(collapsedCardHeight);
        }
        else
        {
            targetScrollMinHeight = NoEditLayersPlaceholder.DesiredSize.Height > 0
                ? Math.Ceiling(NoEditLayersPlaceholder.DesiredSize.Height)
                : 82.0;
        }

        if (Math.Abs(LayersScrollViewer.MinHeight - targetScrollMinHeight) >= 0.5)
        {
            LayersScrollViewer.MinHeight = targetScrollMinHeight;
        }

        double extraLayersHeight = Math.Max(0, LayersScrollViewer.DesiredSize.Height - targetScrollMinHeight);
        double sidebarMinHeight = Math.Max(0, LeftSidebarGrid.DesiredSize.Height - extraLayersHeight)
                                  + WorkspaceGrid.Margin.Top + WorkspaceGrid.Margin.Bottom;

        double popupMinHeight = PreviewSettingsPopupOverlay.Visibility == Visibility.Visible
            ? PreviewSettingsPopupOverlay.DesiredSize.Height
            : 0;

        double requiredClientMinHeight = Math.Max(sidebarMinHeight, popupMinHeight);
        double nonClientHeight = Math.Max(0, ActualHeight - RootGrid.ActualHeight);
        double requiredMinHeight = Math.Ceiling(requiredClientMinHeight + nonClientHeight);

        if (Math.Abs(MinHeight - requiredMinHeight) >= 1.0)
        {
            MinHeight = requiredMinHeight;
        }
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
        if (!PreviewSurface.IsDraggingLayer)
        {
            SyncScrollBars();
        }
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

    private void PreviewSettingsPopupBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsPreviewSettingsPopupOpen = false;
    }

    private void PreviewSettingsPopupCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsPreviewSettingsPopupOpen)
        {
            _viewModel.IsPreviewSettingsPopupOpen = false;
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.FocusedElement is not TextBoxBase)
        {
            if (e.Key == Key.Z)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    if (_viewModel.CanRedoEdit) _viewModel.RedoEdit();
                }
                else
                {
                    if (_viewModel.CanUndoEdit) _viewModel.UndoEdit();
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Y)
            {
                if (_viewModel.CanRedoEdit) _viewModel.RedoEdit();
                e.Handled = true;
                return;
            }
        }
    }

    private void OnAnyThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (!_isSliderUndoBatchOpen && IsInsideSlider(e.OriginalSource as DependencyObject))
        {
            _isSliderUndoBatchOpen = true;
            _viewModel.BeginUndoBatch();
        }
    }

    private void OnAnyThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_isSliderUndoBatchOpen)
        {
            _isSliderUndoBatchOpen = false;
            _viewModel.EndUndoBatch();
        }
    }

    private void LayerNameTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_isNameEditUndoBatchOpen)
        {
            _isNameEditUndoBatchOpen = true;
            _viewModel.BeginUndoBatch();
        }
    }

    private void LayerNameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isNameEditUndoBatchOpen)
        {
            _isNameEditUndoBatchOpen = false;
            _viewModel.EndUndoBatch();
        }
    }

    private static bool IsInsideSlider(DependencyObject? source)
    {
        DependencyObject? curr = source;
        while (curr is not null)
        {
            if (curr is Slider) return true;
            curr = curr is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(curr)
                : LogicalTreeHelper.GetParent(curr);
        }
        return false;
    }

    private void NumericTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    // --- Layer Card Selection & Drag-to-Reorder ---

    private void LayerCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LayerItemViewModel layer } &&
            !ReferenceEquals(_viewModel.SelectedEditLayer, layer))
        {
            _viewModel.SelectedEditLayer = layer;
        }
    }

    private void LayerCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LayerItemViewModel layer } cardRoot)
        {
            return;
        }

        if (layer.IsLocked || IsInteractiveDescendant(e.OriginalSource as DependencyObject, cardRoot))
        {
            return;
        }

        _reorderCandidateLayer = layer;
        _reorderStartPoint = e.GetPosition(LayersScrollViewer);
        _isReorderingLayer = false;
    }

    private void LayersScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_reorderCandidateLayer is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed || _reorderCandidateLayer.IsLocked)
        {
            EndLayerReorder();
            return;
        }

        Point pos = e.GetPosition(LayersScrollViewer);
        if (!_isReorderingLayer)
        {
            if (Math.Abs(pos.Y - _reorderStartPoint.Y) < Math.Max(4.0, SystemParameters.MinimumVerticalDragDistance))
            {
                return;
            }

            _isReorderingLayer = true;
            _viewModel.BeginUndoBatch();
            LayersScrollViewer.CaptureMouse();
            Mouse.OverrideCursor = Cursors.SizeNS;
        }

        // Auto-scroll near top or bottom edges of the layers list
        const double edgeZone = 26.0;
        if (pos.Y < edgeZone && LayersScrollViewer.VerticalOffset > 0)
        {
            LayersScrollViewer.ScrollToVerticalOffset(Math.Max(0, LayersScrollViewer.VerticalOffset - 8));
        }
        else if (pos.Y > LayersScrollViewer.ActualHeight - edgeZone &&
                 LayersScrollViewer.VerticalOffset < LayersScrollViewer.ScrollableHeight)
        {
            LayersScrollViewer.ScrollToVerticalOffset(
                Math.Min(LayersScrollViewer.ScrollableHeight, LayersScrollViewer.VerticalOffset + 8));
        }

        int currentIdx = _viewModel.EditLayers.IndexOf(_reorderCandidateLayer);
        if (currentIdx < 0)
        {
            EndLayerReorder();
            return;
        }

        if (currentIdx > 0 &&
            LayersItemsControl.ItemContainerGenerator.ContainerFromIndex(currentIdx - 1) is FrameworkElement prevContainer)
        {
            Point relPrev = e.GetPosition(prevContainer);
            if (relPrev.Y < prevContainer.ActualHeight * 0.5)
            {
                _viewModel.MoveEditLayer(currentIdx, currentIdx - 1);
                LayersItemsControl.UpdateLayout();
                e.Handled = true;
                return;
            }
        }

        if (currentIdx < _viewModel.EditLayers.Count - 1 &&
            LayersItemsControl.ItemContainerGenerator.ContainerFromIndex(currentIdx + 1) is FrameworkElement nextContainer)
        {
            Point relNext = e.GetPosition(nextContainer);
            if (relNext.Y > nextContainer.ActualHeight * 0.5)
            {
                _viewModel.MoveEditLayer(currentIdx, currentIdx + 1);
                LayersItemsControl.UpdateLayout();
                e.Handled = true;
            }
        }
    }

    private void LayersScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_reorderCandidateLayer is not null)
        {
            bool wasReordering = _isReorderingLayer;
            EndLayerReorder();
            if (wasReordering)
            {
                e.Handled = true;
            }
        }
    }

    private void LayersScrollViewer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndLayerReorder();
    }

    private void EndLayerReorder()
    {
        _reorderCandidateLayer = null;
        if (_isReorderingLayer)
        {
            _isReorderingLayer = false;
            Mouse.OverrideCursor = null;
            if (LayersScrollViewer.IsMouseCaptured)
            {
                LayersScrollViewer.ReleaseMouseCapture();
            }
            _viewModel.EndUndoBatch();
        }
    }

    private static bool IsInteractiveDescendant(DependencyObject? source, DependencyObject stopAt)
    {
        DependencyObject? curr = source;
        while (curr is not null && !ReferenceEquals(curr, stopAt))
        {
            if (curr is ButtonBase or TextBoxBase or Slider or Thumb or ScrollBar)
            {
                return true;
            }

            curr = curr is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(curr)
                : LogicalTreeHelper.GetParent(curr);
        }

        return false;
    }

    protected override void OnClosed(EventArgs e)
    {
        EndLayerReorder();
        RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnAnyThumbDragStarted));
        RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnAnyThumbDragCompleted));
        PreviewSurface.ViewportChanged -= OnPreviewViewportChanged;
        _viewModel.PreviewInvalidated -= OnPreviewInvalidated;
        LayersItemsControl.ItemsSource = null;
        HotkeysHelpToggle.IsChecked = false;
        PreviewSurface.Dispose();

        // If closed via window X without clicking Save, discard unsaved Edit Mode buffers and restore baked overlay.
        if (_viewModel.IsEditMode)
        {
            _viewModel.CancelEditMode();
        }

        DataContext = null;
        Content = null;
        base.OnClosed(e);
    }
}
