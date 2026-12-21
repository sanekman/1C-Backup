using SPBackup.Core;

namespace SPBackup.Desktop;

internal static class RunDiagnosis
{
    internal static bool Recovered(BackupRun run) => run.Status is (BackupRunStatus.PartiallySucceeded or BackupRunStatus.Failed or BackupRunStatus.Interrupted)
        && run.Destinations is { Count: > 0 } targets && targets.All(t => t.Record is not null)
        && targets.Any(t => t.RedeliveredUtc.HasValue);

    internal static string Explain(BackupRun run)
    {
        if (Recovered(run)) return "Повторная доставка завершена. Все назначения подтверждены. Исходная ошибка сохранена в истории."
            + (run.Backup?.FileSnapshot?.IsIncomplete == true ? " Внимание: в исходной копии есть пропуски." : "");
        if (run.Status == BackupRunStatus.Running) return "";
        var advice = new List<string>();
        if (run.Backup?.FileSnapshot?.IsIncomplete == true)
            advice.Add("Пропущены файлы. Откройте список пропусков, освободите файлы и создайте новую копию.");
        if (run.Issues is { } issues)
        {
            foreach (var issue in issues)
            {
                var message = issue.Code switch
                {
                    "DiskFull" => "Недостаточно места. Проверьте квоту, свободное место в рабочей папке и на диске назначения.",
                    "NetworkLogonFailed" => "Вход в сетевую папку отклонён. Обновите логин и пароль и проверьте доступ от имени службы.",
                    "NetworkCredentialConflict" => "Есть другое подключение к серверу. Согласуйте учётные данные для всех его папок.",
                    "AccessDenied" => "Отказано в доступе. Проверьте права исполнителя на чтение источника и запись в назначение.",
                    "FileBusy" => "Файл занят. Завершите работу с файлом и повторите копирование.",
                    "FileNotFound" => "Файл или папка не найдены. Проверьте путь и доступность диска для службы.",
                    "NetworkUnavailable" or "Timeout" => "Проверьте доступность узла и сетевой папки с компьютера агента.",
                    "TlsFailed" => "Проверьте имя сервера, срок действия сертификата и доверие к его издателю.",
                    "HttpFailed" => "Проверьте адрес сервера и права учётной записи по коду ответа HTTP.",
                    "RetentionFailed" => "Очистка не завершена. Проверьте права на удаление и целостность цепочки перед очисткой.",
                    _ => null
                };
                if (message is null) continue;
                var prefix = issue.DestinationIndex is int i ? $"Хранилище №{i+1}. " : "";
                if (issue.NativeCode is int code) prefix += $"Код {code}. ";
                advice.Add(prefix + message);
            }
        }
        if (run.CanRetryDelivery && run.Status != BackupRunStatus.PartiallySucceeded)
            advice.Add("Готовую копию можно отправить повторно из истории запусков. Проверьте доступ к хранилищам.");
        if (advice.Count == 0 && run.Status == BackupRunStatus.Failed)
            advice.Add("Новая копия не подтверждена. Проверьте источник и хранилища через «Проверить» и откройте журнал.");
        if (run.Status == BackupRunStatus.PartiallySucceeded)
            advice.Add(run.Configuration is null
                ? "Доставка подтверждена не везде. Устраните причину и повторите доставку из истории запусков."
                : "Доставка подтверждена не везде. Проверьте назначения и доступ через сервер управления.");
        if (advice.Count == 0) return "";
        return (run.Status == BackupRunStatus.Failed ? "Ошибка. " : "Внимание. ") + string.Join("\n", advice.Distinct());
    }
}
