using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private int postgresToolSearchGeneration;
    internal Func<IReadOnlyList<PostgreSqlToolInstallation>>? PostgreSqlToolsDiscoveryOverride { get; set; }

    private void ResetPostgreSqlTools()
    {
        ++postgresToolSearchGeneration;
        FindPostgreSqlToolsButton.IsEnabled = true;
        PostgreSqlToolsPicker.ItemsSource = null;
        PostgreSqlToolsPicker.Visibility = Visibility.Collapsed;
        PostgreSqlManualTools.IsExpanded = false;
        PostgreSqlToolsStatus.Text = DesktopLanguage.Text("UiFindInstalledToolsOrSelectFilesManually");
    }

    private async void FindPostgreSqlTools_Click(object sender, RoutedEventArgs e)
    {
        var generation = ++postgresToolSearchGeneration;
        var dump = PgDumpPath.Text; var restore = PgRestorePath.Text;
        FindPostgreSqlToolsButton.IsEnabled = false;
        PostgreSqlToolsStatus.Text = DesktopLanguage.Text("UiLookingForPostgresqlOnThisPc");
        try
        {
            Func<IReadOnlyList<PostgreSqlToolInstallation>> discover = PostgreSqlToolsDiscoveryOverride ?? PostgreSqlToolDiscovery.FindInstalledOnWindows;
            var installations = await Task.Run(discover);
            if (generation != postgresToolSearchGeneration || !editorOpen || Kind.SelectedItem is not DatabaseKind.PostgreSql) return;
            if (wizardStep != 0)
            {
                PostgreSqlToolsStatus.Text = DesktopLanguage.Text("UiSearchFinishedAfterYouChangedStepsPaths");
                return;
            }
            if (dump != PgDumpPath.Text || restore != PgRestorePath.Text)
            {
                PostgreSqlToolsStatus.Text = DesktopLanguage.Text("UiPathsEditedDuringSearchYourValuesWere");
                return;
            }
            PostgreSqlToolsPicker.ItemsSource = installations;
            PostgreSqlToolsPicker.Visibility = installations.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (installations.Count == 0)
            {
                PostgreSqlToolsStatus.Text = DesktopLanguage.Text("UiToolsNotFoundInstallPostgresqlClientTools");
                return;
            }
            PostgreSqlToolsPicker.SelectedIndex = 0;
        }
        catch (Exception error)
        {
            if (generation == postgresToolSearchGeneration)
                PostgreSqlToolsStatus.Text = (DesktopLanguage.Text("UiCouldNotFindTools") + " ") + error.Message + (" " + DesktopLanguage.Text("UiSelectFilesManuallyBelow"));
        }
        finally { if (generation == postgresToolSearchGeneration) FindPostgreSqlToolsButton.IsEnabled = true; }
    }

    private void PostgreSqlTools_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PostgreSqlToolsPicker.SelectedItem is not PostgreSqlToolInstallation installation) return;
        PgDumpPath.Text = installation.PgDumpPath; PgRestorePath.Text = installation.PgRestorePath;
        PostgreSqlToolsStatus.Text = (DesktopLanguage.Text("UiSelectedTools") + " ") + installation.Directory
            + DesktopLanguage.Text("UiUseAVersionAtLeastAsRecent")
            + (installation.HasPsql ? "" : (" " + DesktopLanguage.Text("UiCheckSourceAlsoRequiresPsqlExeIn")));
    }
}
