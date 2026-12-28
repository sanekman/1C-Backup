using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class NotificationsWindow
{
    private readonly BackupNotificationQueue queue;
    private bool queueBusy;
    private int offset, total;

    private async void Page_Click(object sender, RoutedEventArgs e)
    {
        if (queueBusy) return;
        offset = Math.Max(0, offset + (sender == NextPage ? 1 : -1) * BackupNotificationQueue.PageSize);
        await RefreshQueueAsync();
    }

    private sealed record DeliveryRow(NotificationQueueEntry Entry)
    {
        public string Channel => Entry.Provider switch { NotificationProvider.Telegram => "Telegram", NotificationProvider.Max => "MAX", _ => DesktopLanguage.Text("UiPreviousChannel") };
        public string Run => Entry.RunId.ToString("N")[..8];
        public string State => Entry.State switch
        {
            NotificationDeliveryState.Pending => DesktopLanguage.Text("UiPendingDelivery"),
            NotificationDeliveryState.Sending => DesktopLanguage.Text("UiSending"),
            NotificationDeliveryState.Retry => DesktopLanguage.Text("UiAwaitingRetry"),
            NotificationDeliveryState.Unknown => DesktopLanguage.Text("UiOutcomeUnknown"),
            NotificationDeliveryState.Blocked => DesktopLanguage.Text("UiActionRequired"),
            NotificationDeliveryState.Accepted => DesktopLanguage.Text("UiAcceptedByService"),
            NotificationDeliveryState.Expired => DesktopLanguage.Text("UiExpired"),
            _ => DesktopLanguage.Text("UiCanceled")
        };
        public string Timestamp => Entry.AcceptedUtc is { } accepted ? string.Format(DesktopLanguage.Text("UiAccepted"), accepted.ToLocalTime())
            : Entry.State == NotificationDeliveryState.Retry && Entry.NextAttemptUtc is { } next ? string.Format(DesktopLanguage.Text("UiRetry2"), next.ToLocalTime())
            : string.Format(DesktopLanguage.Text("UiRunFinished"), Entry.FinishedUtc.ToLocalTime());
    }

    private async void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, WorkspaceTabs) || !IsLoaded) return;
        Result.Text = "";
        Save.Visibility = WorkspaceTabs.SelectedItem == QueueTab ? Visibility.Collapsed : Visibility.Visible;
        if (WorkspaceTabs.SelectedItem == QueueTab) await RefreshQueueAsync();
    }

    private async void RefreshQueue_Click(object sender, RoutedEventArgs e) => await RefreshQueueAsync();

    private async Task RefreshQueueAsync()
    {
        if (queueBusy) return;
        queueBusy = true;
        UpdateQueueControls();
        try { await LoadQueueAsync(); }
        catch (Exception) { QueueCount.Text = DesktopLanguage.Text("UiCannotReadQueueCheckProfileAccessAnd"); DeliveryGrid.ItemsSource = null; }
        finally { queueBusy = false; UpdateQueueControls(); }
    }

    private async Task LoadQueueAsync()
    {
        var previous = (DeliveryGrid.SelectedItem as DeliveryRow)?.Entry;
        var view = await queue.ViewPageAsync(offset);
        if (offset > 0 && view.Entries.Count == 0)
        {
            offset = 0;
            view = await queue.ViewAsync();
        }
        total = view.Total;
        var rows = view.Entries.Select(entry => new DeliveryRow(entry)).ToArray();
        DeliveryGrid.ItemsSource = rows;
        DeliveryGrid.SelectedItem = rows.FirstOrDefault(row => row.Entry.ChannelId == previous?.ChannelId && row.Entry.RunId == previous?.RunId);
        QueueCount.Text = rows.Length == 0 ? DesktopLanguage.Text("UiQueueEmpty2") : string.Format(DesktopLanguage.Text("UiPendingDeliveriesShowingOf"), view.Outstanding, offset + 1, offset + rows.Length, total);
    }

    private void DeliveryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQueueControls();

    private void UpdateQueueControls()
    {
        var selected = (DeliveryGrid.SelectedItem as DeliveryRow)?.Entry;
        PreviousPage.IsEnabled = !queueBusy && offset > 0;
        NextPage.IsEnabled = !queueBusy && offset + BackupNotificationQueue.PageSize < total;
        RefreshQueue.IsEnabled = !queueBusy;
        RetryDelivery.IsEnabled = !queueBusy && selected?.CanRetry == true;
        CancelDelivery.IsEnabled = !queueBusy && selected?.CanCancel == true;
        QueueDetail.Text = selected?.Failure is { } failure ? new NotificationSendException(failure).Message : "";
    }

    private async void RetryDelivery_Click(object sender, RoutedEventArgs e) => await ChangeDeliveryAsync(retry: true);
    private async void CancelDelivery_Click(object sender, RoutedEventArgs e) => await ChangeDeliveryAsync(retry: false);

    private async Task ChangeDeliveryAsync(bool retry)
    {
        if (queueBusy || DeliveryGrid.SelectedItem is not DeliveryRow row) return;
        if ((!retry || row.Entry.State == NotificationDeliveryState.Unknown)
            && MessageBox.Show(this, retry ? DesktopLanguage.Text("UiMessageMayAlreadyHaveBeenAcceptedRetry")
                : DesktopLanguage.Text("UiCancelSelectedDelivery"), DesktopLanguage.Text("UiNotificationsLabel"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        queueBusy = true;
        UpdateQueueControls();
        try
        {
            if (retry) await queue.RetryAsync(row.Entry.ChannelId, row.Entry.RunId);
            else await queue.CancelAsync(row.Entry.ChannelId, row.Entry.RunId);
            await LoadQueueAsync();
            Result.Text = retry ? DesktopLanguage.Text("UiSelectedDeliveryQueuedForRetry") : DesktopLanguage.Text("UiSelectedDeliveryCanceled");
        }
        catch (InvalidOperationException error) { Result.Text = error.Message; }
        catch (Exception) { Result.Text = DesktopLanguage.Text("UiCannotChangeDeliveryCheckQueueAccessAnd"); }
        finally { queueBusy = false; UpdateQueueControls(); }
    }
}
