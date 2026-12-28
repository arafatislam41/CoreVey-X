using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CoreVeyX.App.Controls;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Services;
using CoreVeyX.Core.Diagnostics;
using CoreVeyX.App.ViewModels;
using CoreVeyX.App.Views;
using CoreVeyX.Core.Models;
using Xunit;

namespace CoreVeyX.Tests;

// These tests pump the shared WPF dispatcher while swapping application-wide
// resources. A concurrent test could otherwise replace the language mid-layout.
[CollectionDefinition("WPF language and theme", DisableParallelization = true)]
public sealed class WpfLanguageAndThemeCollection { }

[Collection("WPF language and theme")]
public class CleanInterfaceTests
{
    [Theory]
    [InlineData("bn", "  gPu ", "gpu")]
    [InlineData("en", "গ্রাফিক্স", "gpu")]
    [InlineData("bn", "temperature", "thermal")]
    [InlineData("en", "র‍্যাম", "ram")]
    [InlineData("en", "স্টোরেজ SMART", "hdd")]
    [InlineData("bn", "CPU benchmark", "cpu-bench")]
    public void SearchIsBilingualAndDoesNotChangeTheTree(string language, string query, string expected)
    {
        var h = V113AuditAndUiTests.CreateTestHarness();
        using var vm = h.MainVm;
        h.Localization.ApplyLanguage(language);
        var original = vm.NavigationTree.Select(n => n.IsExpanded).ToArray();
        var saved = h.Settings.Current.ExpandedNavigationGroups.ToArray();
        vm.NavigationQuery = query;
        Assert.Equal(expected, vm.VisibleNavigation.First().Key);
        Assert.All(vm.VisibleNavigation, item => Assert.True(item.IsLeaf));
        Assert.Same(h.DashboardVm, vm.CurrentModule);
        vm.NavigationQuery = "zz-NoSuchPage";
        Assert.True(vm.NoNavigationResults);
        vm.NavigationQuery = " ";
        Assert.Same(vm.NavigationTree, vm.VisibleNavigation);
        Assert.False(vm.NoNavigationResults);
        Assert.Equal(original, vm.NavigationTree.Select(n => n.IsExpanded));
        Assert.Equal(saved, h.Settings.Current.ExpandedNavigationGroups);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("bn")]
    public void ModuleKeysAndCommonStorageAliasesWorkInEitherLanguage(string code)
    {
        var h = V113AuditAndUiTests.CreateTestHarness();
        using var vm = h.MainVm;
        h.Localization.ApplyLanguage(code);
        NavigationNode[] pages = [.. vm.AllLeafPages,
            new("driver-manager", "Nav.DriverManager", "", h.Localization, h.DashboardVm),
            new("storage-history", "Nav.StorageHistory", "", h.Localization, h.DashboardVm)];
        foreach (var key in new[] { "cpu-bench", "driver-manager", "storage-history" })
            Assert.Equal(key, MainWindowViewModel.FindPages(pages, key).First().Key);
        Assert.Equal("hdd", MainWindowViewModel.FindPages(pages, "harddisk").First().Key);
        foreach (var (text, target) in new[] { ("SMART,", "hdd"), ("GPU:", "gpu"), ("driver/manager", "driver-manager"),
                     ("cpu_bench", "cpu-bench"), ("ড্রাইভার।", "driver-manager"), ("র‍্যাম!", "ram") })
            Assert.Equal(target, MainWindowViewModel.FindPages(pages, text).First().Key);
        Assert.Empty(MainWindowViewModel.FindPages(pages, "/,."));
        var matches = MainWindowViewModel.FindPages(pages, "disk health");
        Assert.Contains(matches, node => node.Key == "ssd");
        Assert.Contains(matches, node => node.Key == "hdd");
    }

    private sealed class FakeIncidents : ICrashEventCorrelator
    {
        public int Calls { get; private set; }
        public IncidentScan Scan(BlackBoxRecorderService blackBox, int lookbackDays, int maxEvents)
        {
            Calls++;
            return new([new CrashIncidentRecord { Id = "sample", EventId = 4101 }], []);
        }
    }

