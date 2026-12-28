using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class ExternalMonitoringWindow
{
    private string? sqlCredentialKey;
    private string? sqlCredentialServer;
    private bool loadingSqlSource;
    internal Action<FtpCredentialsWindow>? SqlCredentialsDialogOpened { get; set; }
    private SqlServerAuthentication SelectedSqlAuthentication => SqlAuthentication.SelectedValue is SqlServerAuthentication value
        ? value : SqlServerAuthentication.Windows;

    private void SqlAllowUnencrypted_Click(object sender, RoutedEventArgs e)
    {
        if (SqlAllowUnencrypted.IsChecked == true && !SqlCertificateWarning.ConfirmOptionalEncryption(this))
        {
            SqlAllowUnencrypted.IsChecked = false;
            return;
        }
        Status.Text = DesktopLanguage.Text("UiClickSaveJobToApplyEncryptionSettings");
    }

    private void SqlTrustServerCertificate_Click(object sender, RoutedEventArgs e)
    {
        if (SqlTrustServerCertificate.IsChecked == true && !SqlCertificateWarning.Confirm(this, SqlAllowUnencrypted.IsChecked == true))
        {
            SqlTrustServerCertificate.IsChecked = false;
            return;
        }
        Status.Text = DesktopLanguage.Text("UiClickSaveJobToApplyCertificateSettings");
    }

    private void SqlAuthentication_Changed(object sender, RoutedEventArgs e)
    {
        if (SqlCredentialsPanel is null) return;
        SqlCredentialsPanel.Visibility = SelectedSqlAuthentication == SqlServerAuthentication.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        if (SqlAuthenticationHelp is not null)
            SqlAuthenticationHelp.Text = SelectedSqlAuthentication == SqlServerAuthentication.SqlServer
                ? DesktopLanguage.Text("UiUseTheButtonBelowToSetSeparate")
                : DesktopLanguage.Text("UiTheAgentSWindowsAccountNeedsSql");
        UpdateSqlCredentialStatus();
    }
    private void UpdateSqlCredentialStatus() => SqlCredentialStatus.Text = sqlCredentialKey is null
        ? DesktopLanguage.Text("UiNoSavedCredentialsUseTheButtonAbove")
        : DesktopLanguage.Text("UiCredentialsSavedInWindowsSaveTheSource");

    private void SqlServer_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingSqlSource || sqlCredentialKey is null || string.Equals(sqlCredentialServer, SqlServer.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return;
        sqlCredentialKey = null; sqlCredentialServer = null; UpdateSqlCredentialStatus();
    }
    private void SqlCredentials_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SqlServer.Text)) { Status.Text = DesktopLanguage.Text("UiEnterTheSqlServerInstanceFirst"); return; }
        var key = Guid.NewGuid().ToString("N");
        var dialog = new FtpCredentialsWindow(key, new WindowsSqlServerCredentialStore().Save, DesktopLanguage.Text("UiMsSqlCredentials")) { Owner = this };
        SqlCredentialsDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() == true)
        {
            sqlCredentialKey = key; sqlCredentialServer = SqlServer.Text.Trim(); UpdateSqlCredentialStatus();
            Status.Text = DesktopLanguage.Text("UiCredentialsSavedInWindowsClickSaveJob");
        }
    }
}
