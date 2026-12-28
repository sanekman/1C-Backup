using System.Windows;

namespace SPBackup.Desktop;

internal static class SqlCertificateWarning
{
    internal static bool Confirm(Window owner, bool optionalEncryption = false) => MessageBox.Show(owner,
        (optionalEncryption ? (DesktopLanguage.Text("UiIfTheServerRequiresEncryptionSpBackup") + " ")
            : (DesktopLanguage.Text("UiConnectionStaysEncryptedSpBackupCannotVerify") + " "))
        + (DesktopLanguage.Text("UiThisPermitsServersUsingSelfSignedOr") + "\n\n")
        + (DesktopLanguage.Text("UiAnImpersonatedServerCouldExposeDataAnd") + " ")
        + (DesktopLanguage.Text("UiOnlyEnableThisForAKnownServer") + "\n\n")
        + DesktopLanguage.Text("UiAllowConnectionsWithoutCertificateValidationForThis"),
        DesktopLanguage.Text("UiSqlServerDisableCertificateValidation"), MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    internal static bool ConfirmOptionalEncryption(Window owner) => MessageBox.Show(owner,
        (DesktopLanguage.Text("UiIfSqlServerAllowsUnencryptedConnectionsJob") + " ") +
        DesktopLanguage.Text("UiEncryptionWillBeUsedIfRequiredBy"),
        DesktopLanguage.Text("UiSqlServerServerControlledEncryption"), MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
