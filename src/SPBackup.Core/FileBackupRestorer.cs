using System.Security.Cryptography;
using ICSharpCode.SharpZipLib.Zip;

namespace SPBackup.Core;

public sealed record RestoredFileBackup(string Directory, int Files, int Archives, Guid SnapshotId)
{
    public IReadOnlyList<string>? SkippedPaths { get; init; }
}
public sealed record FileRestoreItem(string Path, bool IsDirectory, bool FromEarlierSnapshot)
{
    public long Length { get; init; }
}

public sealed record FileRestoreInspection(IReadOnlyList<FileRestoreItem> Items, IReadOnlyList<string> SkippedPaths)
{
    public RestoreSpace? Space { get; init; }
}

/// <summary>Restores a verified chain into an owned new directory; existing files are never overwritten.</summary>
public sealed class FileBackupRestorer(IBackupStorage storage, BackupCatalog catalog, string defaultWorkRoot,
    IArchivePasswordStore? passwords = null)
{
    internal Func<string, long?> AvailableBytes { get; init; } = BackupDiskSpace.AvailableBytes;

    public async Task<IReadOnlyList<FileRestoreItem>> ReadContentsAsync(BackupRecord selected, BackupJob job,
        CancellationToken cancellationToken = default, string? passwordOverride = null, bool allowOtherDestinations = false) =>
        (await InspectAsync(selected, job, cancellationToken, passwordOverride, allowOtherDestinations)).Items;

    public async Task<FileRestoreInspection> InspectAsync(BackupRecord selected, BackupJob job,
        CancellationToken cancellationToken = default, string? passwordOverride = null, bool allowOtherDestinations = false,
        bool verifyChain = false, IReadOnlyCollection<string>? selectedPaths = null)
    {
        var plan = await ReadChainAsync(selected, job, allowOtherDestinations, cancellationToken);
        var password = await GetPasswordAsync(selected, passwordOverride, cancellationToken);
        var work = WorkDirectory(job, Guid.NewGuid().ToString("N"));
        PrivateBackupDirectory.Create(work);
        try
        {
            var stages = new List<(long Archive, long Output)>();
            var selection = selectedPaths?.ToHashSet(StringComparer.Ordinal);
            void Measure(BackupRecord record, FileBackupManifest point)
            {
                var bytes = point.Files.Where(file => selection is null || FileBackupManifest.IsSkipped(file.Path, selection))
                    .Sum(file => file.Length);
                stages.Add((record.Backup.Length, bytes));
            }
            if (verifyChain)
            {
                foreach (var record in plan.Chain.Where(r => r.Id != selected.Id &&
                    r.Backup.FileSnapshot?.SnapshotId != selected.Backup.FileSnapshot?.SnapshotId))
                {
                    var file = Path.Combine(work, record.Id.ToString("N") + ".zip");
                    try { Measure(record, await ReadArchiveAsync(plan, record, job, file, password, cancellationToken)); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { throw new IOException(AgentText.Format("Архив {0} недоступен. {1}", record.Backup.Location, error.Message), error); }
                    File.Delete(file);
                }
            }
            var archivePath = Path.Combine(work, "point.zip");
            var manifest = await ReadArchiveAsync(plan, selected, job, archivePath, password, cancellationToken);
            var skipped = (manifest.SkippedPaths ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var captured = manifest.ChangedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool WasSkipped(string path) => !captured.Contains(path) && FileBackupManifest.IsSkipped(path, skipped);
            var items = manifest.Directories.Select(path => new FileRestoreItem(path, true, WasSkipped(path)))
                .Concat(manifest.Files.Select(file => new FileRestoreItem(file.Path, false, WasSkipped(file.Path)) { Length = file.Length }))
                .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            Measure(selected, manifest);
            return new(items, manifest.SkippedPaths ?? [])
                { Space = verifyChain ? RestoreSpace.Estimate(stages) : null };
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    public async Task<RestoredFileBackup> RestoreAsync(BackupRecord selected, BackupJob job, string parentDirectory,
        CancellationToken cancellationToken = default, string? passwordOverride = null, IProgress<FileRestoreProgress>? progress = null,
        IReadOnlyCollection<string>? selectedPaths = null, bool allowOtherDestinations = false)
    {
        DiagnosticLog.Current.Write(DiagnosticEvent.FileRestoreStarted, jobId: job.Id, sourceKind: job.Kind);
        cancellationToken.ThrowIfCancellationRequested();
        var plan = await ReadChainAsync(selected, job, allowOtherDestinations, cancellationToken);
        var chain = plan.Chain;
        var selection = selectedPaths?.ToHashSet(StringComparer.Ordinal);
        if (selection is { Count: 0 }) throw new InvalidDataException(AgentText.Get("Выберите файл или папку для восстановления."));
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in selection ?? [])
        {
            FileBackupPaths.Resolve(parentDirectory, path);
            for (var at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1))
                ancestors.Add(path[..at]);
        }
        bool Included(string path)
        {
            if (selection is null || selection.Contains(path)) return true;
            for (var at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1))
                if (selection.Contains(path[..at])) return true;
            return false;
        }
        var reporter = new FileRestoreReporter(progress);
        if (!Path.IsPathFullyQualified(parentDirectory) || !Directory.Exists(parentDirectory))
            throw new DirectoryNotFoundException(AgentText.Get("Выберите существующую папку для восстановления."));
        RejectAncestorReparse(parentDirectory);
        if (Directory.Exists(job.Source))
            FileBackupPaths.RequireOutside(job.Source, parentDirectory, AgentText.Get("Для восстановления выберите папку вне исходных данных."));
        var password = await GetPasswordAsync(selected, passwordOverride, cancellationToken);
        var nonce = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(parentDirectory, ".onec-restore-" + nonce + ".partial");
        var result = Path.Combine(parentDirectory, "Restored-files-" + nonce);
        var work = WorkDirectory(job, nonce);
        if (Directory.Exists(stage) || File.Exists(stage))
            throw new IOException(AgentText.Get("Временная папка восстановления уже существует."));
        var ownsStage = false; var ownsWork = false;
        FileBackupManifest? final = null;
        try
        {
            PrivateBackupDirectory.Create(work); ownsWork = true;
            PrivateBackupDirectory.Create(stage); ownsStage = true;
            var archiveNumber = 0;
            foreach (var record in chain)
            {
                cancellationToken.ThrowIfCancellationRequested();
                archiveNumber++;
                reporter.Report(FileRestorePhase.PreparingArchive, archiveNumber, chain.Count, 0, record.Backup.Length, true);
                var archivePath = Path.Combine(work, record.Id.ToString("N") + ".zip");
                var manifest = await ReadArchiveAsync(plan, record, job, archivePath, password, cancellationToken, reporter.ForArchive(archiveNumber, chain.Count));
                var changed = manifest.ChangedFiles.Where(Included).ToArray();
                reporter.Report(FileRestorePhase.ApplyingSnapshot, archiveNumber, chain.Count, 0, changed.Length, true);
                var currentFiles = manifest.Files.Where(file => Included(file.Path)).Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                // All paths inside stage belong to this restore, including files removed by an increment.
                foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RejectAncestorReparse(file);
                    var relative = Path.GetRelativePath(stage, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (!currentFiles.Contains(relative)) File.Delete(file);
                }
                var currentDirectories = manifest.Directories.Where(path => ancestors.Contains(path) || Included(path)).ToHashSet(StringComparer.Ordinal);
                foreach (var directory in Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RejectAncestorReparse(directory);
                    var relative = Path.GetRelativePath(stage, directory).Replace(Path.DirectorySeparatorChar, '/');
                    if (!currentDirectories.Contains(relative)) Directory.Delete(directory, recursive: false);
                }
                foreach (var directory in currentDirectories.OrderBy(path => path.Length))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = FileBackupPaths.Resolve(stage, directory); RejectAncestorReparse(path); Directory.CreateDirectory(path);
                }
                var files = manifest.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                if (AvailableBytes(stage) is >= 0 and var available)
                {
                    long growth = 0;
                    foreach (var name in changed)
                    {
                        var path = FileBackupPaths.Resolve(stage, name);
                        RejectAncestorReparse(path);
                        var oldLength = File.Exists(path) ? new FileInfo(path).Length : 0;
                        growth = checked(growth + (files[name].Length - oldLength));
                        CheckSpace(AgentText.Get("папке восстановления"), growth, available);
                    }
                }

                using (var zip = new ZipFile(archivePath) { Password = password })
                {
                    var applied = 0;
                    foreach (var name in changed)
                    {
                        var path = FileBackupPaths.Resolve(stage, name); RejectAncestorReparse(path);
                        await using var input = zip.GetInputStream(zip.GetEntry("data/" + name));
                        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                        await FileBackupZip.CopyVerifiedAsync(input, output, files[name], cancellationToken);
                        await output.FlushAsync(cancellationToken); output.Flush(true);
                        reporter.Report(FileRestorePhase.ApplyingSnapshot, archiveNumber, chain.Count, ++applied, changed.Length);
                    }
                }
                final = manifest; File.Delete(archivePath);
            }
            if (selection is not null)
            {
                var names = final!.Files.Select(file => file.Path).Concat(final.Directories).ToHashSet(StringComparer.Ordinal);
                if (!selection.IsSubsetOf(names))
                    throw new InvalidDataException(AgentText.Get("Один из выбранных путей отсутствует в этом снимке."));
            }
            var filesToVerify = final!.Files.Where(file => Included(file.Path)).ToArray();
            var verified = 0;
            reporter.Report(FileRestorePhase.VerifyingFiles, chain.Count, chain.Count, 0, filesToVerify.Length, true);
            foreach (var file in filesToVerify)
            {
                var path = FileBackupPaths.Resolve(stage, file.Path); RejectAncestorReparse(path);
                await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken));
                    if (input.Length != file.Length || !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(AgentText.Get("Восстановленная цепочка не совпадает с итоговым индексом: ") + file.Path);
                }
                File.SetLastWriteTimeUtc(path, file.LastWriteUtc.UtcDateTime);
                reporter.Report(FileRestorePhase.VerifyingFiles, chain.Count, chain.Count, ++verified, filesToVerify.Length);
            }
            cancellationToken.ThrowIfCancellationRequested(); RejectAncestorReparse(parentDirectory);
            reporter.Report(FileRestorePhase.Publishing, chain.Count, chain.Count, 0, 1, true);
            cancellationToken.ThrowIfCancellationRequested();
            var warnings = final.SkippedPaths;
            if (selection is not null && warnings is { Count: > 0 })
            {
                var fresh = final.ChangedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var inherited = filesToVerify.Where(file => !fresh.Contains(file.Path)).Select(file => file.Path);
                var affected = inherited.Concat(selection.Where(path => !fresh.Contains(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in affected.ToArray())
                    for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
                        affected.Add(path[..i]);
                if (affected.Count != 0) affected.Add(".");
                warnings = warnings.Where(path => affected.Contains(path) || Included(path)).ToArray();
            }
            Directory.Move(stage, result); ownsStage = false;
            reporter.Report(FileRestorePhase.Completed, chain.Count, chain.Count, 1, 1, true);
            DiagnosticLog.Current.Write(DiagnosticEvent.FileRestoreCompleted, jobId: job.Id, sourceKind: job.Kind, values: new(Count: filesToVerify.Length, Code: chain.Count));
            return new(result, filesToVerify.Length, chain.Count, final.SnapshotId)
                { SkippedPaths = warnings };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { DiagnosticLog.Current.Write(DiagnosticEvent.FileRestoreCancelled, jobId: job.Id); throw; }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.FileRestoreFailed, DiagnosticLevel.Error, ex, jobId: job.Id); throw; }
        finally
        {
            if (ownsStage) Directory.Delete(stage, recursive: true);
            if (ownsWork) Directory.Delete(work, recursive: true);
        }
    }

    private async Task<FileBackupReadPlan> ReadChainAsync(BackupRecord selected, BackupJob job,
        bool allowOtherDestinations, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (selected.Backup.FileSnapshot is null) throw new InvalidDataException(AgentText.Get("Выбранная копия не является файловым снимком."));
        var records = await catalog.ReadAsync(token);
        return new(selected, job, records, allowOtherDestinations);
    }

    private async Task<string?> GetPasswordAsync(BackupRecord selected, string? passwordOverride, CancellationToken token)
    {
        if (passwordOverride is not null) ArchivePasswords.Validate(passwordOverride);
        return selected.Backup.ArchivePasswordKey is { } key
            ? passwordOverride ?? await ArchivePasswords.ResolveAsync(key, passwords, token)
            : null;
    }

    private string WorkDirectory(BackupJob job, string nonce)
    {
        var work = Path.Combine(Path.GetFullPath(job.TemporaryDirectory ?? defaultWorkRoot), "file-restore-" + nonce);
        if (Directory.Exists(job.Source))
            FileBackupPaths.RequireOutside(job.Source, work, AgentText.Get("Временная папка восстановления должна находиться вне исходных данных."));
        if (Directory.Exists(work) || File.Exists(work)) throw new IOException(AgentText.Get("Временная папка восстановления уже существует."));
        RejectAncestorReparse(work);
        return work;
    }

    private async Task<FileBackupManifest> ReadArchiveAsync(FileBackupReadPlan plan, BackupRecord record, BackupJob job, string path, string? password,
        CancellationToken token, IProgress<BackupExportProgress>? progress = null)
    {
        CheckSpace(AgentText.Get("временной папке"), record.Backup.Length, AvailableBytes(Path.GetDirectoryName(path)!));
        await plan.ExportAsync(record, job, new(storage), path, token, progress);
        var manifest = await FileBackupZip.ReadManifestAsync(path, password, token);
        if (manifest.GetSnapshot() != record.Backup.FileSnapshot)
            throw new InvalidDataException(AgentText.Get("Индекс архива не совпадает с зарегистрированной файловой цепочкой."));
        return manifest;
    }
    private static void CheckSpace(string location, long required, long? available)
    {
        if (available is >= 0 && required > available.Value)
            throw new IOException(AgentText.Format("Недостаточно места в {0}. Нужно {1}, доступно {2}.", location, BackupDiskSpace.Format(required), BackupDiskSpace.Format(available.Value)));
    }

    internal static void RejectAncestorReparse(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current)) FileBackupPaths.RejectReparse(current);
            current = Path.GetDirectoryName(current);
        }
    }
}
