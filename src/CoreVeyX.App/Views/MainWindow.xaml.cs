using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using CoreVeyX.App.ViewModels;

namespace CoreVeyX.App.Views;

public partial class MainWindow : Window
{
    private static readonly DropShadowEffect CompactOverlayShadow = CreateFrozenOverlayShadow();

    private static DropShadowEffect CreateFrozenOverlayShadow()
    {
        var effect = new DropShadowEffect
        {
            BlurRadius = 22,
            ShadowDepth = 0,
            Opacity = 0.34,
            Color = Colors.Black
        };
        effect.Freeze();
        return effect;
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, _) => UpdateResponsiveAccessPanelLayout();
        Loaded += (_, _) => UpdateResponsiveAccessPanelLayout();
        PreviewKeyDown += OnMainWindowPreviewKeyDown;
        NavigationTreeControl.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnNavigationClick));
        StateChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                if (WindowState == WindowState.Minimized)
                    vm.IsWindowMinimized = true;
                else
                    vm.OnWindowRestored();
            }
        };
    }

    private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ShellViewport.ScrollToLeftEnd();
            NavigationPane.Visibility = Visibility.Visible;
            NavigationSearch.Focus();
            NavigationSearch.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.HasSearchText)
        {
            ClearNavigationSearch(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _compactNavigation && NavigationPane.IsVisible)
        {
            NavigationPane.Visibility = Visibility.Collapsed;
            NavigationToggle.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (e.Key == Key.R && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control))
        {
            if (vm.RefreshNowCommand.CanExecute(null))
                _ = vm.RefreshNowCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.AccessPanel.IsOpen)
        {
            vm.AccessPanel.ContinueInStandardModeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private bool _compactNavigation;

    private void ClearNavigationSearch(object sender, RoutedEventArgs e)
    {
        NavigationSearch.Clear();
        NavigationSearch.Focus();
    }

    private void NavigationSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (e.Key == Key.Down)
        {
            CollectVisibleNavigationButtons(NavigationTreeControl).FirstOrDefault()?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && vm.IsSearching && vm.VisibleNavigation.FirstOrDefault() is { } first)
        {
            if (vm.NavigateCommand.CanExecute(first))
            {
                _ = vm.NavigateCommand.ExecuteAsync(first);
                FinishNavigation();
            }
            e.Handled = true;
        }
    }

    private void OnNavigationClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button { Tag: NavigationNode { IsLeaf: true } })
            FinishNavigation();
    }

    private void FinishNavigation()
    {
        if (_compactNavigation)
            NavigationPane.Visibility = Visibility.Collapsed;
        if (_compactNavigation || NavigationSearch.IsKeyboardFocused)
            ContentScrollViewer.Focus();
    }

    private void RevealSelectedPage()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (NavigationPane.IsVisible && DataContext is MainWindowViewModel { IsSearching: false })
                CollectVisibleNavigationButtons(NavigationTreeControl)
                    .FirstOrDefault(b => b.Tag is NavigationNode { IsSelected: true })?.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void NavigationVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            if (_compactNavigation && DataContext is MainWindowViewModel { AccessPanel.IsOpen: true } vm)
                vm.AccessPanel.ClosePanelCommand.Execute(null);
            RevealSelectedPage();
        }
        UpdateBackdrops();
    }

    private void AccessVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue && _compactNavigation)
            NavigationPane.Visibility = Visibility.Collapsed;
        UpdateBackdrops();
    }

    private void DismissOverlay(object sender, MouseButtonEventArgs e)
    {
        if (sender == NavigationBackdrop)
            NavigationPane.Visibility = Visibility.Collapsed;
        else if (DataContext is MainWindowViewModel vm)
            vm.AccessPanel.ClosePanelCommand.Execute(null);
        e.Handled = true;
    }

    private void UpdateBackdrops()
    {
        if (AccessBackdrop is null || RightAccessPanel is null) return;
        NavigationBackdrop.Visibility = _compactNavigation && NavigationPane.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        AccessBackdrop.Visibility = Grid.GetColumn(RightAccessPanel) == 0 && RightAccessPanel.IsVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleNavigation(object sender, RoutedEventArgs e)
    {
        ShellViewport.ScrollToLeftEnd();
        NavigationPane.Visibility = NavigationPane.IsVisible ? Visibility.Collapsed : Visibility.Visible;
    }

    public void UpdateResponsiveAccessPanelLayout()
    {
        if (RightAccessPanel is null) return;

        // Compact sidebar slightly at narrower DIP widths (e.g. 1366x768 @ 125-150% DPI or 1920x1080 @ 200% DPI)
        if (SidebarColumn is not null)
        {
            bool compact = ActualWidth is > 0 and < 980;
            NavigationPane.Width = compact || ActualWidth >= 1150 ? 264 : 238;
            SidebarColumn.Width = new GridLength(compact ? 0 : NavigationPane.Width);
            Grid.SetColumnSpan(NavigationPane, compact ? 2 : 1);
            NavigationToggle.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            bool changed = _compactNavigation != compact;
            _compactNavigation = compact;
            if (changed) NavigationPane.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

            var stacked = ActualWidth < 660;
            Grid.SetColumnSpan(PageHeading, stacked ? 2 : 1);
            Grid.SetRow(PageActions, stacked ? 1 : 0);
            Grid.SetColumn(PageActions, stacked ? 0 : 1);
            Grid.SetColumnSpan(PageActions, stacked ? 2 : 1);
        }

        // Dock side-by-side on wide displays (>= 1480 DIPs);
        // Use a non-blocking right-aligned drawer on standard & compact screens / high-DPI (< 1480 DIPs)
        bool useCompactOverlay = ActualWidth > 0 && ActualWidth < 1480;
        if (useCompactOverlay)
        {
            Grid.SetColumn(RightAccessPanel, 0);
            RightAccessPanel.HorizontalAlignment = HorizontalAlignment.Right;
            RightAccessPanel.Width = ActualWidth < 1020 ? 316 : (ActualWidth < 1180 ? 336 : 358);
            RightAccessPanel.Effect = CompactOverlayShadow;
        }
        else
        {
            Grid.SetColumn(RightAccessPanel, 1);
            RightAccessPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            RightAccessPanel.Width = 358;
            RightAccessPanel.Effect = null;
        }
        UpdateBackdrops();
    }

    /// <summary>
    /// Accessible keyboard navigation for the collapsible tree sidebar:
    /// Up/Down moves across visible navigation buttons; Right expands a category;
    /// Left collapses an expanded category or jumps from a child item back to its parent category.
    /// </summary>
    private void SidebarScrollViewer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is not Button focusedBtn || focusedBtn.Tag is not NavigationNode node)
            return;

        if (e.Key is Key.Down or Key.Up)
        {
            var visibleButtons = CollectVisibleNavigationButtons(NavigationTreeControl);
            int idx = visibleButtons.IndexOf(focusedBtn);
            if (idx >= 0)
            {
                int next = e.Key == Key.Down
                    ? (idx + 1) % visibleButtons.Count
                    : (idx - 1 + visibleButtons.Count) % visibleButtons.Count;
                visibleButtons[next].Focus();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Right && node.IsCategory && !node.IsExpanded)
        {
            if (DataContext is MainWindowViewModel vm)
                _ = vm.ToggleCategoryCommand.ExecuteAsync(node);
            e.Handled = true;
        }
        else if (e.Key == Key.Left)
        {
            if (node.IsCategory && node.IsExpanded)
            {
                if (DataContext is MainWindowViewModel vm)
                    _ = vm.ToggleCategoryCommand.ExecuteAsync(node);
                e.Handled = true;
            }
            else if (node.Parent is not null)
            {
                var visibleButtons = CollectVisibleNavigationButtons(NavigationTreeControl);
                var parentBtn = visibleButtons.FirstOrDefault(b => ReferenceEquals(b.Tag, node.Parent));
                parentBtn?.Focus();
                e.Handled = true;
            }
        }
    }

    private static List<Button> CollectVisibleNavigationButtons(DependencyObject root)
    {
        var result = new List<Button>();
        void Walk(DependencyObject current)
        {
            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is UIElement ui && ui.Visibility != Visibility.Visible)
                    continue;
                if (child is Button btn && btn.Tag is NavigationNode)
                    result.Add(btn);
                else
                    Walk(child);
            }
        }
        Walk(root);
        return result;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyPropertyChanged oldVm)
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
        if (e.NewValue is INotifyPropertyChanged newVm)
            newVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    // Crisp desktop navigation without decorative slide/fade transition animations
    public bool SuppressAnimations { get; set; } = true;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.VisibleNavigation))
            SidebarScrollViewer.ScrollToTop();

        if (e.PropertyName == nameof(MainWindowViewModel.CurrentModule))
        {
            ContentScrollViewer?.ScrollToTop();
            RevealSelectedPage();
            if (SuppressAnimations)
            {
                SnapEntranceAnimationToEnd();
            }
            else
            {
                AnimateModuleEntrance();
            }
        }
    }

    public void SnapEntranceAnimationToEnd()
    {
        ModuleHost.BeginAnimation(OpacityProperty, null);
        ModuleHost.Opacity = 1.0;
        ModuleHost.RenderTransform = Transform.Identity;
    }

    private void AnimateModuleEntrance()
    {
        var transform = new TranslateTransform(0, 6);
        ModuleHost.RenderTransform = transform;
        ModuleHost.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        ModuleHost.BeginAnimation(OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }
}
