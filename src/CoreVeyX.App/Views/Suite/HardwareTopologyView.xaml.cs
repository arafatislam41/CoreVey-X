using System.Windows;
using System.Windows.Controls;
using CoreVeyX.App.ViewModels.Suite;
using CoreVeyX.Core.Diagnostics;

namespace CoreVeyX.App.Views.Suite;

public partial class HardwareTopologyView : UserControl
{
    public HardwareTopologyView()
    {
        InitializeComponent();
    }

    private void TopologyTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is HardwareTopologyViewModel vm && e.NewValue is HardwareTopologyNode node)
        {
            vm.SelectedNode = node;
        }
    }
}
