using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
#if LEGACY
using OneCBackup.Core;
#else
using SPBackup.Core;
#endif

if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
    || Environment.GetEnvironmentVariable("SPBACKUP_UPGRADE_SMOKE") != "1")
    throw new InvalidOperationException("Requires an explicitly enabled isolated Windows CI runner.");
if (args.Length != 3) throw new ArgumentException("Expected phase, private state directory and installed application directory.");
var state = Path.GetFullPath(args[1]); var installation = Path.GetFullPath(args[2]);
// Framework-dependent probe; additional dependencies come from the verified installed package.
AssemblyLoadContext.Default.Resolving += (_, name) => {
    var local = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
    var path = File.Exists(local) ? local : Path.Combine(installation, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};
return await Probe.RunAsync(args[0], state);

internal static class Probe
{
    private const string Password = "isolated upgrade fixture 🗝";
    private const string Payload = "SP Backup upgrade: original file-base bytes\n";
    private static string Profile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OneCBackup");
    private static string FileInProfile(string name) => Path.Combine(Profile, name);
    private static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed record Fixture(Guid JobId, string Key, Guid? CopyId = null, string? CopyPath = null, string? CopySha256 = null,
        Dictionary<string, string>? ProfileHashes = null, DateTimeOffset? DueUtc = null);

    public static async Task<int> RunAsync(string phase, string state)
    {
        if (phase is "tls-write" or "tls-old-read")
        {
            var folder = Path.Combine(state, "tls-compat"); Directory.CreateDirectory(folder);
            var store = new JobStore(Path.Combine(folder, "jobs.json"));
            var ordinaryId = Guid.Parse("88222c70-1960-4d7d-8893-1fd9a327c081");
            var securedId = Guid.Parse("cd338aac-ce0d-45e0-bb6e-74bb32a5ea15");
            if (phase == "tls-write")
            {
#if LEGACY
                throw new InvalidOperationException("TLS configuration requires the updated writer.");
#else
                var source = Path.Combine(folder, "source"); Directory.CreateDirectory(source);
                await File.WriteAllTextAsync(Path.Combine(source, "1Cv8.1CD"), Payload);
                var ordinary = new BackupJob { Id = ordinaryId, Name = "ordinary legacy compatibility", Source = source,
                    DestinationDirectory = Path.Combine(folder, "copies"), OneCMethod = OneCBackupMethod.FileArchive, ScheduleKind = ScheduleKind.Manual };
                var secure = ordinary with { Id = securedId, Name = "TLS only", Kind = DatabaseKind.PostgreSql, Source = "fixture",
                    PostgreSql = new() { PgDumpPath = Path.Combine(folder, "pg_dump.exe"), PgRestorePath = Path.Combine(folder, "pg_restore.exe"), Tls = new() } };
                await store.SaveAsync([ordinary, secure]);
                Require((await store.LoadAsync()).Count == 2, "Updated writer lost its protected job.");
#endif
            }
            else
            {
#if !LEGACY
                throw new InvalidOperationException("The compatibility reader must use the published old assembly.");
#else
                Require(typeof(BackupJob).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    == "0.2.0-alpha.25+2c0dfb62aa3a8244956479d2f0d1b7a09cc50692", "The TLS compatibility reader is not the published alpha.25 assembly.");
                var loaded = await store.LoadAsync();
                Require(loaded.Count == 1 && loaded[0].Id == ordinaryId, "Legacy reader can see a TLS-only job.");
                var host = new LocalAgentHost(folder, new DatabaseBackupExecutor(new BackupProcessRunner()), new WindowsFtpCredentialStore());
                Require(await host.RunAsync(ordinaryId) == 0, "Legacy agent cannot execute the ordinary job.");
                try { await host.RunAsync(securedId); throw new InvalidOperationException("Legacy agent accepted a protected job."); }
                catch (InvalidDataException) { }
                var records = await new BackupCatalog(Path.Combine(folder, "copies.json")).ReadAsync();
                Require(records.Count == 1, "Legacy agent produced unexpected copies.");
                var restoreDirectory = Path.Combine(folder, "restored"); Directory.CreateDirectory(restoreDirectory);
                var restored = await new OneCArchiveExtractor().ExtractAsync(records[0], loaded[0], restoreDirectory);
                Require(await File.ReadAllTextAsync(restored.Path) == Payload, "Legacy ordinary copy did not restore.");
#endif
            }
            Console.WriteLine(JsonSerializer.Serialize(new { success = true, phase })); return 0;
        }

        if (phase is not ("prepare" or "snapshot" or "verify-one" or "verify-two" or "verify-after-uninstall" or "cleanup"))
            throw new ArgumentException("Unknown upgrade verification phase.");
        var metadata = Path.Combine(state, "fixture.json");
        Directory.CreateDirectory(state);
        var owner = WindowsIdentity.GetCurrent().User!.Value;
        var cache = new WindowsServiceCredentialCache(Profile, owner);
        var vault = new WindowsArchivePasswordStore();
        Fixture fixture;
        if (phase == "prepare")
        {
#if !LEGACY && !INSTALLED
            throw new InvalidOperationException("Preparation must use a published assembly.");
#else
#if LEGACY
            const string baseline = "0.2.0-alpha.25+2c0dfb62aa3a8244956479d2f0d1b7a09cc50692";
#else
            var baseline = Environment.GetEnvironmentVariable("SPBACKUP_UPGRADE_BASELINE") switch
            {
                "0.2.0-alpha.35" => "0.2.0-alpha.35+0da787dac345567ef64e2079df1ba9b870635b9a",
                "0.2.0-alpha.43" => "0.2.0-alpha.43+9b6deea22cdcebf66f3358e0ee3cab83b3679deb",
                "0.2.0-alpha.41" => "0.2.0-alpha.41+9797c60d8e4e3d46e7ac23a2094f3a11180e2248",
                _ => "0.2.0-alpha.40+fc527d9fc4b603bdb3ffac687c70c71bb44b32fc"
            };
#endif
            Require(typeof(BackupJob).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                == baseline, "Unexpected legacy assembly revision.");
            Require(!File.Exists(metadata) && !File.Exists(FileInProfile("jobs.json")), "Refusing to replace an existing profile/fixture.");
            var source = Path.Combine(state, "source"); Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "1Cv8.1CD"), Payload);
            var key = vault.SaveNew(Password);
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset? due = Environment.GetEnvironmentVariable("SPBACKUP_VERIFY_UPGRADE_SCHEDULE") == "1"
                ? new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero).AddMinutes(5)
                : null;
            fixture = new(Guid.NewGuid(), key, DueUtc: due);
            // Persist ownership before subsequent steps so cleanup can remove only this credential.
            await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(fixture));
            cache.Save("Archive", key, new NetworkCredential("archive", Password));
            var job = new BackupJob { Id = fixture.JobId, Name = "Published upgrade fixture", Source = source,
                DestinationDirectory = Path.Combine(state, "copies"), TemporaryDirectory = Path.Combine(state, "work"),
                OneCMethod = OneCBackupMethod.FileArchive, ScheduleKind = Environment.GetEnvironmentVariable("SPBACKUP_UPGRADE_BASELINE") is null ? ScheduleKind.Manual : ScheduleKind.Daily,
                ArchivePasswordKey = key, KeepLast = 4 };
            if (due is { } slot)
                job = job with { Enabled = true, ScheduleKind = ScheduleKind.Daily,
                    TimeZoneId = BackupSchedule.LocalTimeZone, DailyAt = TimeOnly.FromDateTime(slot.LocalDateTime) };
            await new JobStore(FileInProfile("jobs.json")).SaveAsync([job]);
            await BackupJobTransfer.ExportAsync(job, Path.Combine(state, "legacy-job.json"));
