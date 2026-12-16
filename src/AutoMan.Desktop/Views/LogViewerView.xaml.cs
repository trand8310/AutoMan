using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace AutoMan.Desktop.Views;

public partial class LogViewerView : UserControl
{
    public LogViewerView() => InitializeComponent();

    private void ViewerContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LogViewerViewModel old) old.SetActive(false);
        if (e.NewValue is LogViewerViewModel current) current.SetActive(IsVisible);
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DataContext is LogViewerViewModel model) model.SetActive(IsVisible);
    }

    private void LogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Follow only when the reader was already at the end before the latest additions.
        if (!IsVisible || e.ExtentHeightChange <= 0 || e.OriginalSource is not ScrollViewer scroll ||
            DataContext is not LogViewerViewModel { IsPaused: false }) return;
        if (e.ExtentHeight - e.ExtentHeightChange <= e.VerticalOffset + e.ViewportHeight + 1)
            scroll.ScrollToEnd();
    }

    private void LatestClick(object sender, RoutedEventArgs e)
    {
        if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void ViewerKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.F)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.C && LogList.IsKeyboardFocusWithin)
        {
            CopyClick(sender, e);
            e.Handled = true;
        }
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LogViewerViewModel { SelectedEntry: not null } model) return;
        try
        {
            Clipboard.SetDataObject(model.SelectedLine, copy: true);
            model.Notice = "已复制选中的日志";
        }
        catch (ExternalException) { model.Notice = "剪贴板暂不可用，请重试。"; }
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LogViewerViewModel model) return;
        // Capture the visible matches before the modal dialog pumps more log updates.
        var lines = model.GetExportLines();
        if (lines.Length == 0) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出筛选结果",
            Filter = "UTF-8 文本文件 (*.txt)|*.txt",
            DefaultExt = ".txt",
            FileName = $"AutoMan-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!Path.GetExtension(dialog.FileName).Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            model.Notice = "请选择 .txt 文本文件。";
            return;
        }
        ExportButton.IsEnabled = false;
        try
        {
            await File.WriteAllLinesAsync(dialog.FileName, lines, Encoding.UTF8);
            model.Notice = $"已导出 {lines.Length} 条日志";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            model.Notice = "导出失败，请检查文件是否被占用或选择可写目录。";
        }
        finally { ExportButton.ClearValue(IsEnabledProperty); }
    }
}
