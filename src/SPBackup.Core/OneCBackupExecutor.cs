using System.Diagnostics;

namespace SPBackup.Core;

public sealed record OneCSettings
{
    public string ExecutablePath { get; init; } = "";
    public bool AutoSelectPlatform { get; init; }
    public string PlatformVersion { get; init; } = "";
    public int TimeoutMinutes { get; init; } = 120;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CredentialKey { get; init; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!AutoSelectPlatform && (string.IsNullOrWhiteSpace(ExecutablePath) || !Path.IsPathFullyQualified(ExecutablePath)))
            errors.Add(AgentText.Get("Укажите полный путь к 1cv8.exe."));
        if (AutoSelectPlatform && !OneCPlatformLocator.IsVersionSelectorValid(PlatformVersion))
            errors.Add(AgentText.Get("Укажите версию платформы, например 8.3 или 8.3.25.1540, либо оставьте поле пустым для самой новой."));
        if (TimeoutMinutes is < 1 or > 10080)
            errors.Add(AgentText.Get("Время ожидания выгрузки должно быть от 1 до 10080 минут."));
        if (CredentialKey is not null && (string.IsNullOrWhiteSpace(CredentialKey) || CredentialKey.Length>512 || CredentialKey.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(Username) || Username.Length>512 || Username.Any(char.IsControl)))
            errors.Add(AgentText.Get("Задайте пользователя и пароль информационной базы 1С."));
        if (Username is not null && CredentialKey is null) errors.Add(AgentText.Get("Сохраните пароль пользователя 1С заново."));
        return errors;
    }
}

public sealed record BackupProcess(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    public string? ErrorLogPath { get; init; }
    public bool DiscardStandardOutput { get; init; }
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }
}

public interface IBackupProcessRunner
{
    Task<int> RunAsync(BackupProcess command, CancellationToken cancellationToken);
}

public sealed class BackupProcessRunner : IBackupProcessRunner
{
    public async Task<int> RunAsync(BackupProcess command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (command.ErrorLogPath is not null && !string.Equals(
            Path.GetDirectoryName(Path.GetFullPath(command.ErrorLogPath)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.WorkingDirectory)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException(AgentText.Get("Журнал процесса должен находиться непосредственно в рабочем каталоге."));
        await using var errorLog = command.ErrorLogPath is null ? null : new FileStream(command.ErrorLogPath,
            FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, FileOptions.Asynchronous);
        var info = new ProcessStartInfo(command.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = command.WorkingDirectory,
            RedirectStandardError = errorLog is not null, RedirectStandardOutput = command.DiscardStandardOutput
        };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        foreach (var pair in command.Environment ?? new Dictionary<string, string?>())
        {
            if (pair.Value is null) info.Environment.Remove(pair.Key);
            else info.Environment[pair.Key] = pair.Value;
        }
        using var process = new Process { StartInfo = info };
        DiagnosticLog.Current.Write(DiagnosticEvent.ExternalProcessStarted);
        if (!process.Start()) throw new IOException(AgentText.Get("Не удалось запустить программу резервного копирования."));
        using var ioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var drains = Task.WhenAll(errorLog is null ? Task.CompletedTask : CaptureErrorAsync(process.StandardError.BaseStream, errorLog, ioCancellation.Token),
            !info.RedirectStandardOutput ? Task.CompletedTask : process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ioCancellation.Token));
        var exit = process.WaitForExitAsync(cancellationToken);
        try
        {
            var first = await Task.WhenAny(exit, drains);
            if (first == drains) await drains;
            await exit;
            await drains;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.ExternalProcessFailed, DiagnosticLevel.Error, ex);
            ioCancellation.Cancel();
            // Do not release the executor until the platform has stopped writing the dump.
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await drains; }
            catch { /* Preserve the original cancellation or log error. */ }
            throw;
        }
        DiagnosticLog.Current.Write(DiagnosticEvent.ExternalProcessExited, process.ExitCode == 0 ? DiagnosticLevel.Info : DiagnosticLevel.Error, values: new(Code: process.ExitCode));
        return process.ExitCode;
    }

    private static async Task CaptureErrorAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        const int limit = 1024 * 1024;
        var buffer = new byte[8192];
        var written = 0;
        var truncated = false;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            var kept = Math.Min(count, limit - written);
            if (kept > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, kept), cancellationToken);
                await output.FlushAsync(cancellationToken);
                written += kept;
            }
            if (kept < count && !truncated)
            {
                await output.WriteAsync("\n[SP Backup: diagnostic log truncated at 1 MiB]\n"u8.ToArray(), cancellationToken);
                truncated = true;
            }
            // Continue draining after the cap, so a noisy tool cannot block on a full pipe.
        }
    }
}

