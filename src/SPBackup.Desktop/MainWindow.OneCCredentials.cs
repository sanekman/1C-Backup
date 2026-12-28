using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private string? oneCCredentialKey, oneCUsername, oneCCredentialSource;
    private bool oneCCredentialsChanged;
    private string? OneCCredentialForSource => string.Equals(oneCCredentialSource, Source.Text.Trim(), StringComparison.OrdinalIgnoreCase)
        ? oneCCredentialKey : null;
    internal Action<FtpCredentialsWindow>? OneCCredentialsDialogOpened { get; set; }

    private void UpdateOneCCredentialStatus()
    {
        if (OneCCredentialStatus is null || Source is null) return;
        var available = OneCCredentialForSource is not null;
        OneCCredentialsButton.Content = available ? DesktopLanguage.Text("UiChange1CCredentials") : DesktopLanguage.Text("UiSet1CCredentials");
        OneCCredentialStatus.Text = available
            ? (string.Format(DesktopLanguage.Text("UiInfobaseUser2"), oneCUsername) + " ")
                + (oneCCredentialsChanged ? DesktopLanguage.Text("UiCredentialsChangedInDraft") : DesktopLanguage.Text("UiPasswordSetADtExportWillConfirm"))
            : oneCUsername is not null ? DesktopLanguage.Text("UiReEnterCredentialsForThisDatabase")
            : DesktopLanguage.Text("UiNoCredentialsDatabasesWithoutUsersDoNot");
    }

    private void OneCCredentials_Click(object sender, RoutedEventArgs e)
    {
        var source = Source.Text.Trim();
        if (!Path.IsPathFullyQualified(source))
        {
            RejectWizard(DesktopLanguage.Text("UiEnterTheFull1CDatabasePathFirst"), 0, Source);
            return;
        }
        var key = Guid.NewGuid().ToString("N");
        var dialog = new FtpCredentialsWindow(key, new WindowsOneCCredentialStore().Save, DesktopLanguage.Text("Ui1CInfobaseAccess")) { Owner = this };
        dialog.DescribeJobDraft((DesktopLanguage.Text("Ui1CDatabase") + " ") + source, OneCCredentialForSource is null ? null : oneCUsername, DesktopLanguage.Text("UiInfobaseUser"),
            DesktopLanguage.Text("UiSpecifyA1CUserWithExportRights"));
        OneCCredentialsDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() == true)
        {
            oneCCredentialKey = key;
            oneCCredentialSource = source;
            oneCUsername = ((TextBox)dialog.FindName("Username")).Text.Trim();
            oneCCredentialsChanged = true;
            UpdateOneCCredentialStatus();
            EditorFieldChanged(sender, e);
        }
    }
}
