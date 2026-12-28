using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private string? sqlCredentialKey, sqlCredentialServer, sqlUsername;
    private bool sqlCredentialsChanged;
    private string? SqlCredentialForServer => string.Equals(sqlCredentialServer, SqlBackupServer.Text.Trim(),
        StringComparison.OrdinalIgnoreCase) ? sqlCredentialKey : null;
    internal Action<FtpCredentialsWindow>? SqlCredentialsDialogOpened { get; set; }
    private SqlServerAuthentication SelectedSqlAuthentication => SqlAuthenticationPicker.SelectedValue is SqlServerAuthentication authentication
        ? authentication : SqlServerAuthentication.Windows;

    private SqlServerBackupSettings ReadSqlSettings(int timeout) => new()
    {
        Server = SqlBackupServer.Text.Trim(), ServerBackupDirectory = SqlServerDirectory.Text.Trim(),
        AgentReadDirectory = SqlAgentDirectory.Text.Trim(), TimeoutMinutes = timeout,
        TrustServerCertificate = SqlTrustServerCertificate.IsChecked == true,
        AllowUnencryptedConnection = SqlAllowUnencrypted.IsChecked == true,
        Authentication = SelectedSqlAuthentication,
        CredentialKey = SelectedSqlAuthentication == SqlServerAuthentication.SqlServer ? SqlCredentialForServer : null
    };

    private void SqlAllowUnencrypted_Click(object sender, RoutedEventArgs e)
    {
        if (SqlAllowUnencrypted.IsChecked == true && !SqlCertificateWarning.ConfirmOptionalEncryption(this))
            SqlAllowUnencrypted.IsChecked = false;
        EditorFieldChanged(sender, e);
    }

    private void SqlTrustServerCertificate_Click(object sender, RoutedEventArgs e)
    {
        if (SqlTrustServerCertificate.IsChecked == true && !SqlCertificateWarning.Confirm(this, SqlAllowUnencrypted.IsChecked == true))
            SqlTrustServerCertificate.IsChecked = false;
        EditorFieldChanged(sender, e);
    }

    private void SqlAuthentication_Changed(object sender, RoutedEventArgs e)
    {
        if (SqlCredentialsPanel is null) return;
        SqlCredentialsPanel.Visibility = SelectedSqlAuthentication == SqlServerAuthentication.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        UpdateSqlCredentialStatus();
        EditorFieldChanged(sender, e);
    }

    private void SqlServer_Changed(object sender, RoutedEventArgs e)
    {
        UpdateSqlCredentialStatus();
        EditorFieldChanged(sender, e);
    }

    private void UpdateSqlCredentialStatus()
    {
        if (SqlCredentialStatus is null || SqlAuthenticationHelp is null || SqlBackupServer is null) return;
        UpdateSqlAuthenticationHelp();
        var available = SqlCredentialForServer is not null;
        SqlCredentialsButton.Content = available ? DesktopLanguage.Text("UiWizardChangeFtp") : DesktopLanguage.Text("UiSetMsSqlCredentials");
        var account = sqlUsername is null ? "" : (string.Format(DesktopLanguage.Text("UiSqlServerLogin"), sqlUsername) + " ");
        SqlCredentialStatus.Text = available
            ? account + (sqlCredentialsChanged ? DesktopLanguage.Text("UiCredentialsChangedInDraft2") : DesktopLanguage.Text("UiPasswordSavedCheckSourceAfterSavingThe"))
            : sqlCredentialKey is not null ? DesktopLanguage.Text("UiServerChangedSetCredentialsForTheNew")
            : DesktopLanguage.Text("UiNoCredentialsYet");
    }

    private void UpdateSqlAuthenticationHelp()
    {
        if (SqlAuthenticationHelp is null) return;
        SqlAuthenticationHelp.Text = SelectedSqlAuthentication == SqlServerAuthentication.SqlServer
            ? DesktopLanguage.Text("UiThisServerUsesASqlServerAccount")
            : (string.Format(DesktopLanguage.Text("UiDesktopAndBackgroundAgentRunsUse"), Environment.UserDomainName, Environment.UserName) + " ")
                + (serviceExecutionAccount is { Length: > 0 } account ? string.Format(DesktopLanguage.Text("UiServiceAccount"), account)
                    : DesktopLanguage.Text("UiSetTheServiceAccountUnderSettingsBackground"))
                + (" " + DesktopLanguage.Text("UiTheReportIdentifiesTheActualAccountUsed"));
    }

    private void SqlCredentials_Click(object sender, RoutedEventArgs e)
    {
        var server = SqlBackupServer.Text.Trim();
        var error = server.Length == 0 ? DesktopLanguage.Text("UiEnterASqlServerHostOrInstance")
            : BackupSetupGuidance.DatabaseServerError(DatabaseKind.SqlServer, server);
        if (error is not null)
        {
            RejectWizard(error, 0, SqlBackupServer);
            return;
        }
        var key = Guid.NewGuid().ToString("N");
        var store = new WindowsSqlServerCredentialStore();
        var dialog = new FtpCredentialsWindow(key, store.Save, DesktopLanguage.Text("UiMsSqlCredentials")) { Owner = this };
        dialog.DescribeJobDraft((DesktopLanguage.Text("UiSqlServerHost") + " ") + server, SqlCredentialForServer is null ? null : sqlUsername, DesktopLanguage.Text("UiSqlServerUsername"),
            DesktopLanguage.Text("UiPasswordStoredInWindowsSaveTheJob"));
        SqlCredentialsDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() == true)
        {
            sqlCredentialKey = key;
            sqlCredentialServer = server;
            sqlUsername = store.TryReadUsername(key);
            sqlCredentialsChanged = true;
            UpdateSqlCredentialStatus();
            EditorFieldChanged(sender, e);
        }
    }
}
