using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AutoMan.Desktop;

/// <summary>
/// A page layout host with a UI Automation peer. Plain Grid has no peer, so an
/// AutomationId alone would not expose page visibility to navigation tests.
/// </summary>
public sealed class NavigationPageHost : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}

/// <summary>View-only concerns: scroll-follow and graceful window closure.</summary>
public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private ScrollViewer? _logScroll;
    private bool _scrollPending;
    private bool _closing;
    private bool _allowClose;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.Logs.CollectionChanged += Logs_CollectionChanged;
        Closed += (_, _) => _viewModel.Logs.CollectionChanged -= Logs_CollectionChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var accent = (SolidColorBrush)FindResource("AccentBrush");
        ApplicationAccentColorManager.Apply(accent.Color, ApplicationTheme.Light);
        _logScroll = FindChild<ScrollViewer>(LogList);
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Follow new entries only when already near the end; reading older logs stays undisturbed.
        if (_scrollPending || _closing || _viewModel.Logs.Count == 0) return;
        if (_logScroll is not null && _logScroll.ScrollableHeight - _logScroll.VerticalOffset > 64) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollPending = false;
            if (!_closing && _viewModel.Logs.Count > 0) LogList.ScrollIntoView(_viewModel.Logs[^1]);
        });
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        await _viewModel.CloseAsync();
        _allowClose = true;
        // CloseAsync may complete synchronously when already idle. Queue Close so
        // the original Closing event always unwinds before WPF receives a second close.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => Close());
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
