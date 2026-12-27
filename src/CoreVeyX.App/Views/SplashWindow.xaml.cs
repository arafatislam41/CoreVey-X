using System.Windows;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        VersionBadgeText.Text = $"v{AppIdentity.Version}";
    }

    public void UpdateStatus(string status)
    {
        if (Dispatcher.CheckAccess())
            StatusText.Text = status;
        else
            Dispatcher.Invoke(() => StatusText.Text = status);
    }
}
