internal static class Catalog
{
    private static readonly Dictionary<string, string> CategoryLabels = new(StringComparer.Ordinal)
    {
        ["session"] = "Сессии Windows", ["application"] = "Приложения", ["process"] = "Процессы",
        ["powershell"] = "PowerShell", ["administration"] = "Администрирование", ["diagnostic"] = "Диагностика",
        ["browser"] = "Браузер", ["directory"] = "Каталог", ["corporate"] = "Корпоративный источник",
        ["security"] = "Безопасность", ["test-screenshot"] = "Тестовый снимок", ["usb"] = "USB-накопители",
        ["print"] = "Печать Windows", ["keyboard"] = "Ввод с клавиатуры", ["clipboard"] = "Буфер обмена",
        ["screen"] = "Снимки экрана", ["screen-events"] = "Снимки при смене окна или вкладки",
        ["screen-continuous"] = "Непрерывная запись экрана", ["video"] = "Видео рабочего стола",
        ["camera"] = "Веб-камера", ["microphone"] = "Микрофон", ["network"] = "Сеть", ["mail"] = "Почта",
        ["messenger"] = "Мессенджеры", ["watermark"] = "Водяные знаки", ["conference"] = "ВКС-контроль",
        ["ai"] = "Контроль ИИ", ["file"] = "Файлы и передача"
    };

    private static readonly string[] FileOperations =
        ["file-created", "file-changed", "file-deleted", "file-renamed", "file-copied", "file-moved",
         "usb-file-copied", "usb-mass-copy", "usb-write-blocked", "print-shadow-captured"];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/catalog", Read).RequireAuthorization();
    }

    private static IResult Read(Store store, HttpContext http)
    {
        var categories = Devices.Categories.Select(key => new
        {
            key,
            label = CategoryLabels.GetValueOrDefault(key, key)
        }).ToArray();
        var actions = new[]
        {
            "process-started", "process-exited", "foreground-entered", "foreground-left", "foreground-observed",
            "session-observed", "keys-recorded", "text-copied", "files-copied", "image-copied", "screen-captured",
            "video-recorded", "camera-recorded", "microphone-recorded", "connection-opened", "udp-endpoint-observed",
            "dns-query", "mail-message", "page-opened", "request-completed", "file-downloaded", "file-uploaded",
            "form-submitted", "messenger-message", "conference-started", "conference-ended",
            "usb-volume-mounted", "usb-file-copied", "usb-mass-copy", "usb-write-blocked", "usb-device-blocked",
            "usb-device-readonly", "file-created", "file-changed", "file-deleted", "file-renamed",
            "interactive-logon", "interactive-logoff", "workstation-locked", "workstation-unlocked",
            "incident.created"
        };
        return Results.Ok(new
        {
            version = Administration.Version,
            schema = 52,
            categories,
            actions,
            fileOperations = FileOperations,
            sessionTypes = new[] { new { key = "console", label = "Локальный вход" }, new { key = "rdp", label = "Удалённый сеанс (RDP)" } },
            notificationKinds = new[] { "incident", "device", "integration", "system" },
            notificationSeverities = new[] { "info", "warning", "critical" },
            roles = new[] { "owner", "admin", "analyst" },
            workCalendar = new
            {
                mode = "timezone",
                note = "Учёт рабочего времени строится по activity-наблюдениям и часовому поясу экземпляра; отдельный календарь смен не ведётся."
            },
            licensing = new
            {
                mode = "self-hosted",
                perUserLicensing = false,
                note = "DLPsimple не ограничивает число пользователей по лицензионным ключам; учётные записи создаёт владелец."
            },
            catalogs = new
            {
                usbDeviceClasses = new[] { "flash", "external-disk", "cd-dvd", "mtp", "unknown" },
                retentionRules = "per-category rules in /retention-rules",
                dictionaries = new[] { "categories", "actions", "sessionTypes", "notificationKinds", "roles", "usbDeviceClasses" }
            }
        });
    }
}
