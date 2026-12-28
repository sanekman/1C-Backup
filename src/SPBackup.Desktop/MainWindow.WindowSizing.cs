using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private void FitInitialWindowToWorkArea()
    {
        // Screen bounds are physical pixels; Window.Height is in WPF logical units.
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        var available = Math.Max(240, screen.WorkingArea.Height / VisualTreeHelper.GetDpi(this).DpiScaleY - 24);
        var availableWidth = Math.Max(320, screen.WorkingArea.Width / VisualTreeHelper.GetDpi(this).DpiScaleX - 24);
        MinWidth = Math.Min(MinWidth, availableWidth);
        Width = Math.Min(Width, availableWidth);
        MinHeight = Math.Min(MinHeight, available);
        Height = Math.Min(Height, available);
    }
}
