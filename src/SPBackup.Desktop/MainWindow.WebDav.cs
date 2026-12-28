using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private string? webDavCredentialKey, webDavCredentialSource, webDavUsername;
    private bool webDavAccessEdited;
    internal Action<FtpCredentialsWindow>? WebDavCredentialsDialogOpened { get; set; }

    private static string? WebDavAddress(string source)
    {
        var address = source.Trim();
        return WebDavSettings.ValidateSource(address).Count == 0 ? new Uri(address.TrimEnd('/') + "/").AbsoluteUri : null;
    }

    private string? WebDavKeyForSource => string.Equals(webDavCredentialSource, WebDavAddress(Source.Text), StringComparison.Ordinal)
        ? webDavCredentialKey : null;

    private void UpdateWebDavCredentialStatus()
    {
        if (WebDavCredentialStatus is null || Source is null) return;
        var available = WebDavKeyForSource is not null;
        WebDavCredentialsButton.Content = available ? DesktopLanguage.Text("UiChangeCredentials") : DesktopLanguage.Text("UiUsernameAndPassword");
        var login = webDavUsername is not null && available ? (string.Format(DesktopLanguage.Text("UiUsername2"), webDavUsername) + " ") : "";
        WebDavCredentialStatus.Text = login + (available
            ? webDavAccessEdited ? DesktopLanguage.Text("UiCredentialsChangedInDraft") : DesktopLanguage.Text("UiCredentialsSavedCheckSource")
            : webDavCredentialKey is not null ? DesktopLanguage.Text("UiAddressChangedSetCredentialsForTheNew")
            : DesktopLanguage.Text("UiFolderCredentialsMissing"));
    }

    private void WebDavCredentials_Click(object sender, RoutedEventArgs e)
    {
        var address = WebDavAddress(Source.Text);
        if (address is null)
        {
            RejectWizard(DesktopLanguage.Text("UiEnterTheWebdavFolderHttpsUrlWithout"), 0, Source);
            return;
        }
        var key = Guid.NewGuid().ToString("N");
        var store = new WindowsWebDavCredentialStore();
        var dialog = new FtpCredentialsWindow(key, store.Save, DesktopLanguage.Text("UiWebdavFolderAccess")) { Owner = this };
        dialog.DescribeJobDraft((DesktopLanguage.Text("UiWebdavFolder") + " ") + address, WebDavKeyForSource is null ? null : webDavUsername, DesktopLanguage.Text("UiWebdavUsername"),
            DesktopLanguage.Text("UiUseAnAppPasswordIfRequiredBy"));
        WebDavCredentialsDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() != true) return;
        webDavCredentialKey = key;
        webDavCredentialSource = address;
        webDavUsername = store.TryReadUsername(key);
        webDavAccessEdited = true;
        UpdateWebDavCredentialStatus();
        EditorFieldChanged(sender, e);
    }
}