    [Fact]
    public async Task CrashAnalyzerActivatesWithOnlySyntheticIncidents()
    {
        var h = V113AuditAndUiTests.CreateTestHarness();
        using var vm = h.MainVm;
        var source = new FakeIncidents();
        var page = new CrashAnalyzerViewModel(h.Coordinator, source, h.Localization, h.Settings);
        await page.OnActivatedAsync();
        Assert.Equal(1, source.Calls);
        Assert.Equal("sample", Assert.Single(page.Incidents).Id);
        Assert.Same(page.Incidents[0], page.SelectedIncident);
    }

    [Fact]
    public async Task ResultAndMetricLinksUseExistingNavigation()
    {
        var h = V113AuditAndUiTests.CreateTestHarness();
        using var vm = h.MainVm;
        vm.NavigationQuery = "SMART";
        var page = Assert.Single(vm.VisibleNavigation);
        Assert.False(page.Parent!.IsExpanded);
        await vm.NavigateCommand.ExecuteAsync(page);
        Assert.True(page.Parent.IsExpanded);
        Assert.True(page.IsSelected);
        Assert.False(vm.IsSearching);
        Assert.Same(vm.NavigationTree, vm.VisibleNavigation);
        await h.DashboardVm.OpenMetricCommand.ExecuteAsync("cpu");
        Assert.Equal("cpu", vm.CurrentModule.ModuleKey);
    }

    [Fact]
    public void BengaliSecondaryViewsAndTrayHaveTranslatedCaptions()
    {
        foreach (string key in new[] { "Settings.AppearanceSection", "DevProfile.CopyEmailBtn", "View.CpuUtilization",
            "Ssd.RefreshButton", "Hdd.ScanButton", "Export.HtmlBtn", "Page.cpu-stress.Title", "Option.AppThemeMode.Dark",
            "View.StandardMode", "ErrorDialog.Redacted", "Splash.Starting", "Dashboard.Waiting" })
        {
            var label = LocalizationCatalog.Get(key, "bn");
            Assert.NotEqual(LocalizationCatalog.Get(key, "en"), label);
            Assert.Matches(@"[\u0980-\u09ff]", label);
        }

        Assert.NotEqual(LocalizationCatalog.Get("Dashboard.NoWarnings", "bn"),
            LocalizationCatalog.Get("Dashboard.NoEarlyWarnings", "bn"));
        var summary = SystemTrayTooltipFormatter.FormatQuickHardwareOverview(new HardwareSnapshot
        {
            StorageDrives = [new StorageDriveInfo { HealthState = HealthState.Critical }]
        }, isMonitoringPaused: true, languageCode: "bn");
        Assert.Contains("পর্যবেক্ষণ স্থগিত", summary);
        Assert.Contains("ঝুঁকিপূর্ণ", summary);
        Assert.Contains("N/A", summary);
    }

