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
                var result = await ExerciseSqlOutage(server, job, managed, control, directory, output);
                Console.WriteLine(JsonSerializer.Serialize(result));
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

    private static async Task<object> ExerciseSqlOutage(ManagedServer server, BackupJob job, ManagedAgentProfile managed,
        LocalAgentControlStore control, string directory, string output)
    {
        var session = (await control.ReadAsync())!.SessionId;
        var history = new BackupRunHistory(Path.Combine(directory, "runs.json"));
        var catalog = new BackupCatalog(managed.CatalogPath);
        async Task<BackupRun> Execute(BackupRunStatus expected)
        {
            var command = new RemoteRunCommand(Guid.NewGuid(), job.Id, 1, DateTimeOffset.UtcNow.AddMinutes(5));
            server.Command = command;
            await Wait(() => Task.FromResult(server.CommandResult is { Terminal: true } r && r.CommandId == command.CommandId),
                $"Remote SQL command timed out awaiting {expected}.", 240);
            var receipt = server.CommandResult!;
            var run = (await history.ReadAsync()).Single(r => r.RunId == receipt.RunId && r.JobId == job.Id);
            Require(receipt.Status == expected.ToString() && run.Status == expected && run.FinishedUtc != null,
                $"Remote SQL failed: expected {expected}, received {receipt.Status}/{run.Status}. " + run.Error);
            await Wait(() => Task.FromResult(server.ReportedRuns.TryGetValue(run.RunId, out var report)
                && report.JobId == job.Id && report.ConfigurationRevision == 1 && report.Status == expected.ToString()),
                $"Missing {expected} report for this run.", 120);
            Require((await control.ReadAsync())?.SessionId == session, "Agent restarted during the outage test.");
            return run;
        }

        // The host acknowledges only after the other guest has confirmed its SQL service state.
        async Task Transition(string phase)
        {
            var marker = Path.Combine(output, phase);
            using (new FileStream(marker + ".request", FileMode.CreateNew, FileAccess.Write)) { }
            await Wait(() => Task.FromResult(File.Exists(marker + ".ready")), $"Missing SQL {phase} acknowledgement.", 210);
        }

        static async Task<string> Hash(string path)
        {
            await using var file = File.OpenRead(path);
            Require(file.Length > 0, "Empty SQL backup.");
            return Convert.ToHexString(await SHA256.HashDataAsync(file));
        }

        string LocalPath(BackupRecord copy, BackupRun run)
        {
            var path = Path.GetFullPath(copy.Backup.Location);
            Require(copy.JobId == job.Id && run.Backup?.Location == copy.Backup.Location
                && path.StartsWith(job.DestinationDirectory + "\\", StringComparison.OrdinalIgnoreCase),
                "The run has no matching delivered local BAK.");
            return path;
        }

        var baseline = await Execute(BackupRunStatus.Succeeded);
        var first = (await catalog.ReadAsync()).Single();
        var firstPath = LocalPath(first, baseline);
        var firstHash = await Hash(firstPath);
        await Transition("offline");
        var failed = await Execute(BackupRunStatus.Failed);
        Require(failed.Backup == null && !string.IsNullOrWhiteSpace(failed.Error)
            && failed.Issues?.Any(i => i.Stage == "Source" && i.Severity == "Error") == true,
            "Missing source failure while SQL was stopped.");
        Require((await catalog.ReadAsync()).Single().Id == first.Id && await Hash(firstPath) == firstHash
            && Directory.EnumerateFiles(job.DestinationDirectory, "*.bak", SearchOption.AllDirectories).Single()
                .Equals(firstPath, StringComparison.OrdinalIgnoreCase),
            "SQL outage changed the previous copy or delivered an unexpected BAK.");

        await Transition("online");
        var recovered = await Execute(BackupRunStatus.Succeeded);
        var copies = await catalog.ReadAsync();
        Require(copies.Count == 2 && copies.Any(c => c.Id == first.Id) && await Hash(firstPath) == firstHash,
            "Recovery did not preserve the previous backup.");
        var path = LocalPath(copies.Single(c => c.Id != first.Id), recovered);
        var sha256 = await Hash(path);
        Require(sha256 != firstHash && (await history.ReadAsync()).Count(r => r.JobId == job.Id) == 3,
            "SQL recovery reused an old backup or replayed a command.");
        File.Copy(path, Path.Combine(output, "delivered.bak"));
        return new { baseline = baseline.RunId, failed = failed.RunId, recovered.RunId, job.Id, firstHash, sha256 };
    }
}
