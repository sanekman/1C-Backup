using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using SPBackup.Core;
using SPBackup.Core.Monitoring;

internal static partial class Program
{
    private static async Task<int> VerifyRemoteSql(string executable, string output)
    {
        try { return await RunRemoteSql(executable, output); }
        catch (Exception error)
        {
            // Report only the exception type, numeric status and probe location.
            var frames = new System.Diagnostics.StackTrace(error, true).GetFrames()
                .Where(frame => frame.GetFileName() != null)
                .Select(frame => Path.GetFileName(frame.GetFileName()) + ":" + frame.GetFileLineNumber()).Take(6);
            Console.Error.WriteLine(JsonSerializer.Serialize(new { type = error.GetType().Name, error.HResult, frames,
                category = new[] { "certificate", "login failed", "network", "timeout", "plan not accepted", "denied",
                    "untrusted", "path", "SQL failed", "сертификат", "доступ", "вход", "сетев", "пароль", "пользовател", "подключ", "путь" }
                    .Where(term => error.Message.Contains(term, StringComparison.OrdinalIgnoreCase)) }));
            return 1;
        }
    }

    private static async Task<int> RunRemoteSql(string executable, string output)
    {
        const string account = "SPBService";
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OneCBackup");
        Require(Environment.MachineName == "SPB-AGENT" && output == @"C:\SPBLab\results"
            && File.Exists(@"C:\SPBLab\ready.json") && !Directory.Exists(directory)
            && WindowsAgentService.QueryInfo() is null, "Requires the disposable two-node VM.");
        var password = await Console.In.ReadToEndAsync();
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var selected = WindowsServiceAccounts.Resolve(account);
        var folder = Directory.CreateDirectory(directory);
        var acl = folder.GetAccessControl();
        acl.SetOwner(new SecurityIdentifier(sid));
        folder.SetAccessControl(acl);
        var profile = new WindowsServiceProfile(sid, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) { ServiceSid = selected.Sid };
        await profile.SaveAsync(directory);
        await using var server = new ManagedServer();
        await server.Start();
        var job = new BackupJob
        {
            Name = "Remote SQL via SMB", Kind = DatabaseKind.SqlServer, Source = "LabSource",
            ScheduleKind = ScheduleKind.Manual, Enabled = false, DestinationDirectory = Path.Combine(directory, "store"),
            SqlServer = new() { Server = "tcp:SPB-SQL,1433", ServerBackupDirectory = @"C:\LabSql\stage",
                AgentReadDirectory = @"\\SPB-SQL\LabStage", TimeoutMinutes = 3 }
        };
        server.Job = job;
        server.Online = true;
        var key = "remote-sql-" + Guid.NewGuid().ToString("N");
        var settings = new AgentSettings { Mode = AgentMode.Managed, AgentId = server.AgentId,
            ServerAddress = server.Address, CredentialKey = key, SyncIntervalSeconds = 15 };
        var connection = new ServerMonitoringSettings(server.Address, server.AgentId, key, server.Pin);
        var managed = new ManagedAgentProfile(directory, settings, connection);
        await new AgentSettingsStore(Path.Combine(directory, "agent.json")).SaveAsync(settings);
        await ServerMonitoringDispatcher.SaveSettingsAsync(directory, connection);
        var credentials = new WindowsFtpCredentialStore();
        WindowsFtpCredentialStore.SetServiceCache(new(directory, sid, selected.Sid));
        try
        {
            credentials.Save(key, "agent", server.Token);
            await credentials.ExportForServiceAsync(key);
            WindowsAgentService.Install(executable, directory, selected.Name, sid, password);
            try
            {
                await WaitService(4);
                var control = new LocalAgentControlStore(directory);
                await Wait(async () => server.Accepted && (await control.ReadAsync())?.ConfigurationRevision == 1,
                    "Remote SQL plan not accepted.", 120);
                var command = new RemoteRunCommand(Guid.NewGuid(), job.Id, 1, DateTimeOffset.UtcNow.AddMinutes(5));
                server.Command = command;
                await Wait(() => Task.FromResult(server.CommandResult is { Terminal: true } r && r.CommandId == command.CommandId),
                    "Remote SQL command timed out.", 240);
                var receipt = server.CommandResult!;
                var run = (await new BackupRunHistory(Path.Combine(directory, "runs.json")).ReadAsync())
                    .Single(r => r.RunId == receipt.RunId && r.JobId == job.Id);
                Require(receipt.Status == "Succeeded" && run.Status == BackupRunStatus.Succeeded,
                    "Remote SQL failed: " + run.Error);
                await Wait(() => Task.FromResult(Interlocked.Read(ref server.ReportedRevision) == 1), "Missing run report.");
                var copy = (await new BackupCatalog(managed.CatalogPath).ReadAsync()).Single(c => c.JobId == job.Id);
                var path = Path.GetFullPath(copy.Backup.Location);
                Require(path.StartsWith(job.DestinationDirectory + "\\", StringComparison.OrdinalIgnoreCase)
                    && new FileInfo(path).Length > 0, "No local delivered backup.");
                File.Copy(path, Path.Combine(output, "delivered.bak"));
                await using var file = File.OpenRead(path);
                Console.WriteLine(JsonSerializer.Serialize(new { run.RunId, job.Id, sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file)) }));
            }
            finally
            {
                if (WindowsAgentService.QueryInfo()?.State == 4) { WindowsAgentService.Stop(executable, directory); await WaitService(1); }
                WindowsAgentService.Remove(executable, directory);
            }
        }
        finally
        {
            credentials.Delete(key);
            WindowsFtpCredentialStore.SetServiceCache(null);
        }
        return 0;
    }
}
