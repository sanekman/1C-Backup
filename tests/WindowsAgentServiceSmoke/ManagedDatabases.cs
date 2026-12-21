using Microsoft.Data.SqlClient;
using Microsoft.Win32;
using SPBackup.Core;
using SPBackup.Core.Monitoring;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

internal static partial class Program
{
    private static async Task VerifyManagedDatabases(ManagedServer server, ManagedAgentProfile profile,
        string executable, string directory, string root, string account, string serviceSid,
        PostgreSqlFixture postgres, BackupJob local, string archiveKey, List<string> checks, Func<Task> stop)
    {
        var instance = File.ReadAllText(Path.Combine(root, "owned-stand.marker")).Trim();
        Require(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
            && Regex.IsMatch(instance, "^SPB[0-9a-f]{8}$")
            && Regex.IsMatch(account, @"^[^\\]+\\ocb[0-9a-f]{12}$"), "Expected a disposable local SQL stand and service account.");
        var history = new BackupRunHistory(Path.Combine(directory, "runs.json"));
        var control = new LocalAgentControlStore(directory);
        async Task<BackupRecord> Execute(BackupJob job)
        {
            server.Command = null;
            server.CommandResult = null;
            server.Accepted = false;
            server.Job = job;
            var revision = ++server.Revision;
            WindowsAgentService.Start(executable, directory);
            await WaitService(4);
            try
            {
                await Wait(async () => server.Accepted && (await control.ReadAsync())?.ConfigurationRevision == revision,
                    $"SCM did not accept {job.Kind} revision {revision}.");
                var command = new RemoteRunCommand(Guid.NewGuid(), job.Id, revision, DateTimeOffset.UtcNow.AddMinutes(5));
                server.Command = command;
                await Wait(() => Task.FromResult(server.CommandResult is { Terminal: true } result && result.CommandId == command.CommandId),
                    $"Missing {job.Kind} command result.", 180);
                var receipt = server.CommandResult!;
                var run = (await history.ReadAsync()).SingleOrDefault(r => r.RunId == receipt.RunId && r.JobId == job.Id);
                if (job.Kind == DatabaseKind.PostgreSql && run?.Status == BackupRunStatus.Failed)
                {
                    var log = Path.Combine(run.WorkDirectory, "pg_dump.log");
                    if (File.Exists(log))
                    {
                        var detail = await File.ReadAllTextAsync(log);
                        var category = new[] { "root certificate", "certificate verify", "permission denied",
                            "password authentication", "no password", "version mismatch", "connection refused" }
                            .FirstOrDefault(term => detail.Contains(term, StringComparison.OrdinalIgnoreCase));
                        Console.WriteLine("Managed pg_dump diagnostic category: " + (category ?? "unclassified"));
                    }
                }
                Require(receipt.Status == "Succeeded" && run?.Status == BackupRunStatus.Succeeded,
                    $"{job.Kind} command {receipt.Status}: {receipt.Reason} {run?.Error}");
                await Wait(() => Task.FromResult(Interlocked.Read(ref server.ReportedRevision) == revision),
                    $"Missing {job.Kind} revision report.");
                return (await new BackupCatalog(profile.CatalogPath).ReadAsync()).Single(c => c.JobId == job.Id);
            }
            finally { await stop(); }
        }

        // Only the agent's disposable Windows account receives access to these two directories.
        string Grant(string name)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name));
            var acl = folder.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(serviceSid), FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(acl);
            return folder.FullName;
        }
        var stage = Grant("managed-stage");
        var endpoint = $@"lpc:{Environment.MachineName}\{instance}";
        await using var db = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = endpoint, IntegratedSecurity = true, InitialCatalog = "master", Pooling = false
        }.ConnectionString);
        await db.OpenAsync();
        async Task<object?> Sql(string query)
        {
            await using var statement = new SqlCommand(query, db);
            return await statement.ExecuteScalarAsync();
        }
        static string Literal(string path) => "N'" + path.Replace("'", "''") + "'";
        var login = "[" + account.Replace("]", "]]") + "]";
        await Sql($"CREATE LOGIN {login} FROM WINDOWS; GRANT CREATE ANY DATABASE TO {login};");
        await Sql("CREATE DATABASE ManagedSource");
        await Sql($"USE ManagedSource; CREATE USER {login} FOR LOGIN {login}; ALTER ROLE db_backupoperator ADD MEMBER {login}; " +
            "CREATE TABLE dbo.fixture(value int); INSERT dbo.fixture VALUES(4281); USE master;");
        var sqlCopy = await Execute(new BackupJob
        {
            Name = "Managed SQL", Kind = DatabaseKind.SqlServer, Source = "ManagedSource",
            Enabled = false, ScheduleKind = ScheduleKind.Manual, DestinationDirectory = Grant("managed-store"),
            SqlServer = new() { Server = endpoint, ServerBackupDirectory = stage, AgentReadDirectory = stage, TimeoutMinutes = 2 }
        });
        Require(!Directory.EnumerateFiles(stage, "*.bak").Any(), "Temporary managed BAK was retained.");
        await Sql($"RESTORE DATABASE ManagedRestored FROM DISK={Literal(sqlCopy.Backup.Location)} WITH CHECKSUM, " +
            $"MOVE 'ManagedSource' TO {Literal(Path.Combine(root, "managed.mdf"))}, " +
            $"MOVE 'ManagedSource_log' TO {Literal(Path.Combine(root, "managed.ldf"))}");
        Require(await Sql("SELECT value FROM ManagedRestored.dbo.fixture") is 4281, "Managed SQL data mismatch.");
        checks.Add("managed-scm-sqlserver-remote-backup-stage-cleanup-and-restore");

        // The host sets APPDATA from windows-service.json. Use an isolated roaming
        // directory as well as the SCM account's native Windows known folder.
        var user = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" +
            serviceSid, "ProfileImagePath", null) as string ?? throw new InvalidOperationException("Missing SCM user profile.");
        var original = await WindowsServiceProfile.LoadAsync(directory) ?? throw new InvalidOperationException("Missing service profile.");
        var roaming = Directory.CreateDirectory(Path.Combine(directory, "managed-roaming"));
        var pgFolder = Directory.CreateDirectory(Path.Combine(roaming.FullName, "postgresql"));
        File.Copy(postgres.RootCertificatePath, Path.Combine(pgFolder.FullName, "root.crt"));
        var trust = Directory.CreateDirectory(Path.Combine(user, "AppData", "Roaming", "postgresql"));
        var ca = Path.Combine(trust.FullName, "root.crt");
        File.Copy(postgres.RootCertificatePath, ca, overwrite: false);
        try
        {
            await (original with { AppData = roaming.FullName }).SaveAsync(directory);
            var pg = local.PostgreSql!;
            var job = local with
            {
                Id = Guid.NewGuid(), Name = "Managed PostgreSQL", PostgreSql = null, ArchivePasswordKey = null,
                DestinationDirectory = Path.Combine(directory, "managed-pg"),
                ManagedSecrets = new(true, []) { PostgreSql = new(pg.Host, pg.Port, pg.Username) }
            };
            await profile.Bindings.SaveAsync(job, new(job.Id, ManagedJobBindings.Scope(job), archiveKey,
                new Dictionary<int, string>()) { PostgreSqlKey = pg.CredentialKey });
            var copy = await Execute(job);
            var cache = await File.ReadAllTextAsync(profile.CachePath);
            Require(!cache.Contains(pg.CredentialKey!) && !cache.Contains(archiveKey) && !cache.Contains(postgres.Password),
                "Managed PG credentials or local keys leaked into the plan.");
            await AssertPostgreSqlRestores(postgres, copy, "ManagedService archive fixture password",
                Path.Combine(directory, "managed-restored.dump"));
            checks.Add("managed-scm-postgresql-remote-scram-tls-aes-and-restore");
        }
        finally
        {
            await original.SaveAsync(directory);
            File.Delete(ca);
        }
    }
}
