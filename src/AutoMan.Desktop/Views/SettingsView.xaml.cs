using System.Windows;
using System.Windows.Controls;

namespace AutoMan.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void SelectSettingsTab(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FrameworkElement page }) return;
        TaskSettings.Visibility = page == TaskSettings ? Visibility.Visible : Visibility.Collapsed;
        BrowserSettings.Visibility = page == BrowserSettings ? Visibility.Visible : Visibility.Collapsed;
    }
}
