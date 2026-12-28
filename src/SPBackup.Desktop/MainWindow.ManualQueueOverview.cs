using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private readonly HashSet<Guid> manualReceiptWarnings = [];
    private readonly HashSet<Guid> acceptedManualRequests = [];

    private void UpdateManualQueueOverview()
    {
        if (ManualQueuePanel is null) return;
        var background = backgroundManualRuns.Values.Where(request => request.SessionId == backgroundState?.SessionId).ToArray();
        var count = localManualRuns.Count + background.Length;
        var restoring = BackgroundManualSessionLive && !BackgroundAcceptsManualRuns;
        ManualQueuePanel.Visibility = count > 0 || restoring ? Visibility.Visible : Visibility.Collapsed;
        ManualQueuePanel.Header = restoring ? DesktopLanguage.Text("UiCheckingManualQueue") : string.Format(DesktopLanguage.Text("UiManualRuns2"), count);
        string Name(Guid id) => jobs.FirstOrDefault(job => job.Id == id)?.Name ?? DesktopLanguage.Text("UiJobUnavailableInCurrentList");
        var lines = new List<string>();
        if (restoring) lines.Add(DesktopLanguage.Text("UiRecoveringAgentAcknowledgmentsRetryUnavailableForNow"));
        foreach (var id in localManualRuns.Keys.Take(20))
            lines.Add(Name(id) + (activeJobId == id ? (" " + DesktopLanguage.Text("UiRunningInApp")) : (" " + DesktopLanguage.Text("UiQueuedInApp"))));
        foreach (var request in background.Take(Math.Max(0, 20 - lines.Count)))
            lines.Add(Name(request.JobId) + (manualReceiptWarnings.Contains(request.RequestId)
                ? (" " + DesktopLanguage.Text("UiAcknowledgmentUnavailableCheckHistoryBeforeRetrying"))
                : acceptedManualRequests.Contains(request.RequestId) ? (" " + DesktopLanguage.Text("UiAcceptedByAgentAwaitingResult"))
                : (" " + DesktopLanguage.Text("UiSentToAgentAwaitingConfirmation"))));
        if (count > 20) lines.Add((DesktopLanguage.Text("UiShowingFirst20RequestsTotal") + " ") + count + ".");
        lines.Add(DesktopLanguage.Text("UiOnlyManualRequestsKnownToThisWindow"));
        ManualQueueDetails.Text = string.Join("\n", lines);
    }
}
