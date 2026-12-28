using System.IO;
using SPBackup.Core;

namespace SPBackup.Desktop;

public sealed record BackupCopyRow(BackupRecord Record, string JobName,
    BackupVerificationEntry? Verification = null, bool VerificationUnavailable = false)
{
    internal static string IncompleteWarning => DesktopLanguage.Text("UiIncompleteBackupSomeCurrentFilesWereSkipped");
    private BackupVerificationEntry? CurrentCheck => Verification is not null && Verification.Matches(Record) ? Verification : null;
    public string CheckSummary => VerificationUnavailable ? DesktopLanguage.Text("UiNoData") : CurrentCheck is not { } check ? DesktopLanguage.Text("UiUnchecked")
        : (check.Outcome switch { BackupVerificationOutcome.Verified when Record.Backup.FileSnapshot?.IsIncomplete == true => DesktopLanguage.Text("UiFilesSkipped"),
                BackupVerificationOutcome.Verified => DesktopLanguage.Text("UiSuccess"), BackupVerificationOutcome.Failed => DesktopLanguage.Text("UiError"), _ => DesktopLanguage.Text("UiCancel") })
            + " · " + check.CheckedUtc.ToLocalTime().ToString("dd.MM HH:mm");
    public StatusTone CheckTone => VerificationUnavailable ? StatusTone.Warning : CurrentCheck?.Outcome switch
    { BackupVerificationOutcome.Verified when Record.Backup.FileSnapshot?.IsIncomplete == true => StatusTone.Warning,
        BackupVerificationOutcome.Verified => StatusTone.Success, BackupVerificationOutcome.Failed => StatusTone.Error, _ => StatusTone.Neutral };
    public string CheckHelp => VerificationUnavailable ? DesktopLanguage.Text("UiCouldNotReadSavedVerificationResultsYou")
        : CurrentCheck is not { } check ? DesktopLanguage.Text("UiThisBackupHasNotBeenManuallyVerified")
        : (string.Format(DesktopLanguage.Text("UiLastCheck2"), check.CheckedUtc.ToLocalTime()) + "\n")
            + (check.Origin == BackupVerificationOrigin.Manual ? DesktopLanguage.Text("UiSelectedBackupCheck") : DesktopLanguage.Text("UiLatestBackupsCheck"))
            + "\n" + (check.Outcome == BackupVerificationOutcome.Verified ? DesktopLanguage.Text("UiSizeAndSha256MatchTheCatalog")
                : check.Outcome == BackupVerificationOutcome.Cancelled ? DesktopLanguage.Text("UiVerificationCanceledIntegrityRemainsUnconfirmed") : (DesktopLanguage.Text("UiVerificationFailedDetails") + " ") + check.Error)
            + (Record.Backup.FileSnapshot?.IsIncomplete == true ? "\n" + IncompleteWarning : "")
            + ("\n" + DesktopLanguage.Text("UiThisResultAppliesAtTheTimeShown"));
    public string CompactStorage => (StorageCategory switch { "google" => "Google Drive", "ftp" => Location.StartsWith("ftps:", StringComparison.OrdinalIgnoreCase) ? "FTPS" : "FTP", "network" => DesktopLanguage.Text("UiWizardNetworkShort"), _ => DesktopLanguage.Text("UiWizardDriveShort") }) + " · " + SizeDescription
        + (Record.Backup.FileSnapshot?.IsIncomplete == true ? (" " + DesktopLanguage.Text("UiIncomplete")) : "");
    public string StorageHelp => (Record.Backup.FileSnapshot?.IsIncomplete == true ? (DesktopLanguage.Text("UiIncompleteBackupPartOfTheSourceWas") + "\n") : "")
        + StorageDescription + " · " + SizeDescription + "\n" + DisplayLocation;
    public DateTimeOffset CompletedUtc => Record.CompletedUtc;
    public string Location => Record.Backup.Location;
    public string DisplayLocation => StorageCategory == "google" ? "Google Drive · " + (Record.Backup.OriginalFileName ?? DesktopLanguage.Text("UiBackup2")) : Location;
    public string EncryptionDescription => Record.Backup.ArchivePasswordKey is null ? DesktopLanguage.Text("UiNoPassword") : "ZIP AES-256";
    public string Sha256 => Record.Backup.Sha256;
    public string SizeDescription => Record.Backup.Length switch
    {
        >= 1024L * 1024 * 1024 => string.Format(DesktopLanguage.Text("UiGb"), Record.Backup.Length / (1024d * 1024 * 1024)),
        >= 1024L * 1024 => string.Format(DesktopLanguage.Text("UiMb"), Record.Backup.Length / (1024d * 1024)),
        >= 1024 => string.Format(DesktopLanguage.Text("UiKb"), Record.Backup.Length / 1024d),
        _ => string.Format(DesktopLanguage.Text("UiB"), Record.Backup.Length)
    };
    public string StorageCategory => Record.StorageIdentity.StartsWith("ftp", StringComparison.OrdinalIgnoreCase)
        ? "ftp" : Record.StorageIdentity.StartsWith("GoogleDrive:", StringComparison.Ordinal) ? "google" : Record.StorageIdentity.StartsWith("NetworkShare:", StringComparison.Ordinal) ? "network" : "local";
    public string StorageDescription => StorageCategory switch
    { "google" => "Google Drive", "ftp" => "FTP / FTPS", "network" => DesktopLanguage.Text("UiNetworkShare"), _ => DesktopLanguage.Text("UiWizardDisk") };
    public bool CanOpenDirectory => Path.IsPathFullyQualified(Location) &&
        !Location.StartsWith("ftp", StringComparison.OrdinalIgnoreCase);
}
