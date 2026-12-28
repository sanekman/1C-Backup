using SPBackup.Core;

namespace SPBackup.Desktop;

internal static class RunDiagnosis
{
    internal static bool Recovered(BackupRun run) => run.Status is (BackupRunStatus.PartiallySucceeded or BackupRunStatus.Failed or BackupRunStatus.Interrupted)
        && run.Destinations is { Count: > 0 } targets && targets.All(t => t.Record is not null)
        && targets.Any(t => t.RedeliveredUtc.HasValue);

    internal static string Explain(BackupRun run)
    {
        if (Recovered(run)) return DesktopLanguage.Text("UiRedeliveryCompleteAllDestinationsConfirmedOriginalError")
            + (run.Backup?.FileSnapshot?.IsIncomplete == true ? (" " + DesktopLanguage.Text("UiWarningSourceBackupContainsOmissions")) : "");
        if (run.Status == BackupRunStatus.Running) return "";
        var advice = new List<string>();
        if (run.Backup?.FileSnapshot?.IsIncomplete == true)
            advice.Add(DesktopLanguage.Text("UiFilesSkippedCheckTheListCloseAffected"));
        if (run.Issues is { } issues)
        {
            foreach (var issue in issues)
            {
                var message = issue.Code switch
                {
                    "DiskFull" => DesktopLanguage.Text("UiInsufficientSpaceCheckQuotaWorkingFolderAnd"),
                    "NetworkLogonFailed" => DesktopLanguage.Text("UiNetworkLoginRejectedUpdateCredentialsAndVerify"),
                    "NetworkCredentialConflict" => DesktopLanguage.Text("UiAnotherConnectionToThisServerExistsUse"),
                    "AccessDenied" => DesktopLanguage.Text("UiAccessDeniedCheckReadAccessToSource"),
                    "FileBusy" => DesktopLanguage.Text("UiFileInUseCloseItAndRetry"),
                    "FileNotFound" => DesktopLanguage.Text("UiFileOrFolderMissingCheckPathAnd"),
                    "NetworkUnavailable" or "Timeout" => DesktopLanguage.Text("UiCheckHostAndShareAvailabilityFromThe"),
                    "TlsFailed" => DesktopLanguage.Text("UiCheckServerNameCertificateExpirationAndIssuer"),
                    "HttpFailed" => DesktopLanguage.Text("UiCheckServerAddressAndAccountPermissionsAgainst"),
                    "RetentionFailed" => DesktopLanguage.Text("UiCleanupIncompleteCheckDeletePermissionsAndChain"),
                    _ => null
                };
                if (message is null) continue;
                var prefix = issue.DestinationIndex is int i ? (string.Format(DesktopLanguage.Text("UiStorage4"), i+1) + " ") : "";
                if (issue.NativeCode is int code) prefix += (string.Format(DesktopLanguage.Text("UiCode"), code) + " ");
                advice.Add(prefix + message);
            }
        }
        if (run.CanRetryDelivery && run.Status != BackupRunStatus.PartiallySucceeded)
            advice.Add(DesktopLanguage.Text("UiRetryDeliveryFromRunHistoryAfterChecking"));
        if (advice.Count == 0 && run.Status == BackupRunStatus.Failed)
            advice.Add(DesktopLanguage.Text("UiNewBackupUnconfirmedCheckSourceAndStorage"));
        if (run.Status == BackupRunStatus.PartiallySucceeded)
            advice.Add(run.Configuration is null
                ? DesktopLanguage.Text("UiSomeDeliveriesUnconfirmedFixTheIssueAnd")
                : DesktopLanguage.Text("UiSomeDeliveriesUnconfirmedCheckDestinationsAndAccess"));
        if (advice.Count == 0) return "";
        return (run.Status == BackupRunStatus.Failed ? (DesktopLanguage.Text("UiError3") + " ") : (DesktopLanguage.Text("UiWarning") + " ")) + string.Join("\n", advice.Distinct());
    }
}
