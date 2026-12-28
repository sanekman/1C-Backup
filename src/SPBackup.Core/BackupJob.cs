using System.Text.Json.Serialization;

namespace SPBackup.Core;

public enum DatabaseKind { OneCFile, SqlServer, PostgreSql, FilesAndFolders, WebDav }
public enum OneCBackupMethod { PlatformDump, FileArchive }
public enum FileBackupMode { Full, Incremental }

// Credentials belong in the Windows credential store, never in this document.
public sealed record BackupJob
{
    [JsonIgnore]
    internal DateTimeOffset? ScheduledForUtc { get; init; }
    [JsonIgnore]
    internal DeliveryOperation? Delivery { get; init; }

    // Execution provenance travels with the selected immutable job, never with its configuration JSON.
    [JsonIgnore]
    internal BackupConfigurationStamp? ExecutionConfiguration { get; init; }
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManagedSecretRequirements? ManagedSecrets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaximumBackupAgeHours { get; init; }
    public string Name { get; init; } = "";
    public DatabaseKind Kind { get; init; }
    public string Source { get; init; } = "";
    public string DestinationDirectory { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TemporaryDirectory { get; init; }
    public StorageKind StorageKind { get; init; } = StorageKind.LocalDirectory;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebDavStorageKey { get; init; }
    public FtpSettings? Ftp { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NetworkShareSettings? NetworkShare { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GoogleDriveSettings? GoogleDrive { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteGatewaySettings? RemoteGateway { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BackupDestination>? AdditionalDestinations { get; init; }

    [JsonIgnore]
    public IReadOnlyList<BackupJob> StorageJobs => new[] { this with { AdditionalDestinations = null, ManagedSecrets = null } }
        .Concat((AdditionalDestinations ?? []).Select(destination => destination.ApplyTo(this))).ToArray();
    public TimeOnly DailyAt { get; init; } = new(23, 0);
    public IReadOnlyList<TimeOnly>? AdditionalDailyTimes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CatchUpWithinMinutes { get; init; }
    public ScheduleKind ScheduleKind { get; init; } = ScheduleKind.Daily;
    public WeekDays DaysOfWeek { get; init; } = WeekDays.Monday;
    public string TimeZoneId { get; init; } = "UTC";
    public int KeepLast { get; init; } = 7;
    public bool Enabled { get; init; } = true;
    public bool ArchiveCopies { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArchivePasswordKey { get; init; }
    public OneCSettings? OneC { get; init; }
    public bool AllowOpenOneCDatabase { get; init; }
    public OneCBackupMethod OneCMethod { get; init; } = OneCBackupMethod.PlatformDump;
    public SqlServerBackupSettings? SqlServer { get; init; }
    public PostgreSqlBackupSettings? PostgreSql { get; init; }
    public FileBackupMode FileBackupMode { get; init; } = FileBackupMode.Full;
    public int FullBackupEvery { get; init; } = 7;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DayOfWeek? FullBackupDayOfWeek { get; init; }
    public WebDavSettings? WebDav { get; init; }

    [JsonIgnore]
    public bool IsFileSnapshot => Kind is DatabaseKind.FilesAndFolders or DatabaseKind.WebDav;

    [JsonIgnore]
    public bool ShouldArchiveCopy => ArchiveCopies && !IsFileSnapshot &&
        !(Kind == DatabaseKind.OneCFile && OneCMethod == OneCBackupMethod.FileArchive);

    [JsonIgnore]
    public IReadOnlyList<TimeOnly> ScheduledTimes => new[] { DailyAt }.Concat(AdditionalDailyTimes ?? []).Order().ToArray();

    [JsonIgnore]
    public string ScheduleDescription => ScheduleKind switch
    {
        ScheduleKind.Manual => AgentText.Get("Вручную"),
        ScheduleKind.SystemStartup => AgentText.Get("При запуске системы"),
        ScheduleKind.Daily => AgentText.Get("Ежедневно в ") + string.Join(", ", ScheduledTimes.Select(time => time.ToString("HH:mm"))),
        ScheduleKind.Weekly => AgentText.Get("По дням недели в ") + string.Join(", ", ScheduledTimes.Select(time => time.ToString("HH:mm"))),
        _ => AgentText.Get("Некорректное расписание")
    };

    public IReadOnlyList<string> Validate()
    {
        if (ManagedSecrets?.RemoteFolders == true && AdditionalDestinations?.Any(d => d == null) != true)
            return ManagedJobBindings.BindRemoteFolders(this, null).ValidateSettings(true);
        return ValidateSettings(false);
    }

    private IReadOnlyList<string> ValidateSettings(bool pendingRemoteAccess)
    {
        var errors = new List<string>();
        if (MaximumBackupAgeHours is < 1 or > 87600) errors.Add(AgentText.Get("Допустимый возраст копии: от 1 до 87600 часов."));
        if (Id == Guid.Empty) errors.Add(AgentText.Get("Не указан идентификатор задания."));
        if (string.IsNullOrWhiteSpace(Name)) errors.Add(AgentText.Get("Укажите название задания."));
        if (!Enum.IsDefined(Kind)) errors.Add(AgentText.Get("Неизвестный тип базы данных."));
        if (!Enum.IsDefined(FileBackupMode)) errors.Add(AgentText.Get("Неизвестный способ копирования файлов."));
        if (FullBackupDayOfWeek is { } fullDay && !Enum.IsDefined(fullDay)) errors.Add(AgentText.Get("Выберите корректный день недели для полной копии."));
        if (FullBackupEvery is < 1 or > 365) errors.Add(AgentText.Get("Полная копия должна создаваться не реже каждой 365-й копии и не чаще каждой первой."));
        if (Kind == DatabaseKind.FilesAndFolders && !Path.IsPathFullyQualified(Source ?? ""))
            errors.Add(AgentText.Get("Укажите полный путь к файлу или папке."));
        if (Kind == DatabaseKind.WebDav)
        {
            errors.AddRange(WebDavSettings.ValidateSource(Source));
            if (WebDav is null) errors.Add(AgentText.Get("Сохраните учётные данные WebDAV."));
            else errors.AddRange(WebDav.Validate());
        }
        if (string.IsNullOrWhiteSpace(Source)) errors.Add(AgentText.Get("Укажите источник базы данных."));
        if (TemporaryDirectory is not null && (string.IsNullOrWhiteSpace(TemporaryDirectory)
            || !Path.IsPathFullyQualified(TemporaryDirectory) || TemporaryDirectory.Any(char.IsControl)))
            errors.Add(AgentText.Get("Для временной папки укажите полный путь, например D:\\SP-Backup-Temp."));
        if (string.IsNullOrWhiteSpace(DestinationDirectory)) errors.Add(AgentText.Get("Укажите каталог резервных копий."));
        var destination = DestinationDirectory ?? "";
        if (!Enum.IsDefined(StorageKind)) errors.Add(AgentText.Get("Неизвестный тип хранилища."));
        if (NetworkShare is not null)
        {
            if (StorageKind != StorageKind.NetworkShare) errors.Add(AgentText.Get("Отдельный сетевой вход доступен только для сетевой папки UNC."));
            errors.AddRange(NetworkShare.Validate(destination));
        }
        if (StorageKind == StorageKind.NetworkShare &&
            (!destination.StartsWith(@"\\") || destination.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2))
            errors.Add(AgentText.Get(@"Для сетевого диска укажите UNC-путь, например \\server\share\backups."));
        if (StorageKind == StorageKind.WebDav && !ManagedSecretRequirements.WebDavFolder(destination))
            errors.Add(AgentText.Get("Укажите HTTPS-адрес папки WebDAV без пароля, параметров и фрагмента."));
        if (StorageKind == StorageKind.Ftp)
        {
            if (Ftp is null) errors.Add(AgentText.Get("Укажите настройки FTP-сервера."));
            else errors.AddRange(Ftp.Validate(pendingRemoteAccess));
            if (!destination.StartsWith('/') || destination.Contains('\\') ||
                destination.Any(char.IsControl) || destination.Split('/').Contains(".."))
                errors.Add(AgentText.Get("Для FTP укажите абсолютный каталог, например /backups, без переходов '..'."));
        }
        if (StorageKind == StorageKind.GoogleDrive)
        {
            if (GoogleDrive is null) errors.Add(AgentText.Get("Подключите Google Drive."));
            else if (!pendingRemoteAccess) errors.AddRange(GoogleDrive.Validate());
            if (!GoogleDriveSettings.IsId(destination)) errors.Add(AgentText.Get("Подключите папку Google Drive."));
        }
        if (StorageKind == StorageKind.RemoteGateway)
        {
            if (RemoteGateway is null) errors.Add(AgentText.Get("Подключите шлюз хранилища.")); else errors.AddRange(RemoteGateway.Validate());
            if (string.IsNullOrWhiteSpace(ArchivePasswordKey)) errors.Add(AgentText.Get("Для удалённого шлюза задайте пароль архива."));
        }
        if (AdditionalDestinations is not null)
        {
            if (AdditionalDestinations.Count > 7) errors.Add(AgentText.Get("Можно указать не более 8 хранилищ для одного задания."));
            for (var index = 0; index < Math.Min(AdditionalDestinations.Count, 7); index++)
            {
                var destinationSettings = AdditionalDestinations[index];
                if (destinationSettings is null) { errors.Add(AgentText.Get("Не заданы параметры дополнительного хранилища.")); continue; }
                var target = destinationSettings.ApplyTo(this);
                errors.AddRange(target.ValidateSettings(pendingRemoteAccess).Select(error => AgentText.Format("Хранилище {0}: {1}", index + 2, error)));
                if (target.StorageKind is StorageKind.LocalDirectory or StorageKind.NetworkShare && !Path.IsPathFullyQualified(target.DestinationDirectory))
                    errors.Add(AgentText.Format("Хранилище {0}: укажите полный путь к папке.", index + 2));
            }
            if (errors.Count == 0)
            {
                try
                {
                    var identities = StorageJobs.Select(target => target.StorageKind == StorageKind.Ftp
                        ? StorageAddress.Identity(target with { Ftp = target.Ftp! with { UseTls = false } }) : target.StorageKind is StorageKind.GoogleDrive or StorageKind.RemoteGateway or StorageKind.WebDav ? StorageAddress.Identity(target) : "file:" + (OperatingSystem.IsWindows()
                            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.DestinationDirectory)).ToUpperInvariant()
                            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.DestinationDirectory))));
                    if (identities.Distinct(StringComparer.Ordinal).Count() != AdditionalDestinations.Count + 1)
                        errors.Add(AgentText.Get("Одно и то же хранилище указано несколько раз."));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                { errors.Add(AgentText.Get("Укажите корректные пути хранилищ.")); }
            }
        }
        if (ArchivePasswordKey is not null)
        {
            if (string.IsNullOrWhiteSpace(ArchivePasswordKey) || ArchivePasswordKey.Length > 512 || ArchivePasswordKey.Any(char.IsControl))
                errors.Add(AgentText.Get("Укажите корректный идентификатор пароля архива."));
            if (!ArchiveCopies && !IsFileSnapshot && !(Kind == DatabaseKind.OneCFile && OneCMethod == OneCBackupMethod.FileArchive))
                errors.Add(AgentText.Get("Для шифрования копии включите архивацию в ZIP."));
        }
        if (KeepLast < 1) errors.Add(AgentText.Get("Нужно сохранять хотя бы одну успешную копию."));
        if (Kind == DatabaseKind.OneCFile)
        {
            if (!Enum.IsDefined(OneCMethod)) errors.Add(AgentText.Get("Неизвестный способ резервного копирования 1С."));
            if (OneCMethod == OneCBackupMethod.PlatformDump && OneC is not null) errors.AddRange(OneC.Validate());
        }
        errors.AddRange(ValidateSchedule());
        if (Kind == DatabaseKind.SqlServer && SqlServer is not null) errors.AddRange(SqlServer.Validate());
        if (Kind == DatabaseKind.PostgreSql)
        {
            var database = Source?.TrimStart() ?? "";
            if (database.Contains('=') || database.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
                || database.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
                errors.Add(AgentText.Get("Укажите имя базы PostgreSQL, а не строку подключения."));
            if (PostgreSql is not null) errors.AddRange(PostgreSql.Validate());
            if (PostgreSql?.CredentialKey is not null && (Source is null || Source == "*" || Source.Any(char.IsControl)))
                errors.Add(AgentText.Get("Для сохранённого пароля PostgreSQL укажите конкретное имя базы без управляющих символов."));
        }
        if (ManagedSecrets?.PostgreSql != null && (Kind != DatabaseKind.PostgreSql || !ManagedPostgreSqlSource.ValidDatabase(Source)))
            errors.Add(AgentText.Get("Проверьте имя базы и тип серверного задания PostgreSQL."));
        if (ManagedSecrets is { } required && (!required.Valid(1 + (AdditionalDestinations?.Count ?? 0))
            || required.NetworkDestinations.Any(i => StorageJobs.ElementAtOrDefault(i)?.StorageKind != StorageKind.NetworkShare)))
            errors.Add(AgentText.Get("Некорректные требования защищённого доступа серверного задания."));
        return errors;
    }

    public IReadOnlyList<string> ValidateSchedule()
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(ScheduleKind)) errors.Add(AgentText.Get("Неизвестный тип расписания."));
        if (CatchUpWithinMinutes is { } minutes && (minutes is < 1 or > 1440 || ScheduleKind is not (ScheduleKind.Daily or ScheduleKind.Weekly)))
            errors.Add(AgentText.Get("Для пропущенного запуска укажите от 1 до 1440 минут и ежедневное или недельное расписание."));
        if (ScheduleKind != ScheduleKind.SystemStartup && AdditionalDailyTimes?.Count > 47) errors.Add(AgentText.Get("Укажите не более 48 запусков в день."));
        if (ScheduleKind != ScheduleKind.SystemStartup && AdditionalDailyTimes is not null && (AdditionalDailyTimes.Contains(DailyAt)
            || AdditionalDailyTimes.Distinct().Count() != AdditionalDailyTimes.Count))
            errors.Add(AgentText.Get("Время каждого запуска должно быть уникальным."));
        if (ScheduleKind == ScheduleKind.Weekly && (DaysOfWeek == WeekDays.None || ((int)DaysOfWeek & ~127) != 0))
            errors.Add(AgentText.Get("Выберите хотя бы один корректный день недели."));
        try { BackupSchedule.ResolveTimeZone(TimeZoneId ?? ""); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        { errors.Add(AgentText.Get("Укажите существующий часовой пояс.")); }
        return errors;
    }
}
