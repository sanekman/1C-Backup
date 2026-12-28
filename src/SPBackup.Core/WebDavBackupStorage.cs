using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SPBackup.Core;

public sealed class WebDavBackupStorage : IBackupStorage
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = TimeSpan.FromHours(2) };
    private readonly HttpClient http;
    private readonly AuthenticationHeaderValue authorization;

    public WebDavBackupStorage(NetworkCredential login, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(login.UserName) || login.UserName.Contains(':')
            || login.UserName.Any(char.IsControl) || login.Password.Any(char.IsControl))
            throw new InvalidDataException(AgentText.Get("Некорректный вход WebDAV."));
        http = handler == null ? Client : new HttpClient(handler);
        authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(login.UserName + ":" + login.Password)));
    }

    internal static string Root(BackupJob job)
    {
        if (job.StorageKind != StorageKind.WebDav || !ManagedSecretRequirements.WebDavFolder(job.DestinationDirectory))
            throw new InvalidDataException(AgentText.Get("Укажите HTTPS-папку WebDAV."));
        return new Uri(job.DestinationDirectory.TrimEnd('/') + "/").AbsoluteUri;
    }

    internal static string Location(BackupJob job, StoredBackup backup)
    {
        var prefix = Root(job) + job.Id.ToString("N") + "-";
        if (!backup.Location.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(backup.Location[prefix.Length..], "N", out var id)
            || backup.Location != prefix + id.ToString("N"))
            throw new InvalidDataException(AgentText.Get("Копия находится вне папки WebDAV этого задания."));
        return backup.Location;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.Authorization = authorization;
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Accepted
            && response.StatusCode != HttpStatusCode.MultiStatus) return response;
        response.Dispose();
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException(AgentText.Get("Файл или папка WebDAV не найдены."));
        throw new IOException(AgentText.Format("WebDAV отклонил {0} (HTTP {1}). Проверьте адрес и права.", request.Method, (int)response.StatusCode));
    }

    public async Task<StoredBackup> StoreAsync(string completedBackupPath, BackupJob job, CancellationToken cancellationToken = default)
    {
        await using var file = File.OpenRead(completedBackupPath);
        if (file.Length == 0) throw new InvalidDataException(AgentText.Get("Нельзя передать пустую копию."));
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
        file.Position = 0;
        var path = Root(job) + job.Id.ToString("N") + "-" + (job.Delivery?.ObjectId ?? Guid.NewGuid()).ToString("N");
        var backup = new StoredBackup(path, file.Length, hash) { OriginalFileName = Path.GetFileName(completedBackupPath) };
        if (job.Delivery?.Retry == true)
        {
            try { await VerifyAsync(backup, job, cancellationToken); return backup; }
            catch (FileNotFoundException) { /* Only a confirmed 404 permits a conditional create. */ }
        }
        using var put = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StreamContent(file) };
        put.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        BackupProgressContext.Report(BackupStage.CopyingToStorage, 0, file.Length);
        using var response = await SendAsync(put, cancellationToken);
        try
        {
            await VerifyAsync(backup, job, cancellationToken);
            return backup;
        }
        catch
        {
            if (response.Headers.ETag is { IsWeak: false } tag)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await RemoveAsync(path, tag, cleanup.Token); }
                catch (Exception) { /* Preserve the original verification failure. */ }
            }
            throw;
        }
    }

    private async Task<EntityTagHeaderValue?> ReadAsync(StoredBackup backup, BackupJob job, Stream output, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromHours(2));
        using var get = new HttpRequestMessage(HttpMethod.Get, Location(job, backup));
        using var response = await SendAsync(get, timeout.Token);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long length = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, timeout.Token)) != 0)
        {
            length += count;
            if (length > backup.Length) throw new InvalidDataException(AgentText.Get("Размер копии WebDAV превышает ожидаемый."));
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
        }
        if (length != backup.Length || !Convert.ToHexString(hash.GetHashAndReset()).Equals(backup.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(AgentText.Get("Размер или SHA-256 копии WebDAV не совпадает с журналом."));
        return response.Headers.ETag;
    }

    public Task VerifyAsync(StoredBackup backup, BackupJob job, CancellationToken cancellationToken = default) =>
        ReadAsync(backup, job, Stream.Null, cancellationToken);

    public Task CopyToAsync(StoredBackup backup, BackupJob job, Stream destination, CancellationToken cancellationToken = default) =>
        ReadAsync(backup, job, destination, cancellationToken);

    public async Task DeleteAsync(StoredBackup backup, BackupJob job, CancellationToken cancellationToken = default)
    {
        var tag = await ReadAsync(backup, job, Stream.Null, cancellationToken);
        if (tag == null || tag.IsWeak) throw new IOException(AgentText.Get("Без строгого ETag удаление копии WebDAV недоступно."));
        await RemoveAsync(backup.Location, tag, cancellationToken);
    }

    private async Task RemoveAsync(string path, EntityTagHeaderValue tag, CancellationToken token)
    {
        using var delete = new HttpRequestMessage(HttpMethod.Delete, path);
        delete.Headers.IfMatch.Add(tag);
        using var response = await SendAsync(delete, token);
    }
}
