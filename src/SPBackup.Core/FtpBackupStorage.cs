using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using FluentFTP;

namespace SPBackup.Core;

/// <summary>Passive FTP or explicit FTPS. Credentials are injected, never serialized.</summary>
public sealed class FtpBackupStorage(NetworkCredential credentials, string verificationDirectory) : IBackupStorage
{
    private static AsyncFtpClient CreateClient(FtpSettings settings, NetworkCredential credentials)
    {
        var client = new AsyncFtpClient(settings.Host, credentials, settings.Port);
        client.Config.EncryptionMode = settings.UseTls ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        client.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        client.Config.DataConnectionEncryption = settings.UseTls;
        client.Config.ValidateAnyCertificate = false;
        client.Config.DownloadDataType = FtpDataType.Binary;
        return client;
    }

    private static async Task ConnectAsync(AsyncFtpClient client, CancellationToken token)
    {
        string? rejection = null;
        client.ValidateCertificate += (_, certificate) =>
        {
            certificate.Accept = certificate.PolicyErrors == SslPolicyErrors.None;
            if (!certificate.Accept)
                rejection = CertificateError(certificate.PolicyErrors, certificate.Chain?.ChainStatus ?? []);
        };
        try { await client.Connect(token); }
        catch (Exception error) when (rejection is not null && !token.IsCancellationRequested)
        {
            throw new IOException(rejection, error);
        }
    }

