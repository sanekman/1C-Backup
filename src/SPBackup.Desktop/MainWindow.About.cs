using System.Runtime.InteropServices;
using System.Windows;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private void CopyBuildInfo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ApplicationBuildInfo.SupportText);
            BuildInfoStatus.Text = DesktopLanguage.Text("UiDetailsCopiedPasteThemIntoYourError");
        }
        catch (ExternalException)
        {
            BuildInfoStatus.Text = DesktopLanguage.Text("UiClipboardBusyTryAgainOrSelectThe");
        }
    }
}
