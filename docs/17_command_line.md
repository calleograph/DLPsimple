# Командная строка процессов

Раздел описывает сбор командной строки запущенных процессов Windows: `process-started` из журнала Security (4688) с безопасным редактированием секретов. Источник идеи — `recon/stofcop/05_hidden_zones_monitoring.md` (контроль команд `cmd`/PowerShell/процессов) и `12_summary_for_builder.md`. Реализация, схема и тексты собственные.

## Назначение и политика

Командная строка позволяет видеть, какие аргументы и команды получил процесс (`powershell.exe -File ...`, `cmd.exe /c ...`, `curl.exe ...`), не привязываясь только к тексту сценария PowerShell 4104. Сбор включается явно:

- категория `process` должна быть отмечена в политике группы;
- параметр `commandLineCaptureEnabled` (по умолчанию `false`) включает передачу поля `commandLine`.

Сервер отклоняет публикацию политики с `commandLineCaptureEnabled=true` без категории `process`. На клиенте политика с выключенным параметром не добавляет командную строку в контекст. В UI редактора политики добавлен флажок «Собирать командную строку процессов (4688) с редактированием секретов».

## Сбор на клиенте

- `EventCollector` читает для Security 4688 оба имени поля — `ProcessCommandLine` и `CommandLine` (`ReadFields`); на разных сборках Windows заполняется одно из них.
- `WindowsEvents.Convert` добавляет `commandLine` в контекст `process-started` только при `policy.CommandLineCaptureEnabled == true`, используя `CommandLine`, если `ProcessCommandLine` пуст/отсутствует (0.35.2); для `process-exited` (4689) и других событий поле не передаётся.
- `CommandLineRedaction.Redact`:
  - удаляет управляющие символы (кроме табуляции), обрезает пробелы и ограничивает значение 1024 символами (усечение с `...`);
  - заменяет значения секретов на `***` для форм `password=…`, `passwd=…`, `pwd=…`, `secret=…`, `token=…`, `api_key=…`, `access_key=…`, `client_secret=…`, `authorization=…`, флагов `--password …`, `-Password …`, `/pwd …`, `--token …`, `--api-key …`, `--client-secret …` и заголовка `Authorization: Bearer …`.

Требования Windows: включён аудит создания процессов (`auditpol /set /subcategory:"Process Creation" /success:enable`) и параметр реестра `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\Audit\ProcessCreationIncludeCmdLine_Enabled=1` (DWORD). Без включения командной строки Windows событие 4688 приходит с пустым полем командной строки, событие принимается без `commandLine`.

## Сервер и интерфейс

- Миграция `044.sql` (schema 44): `policies.command_line_capture_enabled boolean NOT NULL DEFAULT false`.
- `PolicyInput`/`PolicyJson`/`InsertPolicy`/`RollbackPolicy` переносят флаг; старые версии политик получают `false` по умолчанию.
- `Devices.ValidateWindowsOperation` принимает `commandLine` только у события `process-started` с `source=windows-security`, `eventId=4688`, `result=observed`, при включённой политике; строка 1–1024 символа, без управляющих (кроме таба/переводов строк). Слишком длинная/управляющая строка в контексте отбрасывается; событие с `commandLine` при выключенной политике отклоняется целиком. Свойство `MetadataKeys` и проверка правил разрешают поле `commandLine` для правил (`equals`, `contains`, `regex`, словарь, детекторы).
- Отчёты: раздел по процессам включает `commandLine`; правила и симуляция видят поле; `server/wwwroot/pages.js` показывает секцию «Командная строка процесса», `workstation.js` — строку в таблице и карточке события, `governance.js` — подпись поля правила.

## Проверки

- Клиентские переносимые тесты: `CommandLineRedaction` (пароли, флаги, Bearer, управляющие символы, лимит 1024), отсутствие `commandLine` при выключенной политике, наличие редактированной строки при включённой, fallback поля `CommandLine` при пустом `ProcessCommandLine` (0.35.2).
- `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:cmdline`, миграция `044.sql`): отказ политики `commandLineCaptureEnabled=true` без `process`, сохранение и выдача агенту флага, приём `process-started` с `commandLine`, отказ `process-exited` с полем, отказ события при выключенной политике, отбрасывание слишком длинной строки, отображение в API.
- Живая проверка W002 (0.25.0, частичная): группа `cmdline-live` с категорией `process` и `commandLineCaptureEnabled=true` назначена W002; статус `windows-security` стал `ready`, события `process-started` (4688) доставлены в API, но `ProcessCommandLine` в 4688 не заполнялось до перезагрузки/перезапуска EventLog (перезагрузка не выполнялась, `AutoAdminLogon=0`).
- Живая проверка W002 (0.35.2, полная): W002 перезагружен (EventLog перезапущен, `ProcessCreationIncludeCmdLine_Enabled=1` DWORD, аудит Process Creation Success/Failure), сеанс `user1` восстановлен; ОС заполняет в 4688 поле `CommandLine` (не `ProcessCommandLine`). После установки 0.35.2 политика v56 (`process`, `applications=[*]`, `commandLineCaptureEnabled=true`) доставлена; задача `W002\user1` запустила дочерний `cmd.exe /c echo cmdline-live-0352 --password EdgeSecret0352`. Получено `process-started` (`ddcf330b-a5a0-c186-80c6-4cf4b03acdf8`, 13:21:07Z, запись 4688 №170985): `context.commandLine = "C:\\Windows\\System32\\cmd.exe" /c echo cmdline-live-0352 --password ***`, учётная запись `W002\user1`; секрет в событие не попал. До 0.35.2 пустая строка из `EventCollector.ToField` для отсутствующего поля мешала fallback `CommandLine` (0.35.1). После проверки политика возвращена к v42 (группа снята), тестовые задачи удалены, `AutoAdminLogon` отключён; пароль `user1` и локальное состояние клиента были переинициализированы для восстановления сеанса после перезагрузки (сеанс 1 вместо 34).

## Ограничения

- Только Windows и только 4688; события 4689/4656/4663 и WEF-источники командную строку не получают.
- `CommandLineRedaction` покрывает типовые формы; секреты в нестандартных форматах (`ConvertTo-SecureString "…"`, переменные окружения, base64/скрипты) могут остаться — политика должна учитывать чувствительность командной строки. Не включайте сбор без оценки приватности.
- Строка обрезается до 1024 символов; очень короткие/системные процессы могут не попасть в 4688; PowerShell 4104/4105/4106 остаётся отдельным источником.
- Требуется административная настройка аудита Windows; без неё статус источника `windows-security` может быть `ready`, но поле `commandLine` отсутствует.