public interface IBackupExecutor
{
    Task<string> CreateAsync(BackupJob job, string workDirectory, CancellationToken cancellationToken);
}

/// <summary>Uses the platform's exclusive Designer dump; never copies an open 1CD file.</summary>
public sealed class OneCBackupExecutor(IBackupProcessRunner processRunner, IArchivePasswordStore? passwords = null, Func<OneCSettings, string>? platformResolver = null,
    IOneCCredentialStore? credentials = null) : IBackupExecutor
{
    public async Task<string> CreateAsync(BackupJob job, string workDirectory, CancellationToken cancellationToken)
    {
        if (job.Kind != DatabaseKind.OneCFile) throw new NotSupportedException(AgentText.Get("Этот исполнитель поддерживает файловые базы 1С."));
        if (job.OneCMethod == OneCBackupMethod.FileArchive)
            return await new OneCFileArchiveExecutor(passwords).CreateAsync(job, workDirectory, cancellationToken);
        if (job.OneCMethod != OneCBackupMethod.PlatformDump)
            throw new InvalidDataException(AgentText.Get("Неизвестный способ резервного копирования 1С."));
        var settings = job.OneC ?? throw new InvalidOperationException(AgentText.Get("Укажите путь к платформе 1С в настройках задания."));
        var errors = settings.Validate();
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors));
        var executable = platformResolver?.Invoke(settings) ?? OneCPlatformLocator.Resolve(settings);
        var source = Path.GetFullPath(job.Source);
        if (!File.Exists(Path.Combine(source, "1Cv8.1CD")))
            throw new FileNotFoundException(AgentText.Get("В каталоге источника не найден файл 1Cv8.1CD."));
        Directory.CreateDirectory(workDirectory);
        var dump = Path.Combine(Path.GetFullPath(workDirectory), BackupFileName.Create(job, ".dt"));
        var log = Path.Combine(Path.GetFullPath(workDirectory), "platform.log");
        var arguments = new List<string> { "DESIGNER", "/F", source, "/DumpIB", dump, "/Out", log,
             "/DisableStartupMessages", "/DisableStartupDialogs", "/WA-" };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(settings.TimeoutMinutes));
        OneCStartupFile? startup = null;
        int exitCode;
        try
        {
            if (settings.CredentialKey is { } key)
            {
                var store = credentials;
                if (store is null)
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(AgentText.Get("Для сохранённых данных входа 1С нужно хранилище учётных данных."));
                    store = new WindowsOneCCredentialStore();
                }
                var value = await store.GetAsync(key,timeout.Token);
                if (!string.Equals(value.UserName,settings.Username,StringComparison.Ordinal)) throw new InvalidDataException(AgentText.Get("Пользователь 1С изменён. Задайте пароль заново."));
                arguments.AddRange(["/N",value.UserName,"/P",value.Password]);
                startup = await OneCStartupFile.CreateAsync(arguments,timeout.Token);
            }
            var command = new BackupProcess(executable,startup is null ? arguments : ["/@",startup.Path],Path.GetFullPath(workDirectory));
            exitCode = await processRunner.RunAsync(command, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException(AgentText.Format("Выгрузка 1С превысила {0} мин. Журнал: {1}", settings.TimeoutMinutes, log)); }
        finally { startup?.Dispose(); }
        cancellationToken.ThrowIfCancellationRequested();
        if (exitCode != 0) throw new IOException((OneCPlatformErrorHints.Read(log) ?? AgentText.Format("Платформа 1С завершилась с кодом {0}.", exitCode)) + AgentText.Format(" Журнал: {0}", log));
        if (!File.Exists(dump) || new FileInfo(dump).Length == 0)
            throw new InvalidDataException((OneCPlatformErrorHints.Read(log) ?? AgentText.Get("Платформа 1С не создала непустую выгрузку.")) + AgentText.Format(" Журнал: {0}", log));
        return dump;
    }
}
