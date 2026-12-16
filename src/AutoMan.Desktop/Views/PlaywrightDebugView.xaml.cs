using System.Windows.Controls;

namespace AutoMan.Desktop.Views;

public partial class PlaywrightDebugView : UserControl
{
    public PlaywrightDebugView() => InitializeComponent();

    private void Output_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Follow a growing log only while the previous end is still in view.
        if (e.ExtentHeightChange > 0 && e.OriginalSource is ScrollViewer scroll &&
            e.ExtentHeight - e.ExtentHeightChange - e.VerticalOffset - e.ViewportHeight < 24)
            scroll.ScrollToEnd();
    }
}