    internal static string CertificateError(SslPolicyErrors errors, X509ChainStatus[] chain)
    {
        var reasons = new List<string>();
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            reasons.Add(AgentText.Get("Сервер не предоставил сертификат."));
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            reasons.Add(AgentText.Get("Имя сервера не совпадает с сертификатом. Укажите DNS-имя из сертификата."));
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            if (chain.Any(item => item.Status.HasFlag(X509ChainStatusFlags.NotTimeValid)))
                reasons.Add(AgentText.Get("Проверьте срок действия сертификатов и системное время."));
            reasons.Add(AgentText.Get("Windows не подтвердила цепочку доверия. Проверьте корневой и промежуточные сертификаты."));
        }
        var codes = string.Join(", ", chain.Select(item => item.Status).Distinct());
        return "FTPS: " + string.Join(" ", reasons) + (codes.Length == 0 ? "" : $" ({codes})");
    }

    public Task DeleteAsync(StoredBackup backup, BackupJob job, CancellationToken cancellationToken = default) =>
        VerifyOrDeleteAsync(backup, job, delete: true, cancellationToken);

    public Task VerifyAsync(StoredBackup backup, BackupJob job, CancellationToken cancellationToken = default) =>
        VerifyOrDeleteAsync(backup, job, delete: false, cancellationToken);

    public async Task CopyToAsync(StoredBackup backup, BackupJob job, Stream destination, CancellationToken cancellationToken = default)
    {
        if (job.StorageKind != StorageKind.Ftp || job.Validate().Count != 0)
            throw new ArgumentException(AgentText.Get("Некорректное FTP-хранилище."), nameof(job));
        var remote = StorageAddress.ValidateLocation(job, backup);
        cancellationToken.ThrowIfCancellationRequested();
        using var client = CreateClient(job.Ftp!, credentials);
        await ConnectAsync(client, cancellationToken);
        if (!await client.FileExists(remote, cancellationToken)) throw new FileNotFoundException(AgentText.Get("FTP-копия не найдена."), remote);
        if (!await client.DownloadStream(destination, remote, token: cancellationToken))
            throw new IOException(AgentText.Get("Не удалось скачать FTP-копию."));
    }

    private async Task VerifyOrDeleteAsync(StoredBackup backup, BackupJob job, bool delete, CancellationToken cancellationToken)
    {
        if (job.StorageKind != StorageKind.Ftp || job.Validate().Count != 0)
            throw new ArgumentException(AgentText.Get("Некорректное FTP-хранилище."), nameof(job));
        var remote = StorageAddress.ValidateLocation(job, backup);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(verificationDirectory);
        var temporary = Path.Combine(verificationDirectory, Guid.NewGuid().ToString("N") + ".verify");
        using var client = CreateClient(job.Ftp!, credentials);
        try
        {
            await ConnectAsync(client, cancellationToken);
            if (!await client.FileExists(remote, cancellationToken))
            {
                if (delete) return;
                throw new FileNotFoundException(AgentText.Get("FTP-копия не найдена."), remote);
            }
            if (await client.DownloadFile(temporary, remote, FtpLocalExists.Skip, token: cancellationToken) != FtpStatus.Success)
                throw new IOException(AgentText.Get("Не удалось проверить FTP-копию перед удалением."));
            await StorageAddress.VerifyFileAsync(temporary, backup, cancellationToken);
            if (delete) await client.DeleteFile(remote, cancellationToken);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<StoredBackup> StoreAsync(string completedBackupPath, BackupJob job,
        CancellationToken cancellationToken = default)
    {
        if (job.StorageKind != StorageKind.Ftp)
            throw new ArgumentException(AgentText.Get("Это хранилище поддерживает только FTP."), nameof(job));
        var errors = job.Validate();
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors), nameof(job));
        ArgumentNullException.ThrowIfNull(credentials);
        var settings = job.Ftp!;
        cancellationToken.ThrowIfCancellationRequested();
        var source = Path.GetFullPath(completedBackupPath);
        var fileName = job.Delivery?.OriginalFtpName ?? Path.GetFileName(source);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || fileName.Contains('/') ||
            fileName.Any(char.IsControl) || fileName.Contains('\\'))
            throw new ArgumentException(AgentText.Get("Имя копии содержит недопустимые символы."), nameof(completedBackupPath));
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = input.Length;
        BackupProgressContext.Report(BackupStage.Verifying);
        var sourceHash = await SHA256.HashDataAsync(input, cancellationToken);
        var remote = job.DestinationDirectory.TrimEnd('/') + "/" + fileName;
        var location = new UriBuilder(settings.UseTls ? "ftps" : "ftp", settings.Host, settings.Port, remote).Uri.AbsoluteUri;
        var result = new StoredBackup(location, length, Convert.ToHexString(sourceHash));
        string Temporary(Guid id) => remote + "." + id.ToString("N") + ".tmp";
        var temporaryId = Guid.NewGuid();
        var operation = job.Delivery;
        var journal = operation is null ? null : BackupDeliveryJournal.FtpFile(operation);
        var rename = operation is null ? null : new BackupDeliveryJournal.FtpRename(
            operation.ObjectId, job.Id, StorageAddress.Identity(job), result, temporaryId);
        var previous = operation?.Retry == true ? await journal!.ReadBoundedAsync(64 * 1024, cancellationToken) : null;
        if (previous is not null && (previous.TemporaryId == Guid.Empty || previous != (rename! with { TemporaryId = previous.TemporaryId })))
            throw new InvalidDataException(AgentText.Get("Сведения о переименовании на FTP относятся к другой операции."));
        var temporary = Temporary(previous?.TemporaryId ?? temporaryId);
        Directory.CreateDirectory(verificationDirectory);
        var verificationFile = Path.Combine(verificationDirectory, Guid.NewGuid().ToString("N") + ".verify");
        using var client = CreateClient(settings, credentials);
        var uploadStarted = false;
        try
        {
            BackupProgressContext.Report(BackupStage.ConnectingStorage);
            await ConnectAsync(client, cancellationToken);
            async Task VerifyRemoteAsync(string path)
            {
                BackupProgressContext.Report(BackupStage.Verifying);
                if (await client.DownloadFile(verificationFile, path, FtpLocalExists.Skip, token: cancellationToken) != FtpStatus.Success)
                    throw new IOException(AgentText.Get("Не удалось прочитать копию с FTP для проверки."));
                await StorageAddress.VerifyFileAsync(verificationFile, result, cancellationToken);
            }

            if (await client.FileExists(remote, cancellationToken))
            {
                // Only a verified upload with a durable rename intent can be reconciled.
                if (previous is null || await client.FileExists(temporary, cancellationToken))
                    throw new IOException(AgentText.Get("Копия с таким именем уже существует на FTP-сервере."));
                await VerifyRemoteAsync(remote);
                return result;
            }
            if (previous is not null && await client.FileExists(temporary, cancellationToken))
            {
                // The server did not apply RNTO. Reuse only the exact verified temporary file.
                await VerifyRemoteAsync(temporary);
            }
            else
            {
                temporary = Temporary(temporaryId);
                uploadStarted = true;
                BackupProgressContext.Report(BackupStage.CopyingToStorage, 0, length);
                var uploadProgress = BackupProgressContext.Bytes(BackupStage.CopyingToStorage, length);
                var uploaded = await client.UploadFile(source, temporary, FtpRemoteExists.Skip, createRemoteDir: true,
                    progress: new InlineProgress<FtpProgress>(p => uploadProgress.Report(p.TransferredBytes)), token: cancellationToken);
                if (uploaded != FtpStatus.Success) throw new IOException(AgentText.Get("Загрузка копии на FTP не завершена."));
                await VerifyRemoteAsync(temporary);
                if (journal is not null) await journal.WriteAsync(rename!, cancellationToken);
            }
            // During an ambiguous rename the presence of the temp file distinguishes
            // a conflict from a completed move. Never remove that evidence on timeout.
            if (journal is not null) uploadStarted = false;
            cancellationToken.ThrowIfCancellationRequested();
            if (!await client.MoveFile(temporary, remote, FtpRemoteExists.Skip, cancellationToken))
                throw new IOException(AgentText.Get("Не удалось сохранить FTP-копию под окончательным именем."));
            return result;
        }
        catch (Exception operationError)
        {
            if (uploadStarted && client.IsConnected)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (await client.FileExists(temporary, cleanup.Token))
                        await client.DeleteFile(temporary, cleanup.Token);
                }
                catch (Exception cleanupError)
                {
                    throw new IOException(AgentText.Get("Операция FTP завершилась ошибкой; не удалось удалить временный файл ") + temporary,
                        new AggregateException(operationError, cleanupError));
                }
            }
            throw;
        }
        finally { if (File.Exists(verificationFile)) File.Delete(verificationFile); }
    }
}
