using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace AutoMan.Desktop.Browser;

public partial class BrowserSettingsView : UserControl
{
    public BrowserSettingsView() => InitializeComponent();

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BrowserSettingsViewModel settings) return;
        var dialog = new OpenFileDialog { Title = "选择 Chromium 内核", Filter = "浏览器程序 (*.exe)|*.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        settings.ExecutablePath = dialog.FileName;
        settings.ScanCommand.Execute();
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BrowserSettingsViewModel settings) return;
        var dialog = new OpenFileDialog { Title = "导入浏览器配置", Filter = "浏览器配置 (*.json)|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) settings.ImportProfile(dialog.FileName);
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BrowserSettingsViewModel settings) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出当前浏览器配置", Filter = "浏览器配置 (*.json)|*.json",
            FileName = "AutoMan-browser.json", DefaultExt = ".json"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) settings.ExportProfile(dialog.FileName);
    }
}