    [Fact]
    public void LocalizedTableHeadersAndMetricsChangeWithoutReloadingData()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var loc = new LocalizationService();
            loc.ApplyLanguage("en");
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
            var column = new DataGridTextColumn
            {
                Binding = new LocalizedTextExtension("Caption") { Path = "Property" }.CreateBinding()
            };
            System.Windows.Data.BindingOperations.SetBinding(column, DataGridColumn.HeaderProperty,
                new LocalizedTextExtension("View.Metric").CreateBinding());
            grid.Columns.Add(column);
            grid.ItemsSource = new[] { new { Property = "Available Physical Memory" } };
            var window = new Window { Content = grid, Width = 500, Height = 200 };
            InTestWindow(window, () =>
            {
                Settle(window);
                Assert.Contains("Available Physical Memory", DataGridEnhancements.ExportGridToTsv(grid));
                loc.ApplyLanguage("bn");
                Settle(window);
                Assert.Equal(loc.Get("View.Metric"), column.Header);
                Assert.Contains("খালি ফিজিক্যাল মেমোরি", DataGridEnhancements.ExportGridToTsv(grid));
                Assert.Contains(Visuals<TextBlock>(grid), t => t.Text == "খালি ফিজিক্যাল মেমোরি");
            });
        });
    }

    [Fact]
    public void BengaliGlyphsComeFromBundledFontsInMixedScriptLabels()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            foreach (var key in new[] { "UiFont", "DisplayFont", "MonoFont" })
            {
                var label = new TextBlock
                {
                    FontFamily = (FontFamily)Application.Current.FindResource(key),
                    FontWeight = key == "DisplayFont" ? FontWeights.SemiBold : FontWeights.Normal,
                    FontSize = 16, Text = "CPU সারসংক্ষেপ তাপমাত্রা ড্রাইভার ০১২৩৪৫৬৭৮৯ ৳"
                };
                label.Measure(new Size(600, 100));
                label.Arrange(new Rect(label.DesiredSize));
                label.UpdateLayout();
                var runs = GlyphRuns(VisualTreeHelper.GetDrawing(label)).ToArray();
                Assert.Contains(runs, r => r.GlyphTypeface.FontUri.AbsoluteUri.Contains(
                    "/CoreVeyX;component/Assets/Fonts/HindSiliguri-", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(runs, r => r.GlyphIndices.Contains((ushort)0));
                Assert.All(runs.Where(r => r.Characters.Any(c => c is >= '\u0980' and <= '\u09ff')),
                    r => Assert.Contains("HindSiliguri-", r.GlyphTypeface.FontUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
            }
        });
    }

    private static IEnumerable<GlyphRun> GlyphRuns(Drawing? drawing)
    {
        if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
                foreach (var run in GlyphRuns(child)) yield return run;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private static void InTestWindow(Window window, Action check)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -24000;
        IntPtr hwnd = IntPtr.Zero;
        IntPtr prevProc = IntPtr.Zero;
        WndProcDelegate? hook = null;
        window.SourceInitialized += (_, _) =>
        {
            // CI virtual displays can be 1024x768; intercept WM_GETMINMAXINFO before WPF's WindowFilterMessage caches SM_CXMAXTRACK.
            hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                hook = (h, msg, wp, lp) =>
                {
                    if (msg == 0x0024)
                    {
                        Marshal.WriteInt32(lp, 32, 4096);
                        Marshal.WriteInt32(lp, 36, 4096);
                        var res = CallWindowProc(prevProc, h, msg, wp, lp);
                        Marshal.WriteInt32(lp, 32, 4096);
                        Marshal.WriteInt32(lp, 36, 4096);
                        return res;
                    }
                    return CallWindowProc(prevProc, h, msg, wp, lp);
                };
                prevProc = SetWindowLongPtr(hwnd, -4, Marshal.GetFunctionPointerForDelegate(hook));
            }
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            check();
        }
        finally
        {
            if (hwnd != IntPtr.Zero && prevProc != IntPtr.Zero)
                SetWindowLongPtr(hwnd, -4, prevProc);
            GC.KeepAlive(hook);
            window.Close();
        }
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Visuals<T>(child)) yield return nested;
        }
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    [Fact]
    public void MissingVramPercentageIsNotReportedAsZeroOrEmptyParentheses()
    {
        var vm = new GpuViewModel();
        var gpu = new GpuMetrics { VramUsedMb = 512, VramTotalMb = 1024, VramLoadPercent = null };
        vm.ApplySnapshot(new HardwareSnapshot
        {
            Gpus = [gpu, gpu with { VramLoadPercent = 0 }, gpu with { VramLoadPercent = 50 }]
        }, new LiveTelemetryRingBuffer(), new AppSettings());
        Assert.EndsWith("GiB", vm.Gpus[0].VramDisplay);
        Assert.EndsWith("(0%)", vm.Gpus[1].VramDisplay);
        Assert.EndsWith("(50%)", vm.Gpus[2].VramDisplay);
    }

    [Fact]
    public void TrayAccessDetailsAndUptimeFollowLanguageWithoutNewTelemetry()
    {
        var h = V113AuditAndUiTests.CreateTestHarness();
        using var vm = h.MainVm;
        var snap = new HardwareSnapshot
        {
            Cpu = new CpuMetrics { Uptime = new TimeSpan(1, 2, 3, 0) },
            StorageDrives = [new StorageDriveInfo { HealthState = HealthState.Warning }]
        };
        h.Localization.ApplyLanguage("bn");
        h.DashboardVm.ApplySnapshot(snap, h.Coordinator.LiveBuffer, h.Settings.Current);
        Assert.Equal("1 দিন 02 ঘণ্টা 03 মিনিট", h.DashboardVm.UptimeDisplay);
        var paused = SystemTrayTooltipFormatter.FormatLiveTooltip(snap, isMonitoringPaused: true, languageCode: "bn");
        Assert.Contains("[বিরতি]", paused);
        Assert.Contains("সতর্কতা", paused);
        Assert.InRange(paused.Length, 1, 127);
        Assert.Contains("পরীক্ষা চলছে", SystemTrayTooltipFormatter.FormatLiveTooltip(snap, isWorkloadActive: true, languageCode: "bn"));
        Assert.Contains("অপেক্ষায়", SystemTrayTooltipFormatter.FormatLiveTooltip(null, languageCode: "bn"));
        Assert.Contains("[Paused]", SystemTrayTooltipFormatter.FormatLiveTooltip(snap, isMonitoringPaused: true));
        Assert.Equal("অ্যাডমিনিস্ট্রেটর অনুমতি ও সাইন করা PawnIO প্রয়োজন", LocalizedTextExtension.Caption("Requires Administrator + signed PawnIO", "bn"));
        Assert.DoesNotContain(h.AccessVm.AdvancedCapabilities, r => r.DetailText?.Contains("Requires Administrator") == true);
        h.Localization.ApplyLanguage("en");
        Assert.Equal("1d 02h 03m", h.DashboardVm.UptimeDisplay);
    }

    [Fact]
    public void SecondarySelectorsAndSafetyMessagesLocalizeWithoutChangingData()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var loc = new LocalizationService();
            loc.ApplyLanguage("bn");
            var combo = new ComboBox { ItemTemplate = (DataTemplate)Application.Current.FindResource("LocalizedOption") };
            var window = new Window { Content = combo, Width = 410, Height = 123 };
            InTestWindow(window, () =>
            {
                foreach (var option in new object[] { InspectionMode.QuickReadOnly, BenchmarkPreset.QuickSafe,
                         StressProfileKind.Quick, CpuWorkloadKind.Mixed, MemoryTestPattern.AllPatterns, GpuWorkloadKind.Combined })
                {
                    combo.ItemsSource = new[] { option };
                    combo.SelectedIndex = 0;
                    Settle(window);
                    var expected = loc.Get($"Option.{option.GetType().Name}.{option}");
                    Assert.Matches(@"[\u0980-\u09ff]", expected);
                    Assert.Contains(Visuals<TextBlock>(combo), t => t.Text == expected);
                    Assert.Equal(option, combo.SelectedItem);
                }
                loc.ApplyLanguage("en");
                Settle(window);
                Assert.Equal(GpuWorkloadKind.Combined, combo.SelectedItem);
                Assert.Contains(Visuals<TextBlock>(combo), t => t.Text == "Combined");
            });
            var block = DriveBenchmarkSafetyPolicy.Evaluate(@"Q:\", []);
            Assert.False(block.IsSafeToBenchmark);
            Assert.Contains("বেঞ্চমার্ক বন্ধ", LocalizedTextExtension.SafetyCaption(block.SummaryMessage, "bn"));
            Assert.Equal(block.SummaryMessage, LocalizedTextExtension.SafetyCaption(block.SummaryMessage, "en"));
            const string stale = "Hardware thermal telemetry is paused or stale. Resume live monitoring before starting CpuStressTest so thermal safety cutoffs remain active.";
            Assert.Contains("তাপমাত্রা", LocalizedTextExtension.SafetyCaption(stale, "bn"));
        });
    }

    [Fact]
    public void CrashCardWrapsWithoutCoveringWindowControls()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var h = V113AuditAndUiTests.CreateTestHarness();
            using var vm = h.MainVm;
            var page = new CrashAnalyzerViewModel(h.Coordinator, new FakeIncidents(), h.Localization, h.Settings);
            var view = new CrashAnalyzerView { DataContext = page };
            var window = new Window { Content = view, Width = 1024, Height = 710 };
            InTestWindow(window, () =>
            {
                foreach (var code in new[] { "bn", "en" })
                foreach (var width in new[] { 1024, 700, 610 })
                {
                    h.Localization.ApplyLanguage(code);
                    window.Width = width;
                    Settle(window);
                    var status = Visuals<TextBlock>(view).Single(t => t.Text == page.RecorderStatusText);
                    var options = Visuals<ComboBox>(view).First(c => c.IsVisible);
                    Assert.Equal(TextWrapping.Wrap, status.TextWrapping);
                    Assert.True(status.ActualWidth > 0);
                    Assert.True(status.TranslatePoint(new Point(status.ActualWidth, 0), view).X <=
                                options.TranslatePoint(new Point(), view).X);
                    if (code == "bn") Assert.Contains("ফ্রেম", status.Text);
                }
            });
        });
    }

    [Fact]
    public void AccessBackdropDismissesOverlaysAndClearsWhenDocked()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var h = V113AuditAndUiTests.CreateTestHarness();
            using var vm = h.MainVm;
            var shell = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            InTestWindow(shell, () =>
            {
                var backdrop = (Border)shell.FindName("AccessBackdrop");
                foreach (int width in new[] { 980, 1024, 1280, 1366, 1479 })
                {
                    shell.Width = width;
                    vm.AccessPanel.IsOpen = true;
                    Settle(shell);
                    Assert.True(backdrop.IsVisible);
                    backdrop.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount,
                        MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                    Settle(shell);
                    Assert.False(vm.AccessPanel.IsOpen);
                }
                vm.AccessPanel.IsOpen = true;
                shell.Width = 1480;
                Settle(shell);
                Assert.True(vm.AccessPanel.IsOpen);
                Assert.False(backdrop.IsVisible);
                shell.Width = 1140;
                Settle(shell);
                Assert.True(backdrop.IsVisible);
            });
        });
    }

    [Fact]
    public void SmartColumnsFitTranslatedAndEnglishUnknownStates()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var loc = new LocalizationService();
            foreach (var view in new UserControl[] { new SsdNvmeView(), new HddSmartView() })
            {
                var row = DriveDisplayRow.FromDrive(new StorageDriveInfo { Model = "Synthetic",
                    HealthState = HealthState.Unknown }, TemperatureUnit.Celsius);
                view.DataContext = new { Drives = new[] { row } };
                var window = new Window { Content = view, Width = 1024, Height = 768 };
                InTestWindow(window, () =>
                {
                    foreach (var code in new[] { "en", "bn" })
                    {
                        loc.ApplyLanguage(code);
                        Settle(window);
                        var cell = Visuals<DataGridCell>(view).First(c => Equals(c.Column.Header, "SMART"));
                        var label = Visuals<TextBlock>(cell).First();
                        Assert.Equal(loc.Get("Dashboard.Unknown"), label.Text);
                        var measurement = new TextBlock { Text = label.Text, FontSize = label.FontSize,
                            FontFamily = label.FontFamily, FontWeight = label.FontWeight };
                        measurement.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Assert.True(cell.ActualWidth - cell.Padding.Left - cell.Padding.Right -
                            label.Margin.Left - label.Margin.Right >= measurement.DesiredSize.Width);
                    }
                });
            }
        });
    }

    [Fact]
    public void DriverActionsReflowOnSimultaneousThemeAndLanguageChange()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var loc = new LocalizationService();
            var theme = new ThemeService();
            theme.ApplyTheme(AppThemeMode.Light);
            loc.ApplyLanguage("en");
            // Rendering does not call inventory, download or installation services.
            var data = new DriverManagerViewModel(null!, null!, new(), null!, null!, null!, null!, null!, loc)
            {
                ShowReadyToInstallPanel = true, SelectedTabIndex = 1,
                ReadyToInstallSummary = "২টি ড্রাইভার ইনস্টলের জন্য প্রস্তুত (NVIDIA GeForce, Realtek LAN)",
                IsTransferActive = true, ActiveTransferMetaLine = "ডাউনলোডের সময় বাকি ১৫ মিনিট ৩০ সেকেন্ড"
            };
            data.ManualReviewList.Add(new DriverEvaluationResult());
            var view = new DriverManagerView { DataContext = data };
            var window = new Window { Content = view, Width = 1024, Height = 768 };
            InTestWindow(window, () =>
            {
                Settle(window);
                var scan = Visuals<Button>(view).Single(button => button.Command == data.ScanDriversCommand);
                var original = scan.ActualWidth;
                var expander = Visuals<Expander>(view).First(e => e.IsVisible && e.Header is TextBlock);
                expander.IsExpanded = true;
                theme.ApplyTheme(AppThemeMode.Dark);
                loc.ApplyLanguage("bn");
                foreach (var width in new[] { 1024, 850 })
                {
                    window.Width = width;
                    Settle(window);
                    var label = Visuals<TextBlock>(scan).Single(t => t.Text == loc.Get("Drivers.CheckUpdatesBtn"));
                    Assert.True(scan.ActualWidth > original);
                    Assert.True(scan.ActualWidth + 1 >= label.ActualWidth + scan.Padding.Left + scan.Padding.Right);
                    foreach (var text in new[] { data.ReadyToInstallSummary, data.ActiveTransferMetaLine })
                    {
                        var line = Visuals<TextBlock>(view).Single(t => t.Text == text);
                        var grid = (Grid)(line.Parent is StackPanel panel ? panel.Parent : line.Parent);
                        var actions = grid.Children.Cast<FrameworkElement>().Single(c => Grid.GetColumn(c) == 1);
                        Assert.True(line.IsVisible && actions.IsVisible);
                        Assert.True(line.TranslatePoint(new Point(line.ActualWidth, 0), grid).X <=
                            actions.TranslatePoint(new Point(0, 0), grid).X + 1);
                    }
                    var header = Visuals<DataGridColumnHeader>(view).First(c => c.IsVisible &&
                        Equals(c.Content, loc.Get("Drivers.Ui.DownloadSize")));
                    Assert.True(header.ActualWidth >= 135);
                    var manual = Visuals<DataGrid>(expander).Single();
                    Assert.All(manual.Columns.Where(c => Equals(c.Header, loc.Get("Drivers.Ui.InstalledVersion"))
                        || Equals(c.Header, loc.Get("Drivers.Ui.AvailableVersion"))), c => Assert.True(c.ActualWidth >= 125));
                    Assert.True(manual.Columns.Last().ActualWidth >= 104);
                }
            });
        });
    }

    [Fact]
    public void CompactDrawerRevealsSelectionAndDismissesOtherOverlay()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var h = V113AuditAndUiTests.CreateTestHarness();
            using var vm = h.MainVm;
            h.Localization.ApplyLanguage("bn");
            var shell = new MainWindow { DataContext = vm, Width = 850, Height = 650 };
            InTestWindow(shell, () =>
            {
                var pane = (Border)shell.FindName("NavigationPane");
                var viewer = (ScrollViewer)shell.FindName("SidebarScrollViewer");
                var search = (TextBox)shell.FindName("NavigationSearch");
                pane.Visibility = Visibility.Visible;
                search.Text = "about";
                Settle(shell);
                search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(search), Environment.TickCount, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Settle(shell);
                Assert.Equal("about", vm.CurrentModule.ModuleKey);
                Assert.False(pane.IsVisible);
                pane.Visibility = Visibility.Visible;
                Settle(shell);
                var item = Visuals<Button>(viewer).First(b => b.Tag is NavigationNode { Key: "about" });
                var y = item.TranslatePoint(new Point(), viewer).Y;
                Assert.InRange(y, -1, viewer.ViewportHeight - item.ActualHeight + 1);
                vm.AccessPanel.IsOpen = true;
                Settle(shell);
                Assert.False(pane.IsVisible);
                Assert.True(((Border)shell.FindName("AccessBackdrop")).IsVisible);
                pane.Visibility = Visibility.Visible;
                Settle(shell);
                Assert.False(vm.AccessPanel.IsOpen);
                Assert.True(((Border)shell.FindName("NavigationBackdrop")).IsVisible);
                shell.Width = 683;
                shell.Height = 384;
                Settle(shell);
                Assert.InRange(((ScrollViewer)shell.FindName("ShellViewport")).ScrollableWidth, 0, 1);
            });
        });
    }

    [Fact]
    public void UnknownStatusTextHasNormalTextContrastOnCards()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            static double Channel(byte value) => value / 255d <= 0.04045
                ? value / 255d / 12.92 : Math.Pow((value / 255d + 0.055) / 1.055, 2.4);
            static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
            var theme = new ThemeService();
            foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
            {
                theme.ApplyTheme(mode);
                var a = Luminance((Color)Application.Current.FindResource("StatusUnknownColor"));
                var b = Luminance((Color)Application.Current.FindResource("CardBackgroundColor"));
                Assert.True((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 4.5);
            }
        });
    }

    [Fact]
    public void SearchKeyboardActionsRestoreTheTreeAndOpenTheFirstMatch()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var h = V113AuditAndUiTests.CreateTestHarness();
            using var vm = h.MainVm;
            h.Localization.ApplyLanguage("bn");
            var shell = new MainWindow { DataContext = vm, Width = 1100, Height = 720 };
            InTestWindow(shell, () =>
            {
                var search = (TextBox)shell.FindName("NavigationSearch");
                void Press(Key key)
                {
                    search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(search), Environment.TickCount, key)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    shell.UpdateLayout();
                }
                search.Text = "   ";
                Assert.True(vm.HasSearchText);
                var searchField = (Grid)search.Parent;
                Assert.True(searchField.Children.OfType<Button>().Single().IsVisible);
                Assert.False(searchField.Children.OfType<DockPanel>().Single().IsVisible);
                Assert.False(vm.IsSearching);
                Press(Key.Escape);
                Assert.Empty(search.Text);
                search.Text = "GPU";
                Assert.True(vm.IsSearching);
                Press(Key.Escape);
                Assert.Same(h.DashboardVm, vm.CurrentModule);
                Assert.False(vm.IsSearching);
                search.Text = "processor";
                Press(Key.Enter);
                Assert.Equal("cpu", vm.CurrentModule.ModuleKey);
                Assert.Empty(search.Text);
                Assert.False(vm.IsSearching);
            });
        });
    }

    [Fact]
    public void DashboardReflowsAndRelocalizesWithoutNewReadings()
    {
        V113AuditAndUiTests.RunOnWpfSta(() =>
        {
            var h = V113AuditAndUiTests.CreateTestHarness();
            using var vm = h.MainVm;
            h.Localization.ApplyLanguage("bn");
            var dashboard = h.DashboardVm;
            dashboard.ApplySnapshot(new HardwareSnapshot
            {
                Health = new() { OverallState = HealthState.Critical, OverallScore = 42 },
                StorageDrives = [new() { Model = "Sample", PowerOnHours = 127, HealthState = HealthState.Critical }],
                Power = new() { EstimatedSystemWatts = 42 }
            }, h.Coordinator.LiveBuffer, h.Settings.Current);
            var view = new DashboardView { DataContext = dashboard };
            // DynamicResource updates propagate through the live WPF window tree.
            var window = new Window { Content = view, Width = 740, Height = 900 };
            InTestWindow(window, () =>
            {
                var metrics = Assert.IsType<UniformGrid>(view.FindName("Metrics"));
                Assert.Equal(2, metrics.Columns);
                Assert.Equal(1, Grid.GetRow((Border)view.FindName("WarningsCard")));
                Assert.Equal(new[] { "cpu", "gpu", "ram", "power" },
                    metrics.Children.Cast<Button>().Select(b => (string)b.CommandParameter));
                Assert.All(metrics.Children.Cast<Button>(), b => Assert.Same(dashboard.OpenMetricCommand, b.Command));
                var drives = (DataGrid)view.FindName("Drives");
                var header = Assert.IsType<TextBlock>(drives.Columns[0].Header);
                Assert.Equal("ড্রাইভ", header.Text);
                var copied = DataGridEnhancements.ExportGridToTsv(drives);
                Assert.StartsWith("ড্রাইভ\tধরন\tচলার সময়\tঅবস্থা", copied);
                Assert.Contains("127 ঘণ্টা", copied);
                Assert.Contains("\tঝুঁকিপূর্ণ", copied);
                Assert.Contains("GPU-এর তথ্য নেই", dashboard.GpuName);
                Assert.Equal("CPU তাপমাত্রা", dashboard.ThermalSeries[0].Name);
                Assert.Contains("ঘরের মান", ((MenuItem)drives.ContextMenu.Items[0]).Header.ToString());
                Assert.DoesNotContain("System.Windows", copied);
                Assert.Equal("আনুমানিক", dashboard.PowerProvenanceLabel);
                Assert.Contains("গুরুতর", dashboard.HealthHeadline);
                h.Localization.ApplyLanguage("en");
                window.Width = 1100;
                window.UpdateLayout();
                Assert.Equal(4, metrics.Columns);
                Assert.Equal(0, Grid.GetRow((Border)view.FindName("WarningsCard")));
                Assert.Equal("Drive", header.Text);
                Assert.Equal("No GPU telemetry", dashboard.GpuName);
                Assert.Equal("CPU Temp", dashboard.ThermalSeries[0].Name);
                copied = DataGridEnhancements.ExportGridToTsv(drives);
                Assert.Contains(dashboard.DriveOverview[0].PowerOnFormatted, copied);
                Assert.Contains("\tCritical", copied);
                Assert.Equal("Estimated", dashboard.PowerProvenanceLabel);
                Assert.Equal("42/100", dashboard.HealthScoreBadgeText);
                Assert.Equal(HealthState.Critical, dashboard.OverallHealthState);
                Assert.Contains("immediate", dashboard.HealthHeadline);
            });
        });
    }
}