#endif
        }
        else
        {
            fixture = JsonSerializer.Deserialize<Fixture>(await File.ReadAllTextAsync(metadata))!;
            if (phase == "cleanup")
            {
                vault.Delete(fixture.Key); cache.Delete("Archive", fixture.Key);
                Console.WriteLine("Owned upgrade credentials removed; profile and copies retained."); return 0;
            }
            Require(await vault.GetAsync(fixture.Key) == Password, "Old Windows Vault credential is unavailable.");
            Require(cache.Read("Archive", fixture.Key)?.Password == Password, "Old DPAPI service credential cannot be decrypted.");
            var jobs = await new JobStore(FileInProfile("jobs.json")).LoadAsync();
            Require(jobs.Count == 1 && jobs[0].Id == fixture.JobId, "Job identity changed.");
            var job = jobs[0];
            Require(job.ArchivePasswordKey == fixture.Key, "Job credential binding changed.");
            var imported = await BackupJobTransfer.ImportAsync(Path.Combine(state, "legacy-job.json"));
            Require(imported.Id != fixture.JobId && !imported.Enabled && imported.Source == job.Source && imported.ArchivePasswordKey == fixture.Key, "Legacy settings export is incompatible.");
            var expected = phase is "snapshot" or "verify-one" ? 1 : 2;
            var records = await new BackupCatalog(FileInProfile("copies.json")).ReadAsync();
            var history = await new BackupRunHistory(FileInProfile("runs.json")).ReadAsync();
            Require(records.Count == expected && history.Count == expected && history.All(run => run.Status == BackupRunStatus.Succeeded),
                "Expected successful backups and their original history.");
            if (phase == "verify-two" && fixture.DueUtc is { } dueAt)
                Require(history.Count(run => run.StartedUtc >= dueAt && run.StartedUtc < dueAt.AddMinutes(2)) == 1,
                    "Expected one successful run in the original scheduled slot.");
            if (phase == "snapshot")
            {
                var paths = new[] { FileInProfile("jobs.json"), FileInProfile("runs.json"), FileInProfile("copies.json") }
                    .Concat(Directory.GetFiles(FileInProfile("service-secrets"), "*.bin"));
                fixture = fixture with { CopyId = records[0].Id, CopyPath = records[0].Backup.Location,
                    CopySha256 = Hash(records[0].Backup.Location), ProfileHashes = paths.ToDictionary(path => path, Hash) };
                await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(fixture));
            }
            Require(records.Any(copy => copy.Id == fixture.CopyId) && Hash(fixture.CopyPath!) == fixture.CopySha256,
                "Original copy was removed, replaced or changed.");
            if (phase == "verify-one")
                foreach (var item in fixture.ProfileHashes!) Require(Hash(item.Key) == item.Value, "Installer changed a profile file.");
            foreach (var record in records)
            {
                var parent = Path.Combine(state, "restored-" + phase + "-" + record.Id.ToString("N")); Directory.CreateDirectory(parent);
                var restored = await new OneCArchiveExtractor().ExtractAsync(record, job, parent);
                Require(await File.ReadAllTextAsync(restored.Path) == Payload, "Restored content differs from original bytes.");
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { success = true, phase,
            assembly = typeof(BackupJob).Assembly.GetName().Name, jobId = fixture.JobId }));
        return 0;
    }
}
