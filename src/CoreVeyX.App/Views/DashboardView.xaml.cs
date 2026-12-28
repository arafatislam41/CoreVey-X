using System.Windows;
using System.Windows.Controls;

namespace CoreVeyX.App.Views;

public partial class DashboardView : UserControl
{
    public DashboardView()
    {
        InitializeComponent();
    }

    private void OpenQuickLinks(object sender, RoutedEventArgs e)
    {
        QuickLinks.ContextMenu.PlacementTarget = QuickLinks;
        QuickLinks.ContextMenu.IsOpen = true;
    }

    private void Metrics_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 860;
        Metrics.Columns = narrow ? 2 : 4;
        Grid.SetColumnSpan(DriveCard, narrow ? 3 : 1);
        Grid.SetColumnSpan(WarningsCard, narrow ? 3 : 1);
        Grid.SetColumn(WarningsCard, narrow ? 0 : 2);
        Grid.SetRow(WarningsCard, narrow ? 1 : 0);
        WarningsCard.Margin = new Thickness(0, narrow ? 12 : 0, 0, 0);
    }
}
