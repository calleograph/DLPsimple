# Изменения

## 0.35.4 — закрытие хвостов 0.35.3: установка, удаление и переход под KES

- **Установка/обновление при активном агенте (0.35.4)**: установщик EXE в `PrepareToInstall` после остановки службы завершает оставшиеся процессы `DLPsimple.Client.exe`; MSI в действии `stop` также завершает агентов перед заменой файлов. После установки службы `AutoUpdateClient.ps1 -Install` регистрирует задачу и запускает агентов в активных интерактивных сеансах. Это устраняет необходимость вручную останавливать службу/клиент перед ручной установкой и оставлять профиль без агента после MSI/EXE.
- **Удаление при активном агенте**: `DeviceControlService.ps1 -Uninstall` и `MsiActions.ps1 -Mode uninstall` завершают процессы `DLPsimple.Client.exe` до удаления файлов; MSI-действие `stop` делает это перед заменой файлов. На доменном стенде W002 подтверждено: ранее uninstall при активном пользовательском агенте оставлял файлы/запись автозапуска, теперь EXE/MSI удаляют файлы, службу, обе задачи и запись автозапуска, сохраняя `client.json` и общую регистрацию.
- **Устойчивость автообновления**: `AutoUpdateClient.ps1 -Install` при ошибке регистрации новой задачи удаляет повреждённую задачу и повторяет регистрацию (сценарий `0x80070057` после удаления KES); `-Apply` при неудаче пишет в `auto-update.log` строки `failed:` и `installed <версия>`, перезапускает службу/агентов в `finally` и завершает задачу кодом `1`. Автоматический A/B-откат не реализован и отложен: установщик Inno при сбое копирования откатывает файлы сам, `Apply` возвращает агента в работу; отдельный набор предыдущих бинарников не хранится.
- **Удалённая установка**: `RemoteInstaller.cs` и `scripts/remote-install.py` после установки проверяют наличие задачи `DLPsimple Agent Update` с действиями `-Download`/`-Apply` и отсутствие `DLPsimple Auto Update`; после удаления проверяют отсутствие обеих задач. Сообщение об успешной установке в веб-журнале и утилите явно содержит `DLPsimple Agent Update (2 действия)`; веб-раздел и описание задачи используют новое имя.
- **Ручной переход с 0.35.2–0.35.3 под KES**: администратору достаточно скачать подписанный установщик и выполнить в PowerShell администратора `Start-Process .\DLPsimple-Setup-win-x64.exe -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru`; установщик сам сохранит `client.json`, остановит службу и агентов, удалит `DLPsimple Auto Update`, зарегистрирует `DLPsimple Agent Update` с двумя действиями и запустит агентов. Команда и проверка описаны в `client/README.md` и `docs/LIMITATIONS.md`.
- **KES**: в `docs/LIMITATIONS.md` зафиксирован конкретный триггер PDM (сетевой запрос и запуск установщика в одном процессе PowerShell) и рекомендация администратору при более жёсткой политике — доверенное исключение для скрипта/задачи обновления на стороне KES; код не обходит AV/EDR.
- **Проверки**: CI, Release-сборки, `test-installer.ps1` и `test-msi.ps1` с созданием живой устаревшей задачи перед установкой/удалением; живая проверка W002 (домен 00-0.ru): ручной переход 0.35.2 → 0.35.4, EXE-удаление, MSI 0.35.3 установка/обновление 0.35.4/удаление, активные агенты обоих сеансов, KES без новых карантинных записей/событий 4662, автообновление и очередь 0. Подробности — `docs/TESTING.md`.

## 0.35.3 — автообновление двумя процессами и новая задача `DLPsimple Agent Update`

- **Причина `0x80070015` на W002**: Kaspersky Endpoint Security (PDM) помечал `AutoUpdateClient.ps1` и скачанный установщик как `PDM:Trojan.Win32.Generic`, завершал задачу `DLPsimple Auto Update` (`2147942421`) и удалял скрипт, пакет и задачи, ссылавшиеся на скрипт. После этого регистрация задачи с прежним именем отклонялась Task Scheduler (`0x80070057`). Проверка фазы загрузки без запуска установщика и отдельного локального запуска установщика подтвердила: детект возникает, когда один процесс PowerShell одновременно обращается к сети и запускает установщик.
- **Двухфазное обновление**: `AutoUpdateClient.ps1` разделён на фазы `-Download` (читает машинную регистрацию, запрашивает `/api/v1/device/update`, скачивает пакет, проверяет размер, SHA-256, Authenticode-подпись, отпечаток подписанта, `ProductName`/`ProductVersion` и сохраняет пакет с манифестом в `%ProgramData%\DLPsimple\pending-update`) и `-Apply` (без сетевых запросов повторно проверяет манифест, SHA-256, подпись и версию, штатно останавливает службу и агентов, запускает установщик, проверяет установленную версию, удаляет pending-файлы и перезапускает службу и агентов). Вызов без параметров выполняет только фазу загрузки.
- **Задача и совместимость**: установщик EXE, MSI, утилита удалённой установки и тесты используют задачу `DLPsimple Agent Update` с двумя последовательными действиями `-Download` и `-Apply`; при установке и удалении удаляется устаревшая задача `DLPsimple Auto Update`. Задача регистрируется от `SYSTEM` каждые 30 минут.
- **Проверки**: клиентские unit-тесты, сборки .NET, `node --check`, Windows CI (`test-installer.ps1` проверяет два действия задачи и удаление обеих задач), MSI-тест; живая проверка W002 с принудительной версией плана: `downloaded 0.35.2` → `installing 0.35.2 from 0.35.1` → `updated 0.35.1 -> 0.35.2`, `LastTaskResult=0`, KES не создавал новых карантинных записей, скрипт и задача сохранились. Выпуск v0.35.3 (run `50532432214`, `test-authenticode`) опубликован 19.12.2026 20:04:25Z; после импорта пакета W002 обновился 0.35.2 → 0.35.3 (`downloaded 0.35.3` 20:14:06Z → `installing 0.35.3 from 0.35.2` 20:14:12Z → `task-registered` 20:14:31Z → `updated 0.35.2 -> 0.35.3` 20:14:33Z), `LastTaskResult=0`, плановый запуск 20:19:19Z–20:19:30Z записал `current 0.35.3`, KES без новых карантинных записей и событий 4662; служба и агенты Running, устройство online 0.35.3, очередь 0.

## 0.35.2 — использовать `CommandLine` при пустом `ProcessCommandLine`

- **Исправление fallback 4688**: `Convert.ToString(null)` в `EventCollector.ToField` возвращает пустую строку, поэтому `ProcessCommandLine ?? CommandLine` в 0.35.1 не срабатывал при отсутствующем поле. Теперь `WindowsEvents.Convert` выбирает `CommandLine`, если `ProcessCommandLine` пуст или состоит из пробелов (`string.IsNullOrWhiteSpace`); редактирование секретов прежнее. Переносимый тест обновлён под пустое `ProcessCommandLine`.
- **Проверки**: клиентские unit-тесты (fallback с `ProcessCommandLine=""`), Release-сборки, Release-workflow; живая проверка W002 (0.35.2) — `process-started` 4688 (`ddcf330b…`) с `commandLine="C:\\Windows\\System32\\cmd.exe" /c echo cmdline-live-0352 --password ***`: секрет отредактирован, политика v56 затем снята (v42), `AutoAdminLogon` отключён.

## 0.35.1 — чтение командной строки 4688 из поля `CommandLine`

- **Исправление 4688**: `EventCollector` для Security 4688 запрашивает и `ProcessCommandLine`, и `CommandLine`; `WindowsEvents.Convert` берёт первое непустое значение (`ProcessCommandLine ?? CommandLine`) и применяет прежнее редактирование секретов `CommandLineRedaction`. На Windows-сборке W002 после перезагрузки EventLog журнал заполняет поле `CommandLine` (а не `ProcessCommandLine`), поэтому исходный код 0.25.0–0.35.0 не передавал `commandLine` в живом потоке. Добавлен переносимый тест fallback `CommandLine` с редактированием пароля.
- **Проверки**: клиентские unit-тесты (включая новый fallback), Release-сборки сервера/клиента/утилизатора, `tests/server-smoke.py` (схема не меняется, schema 51), Release-workflow. Живая проверка W002 (0.35.1) показала, что при отсутствующем поле `ProcessCommandLine` `ToField` возвращает пустую строку и `??` не переключается на `CommandLine`; исправлено в 0.35.2.

## 0.35.0 — каталог справочников, /readonly/ и CLI

- **Каталог (`GET /api/v1/catalog`)**: доступен любой действующей роли консоли; возвращает версию/schema 51, категории с русскими подписями (`Devices.Categories`, включая `conference`/`watermark`), известные действия, `fileOperations`, `sessionTypes` (`console`/`rdp`), `notificationKinds` (`incident`/`device`/`integration`/`system`), важности, роли, `workCalendar`, `licensing` (self-hosted без per-user лицензий), `usbDeviceClasses`.
- **Read-only дашборд**: `GET /readonly/` отдаёт HTML-страницу без редактирования; без сессии предлагает вход, с сессией показывает пользователя/роль/организацию и сводку `/api/v1/overview` (версия, устройства, онлайн, события, инциденты). Стили и скрипт вынесены в `/readonly.css` и `/readonly.js`, страница работает под строгой CSP без inline-кода.
- **CLI**: `scripts/dlpsimple` — `help`, `version`, `health` (по `DLP_ORIGIN`), `status`, `update-info`, `backups`, `backup`, `restore`, `prune`, `logs`; использует существующие скрипты и `release.env`.
- **Сверка серверного добора**: `docs/27_server_parity.md` — таблица соответствия пунктам слепка (9 конфигураций/163 поля, 308 фильтров, справочники `incident_*`/`feedbacktype`/`fileoperationtype`/`ACL`/`analytics_session*`, рабочий график, `django_settings`, обратные счётчики, лицензии, 29 уведомлений, `/readonly/`, новый/старый UI, CLI, CA/PKI) с решениями и причинами; вендорские таблицы/энумы не копируются.
- **Проверки**: `tests/server-smoke.py` (`GET /catalog` без входа `401`, набор справочников/категорий/действий для аналитика и владельца; `/readonly/` без inline-кода и статические ассеты), Release-сборки, `node --check`, `bash -n`; живая проверка dlp1 (0.35.0) выполняется после публикации: `/catalog`, `/readonly/`, `scripts/dlpsimple`.

## 0.34.0 — массовое копирование на USB и отправка кнопкой в веб-мессенджерах

- **Массовое копирование на USB**: миграция `051.sql` (schema 51) добавляет `policies.usb_mass_copy_enabled`, `usb_mass_copy_files` (2–1000, 20) и `usb_mass_copy_window_seconds` (10–3600, 300); `DeviceControlEngine` считает успешные `usb-file-copied` по устройству в окне и при достижении порога формирует `windows-usb-control`/`usb-mass-copy` с контекстом устройства, `fileCount` и `windowSeconds` (повтор не чаще окна на устройство); сервер (`WindowsAssetAudit.ValidateUsbControl`) принимает событие только при включённом флаге и `fileCount >= usbMassCopyFiles`, проверяет окно/инициатора, метка «Массовое копирование файлов на внешний носитель»; поля политики в UI и API.
- **Веб-мессенджеры**: расширение Chromium 0.5.1 (`content.js`) фиксирует исходящее сообщение не только по Enter, но и по нажатию кнопки отправки (`button`, `[role=button]`, submit/button input) — текст берётся из связанного `textarea`/`contenteditable`/input, дубликаты в пределах 1,5 с подавляются; тест `client/browser/test.mjs` проверяет кнопку и Enter.
- **Документация**: `docs/26_usb_mass_copy.md` — массовое копирование, классификация ВНИ (flash/external-disk/cd-dvd/mtp/unknown), RDP/сессии (уже реализованы: WTS + 4624/4634/4647/4800/4801, logonType 2/10/11/12) и причины по offline-тому (`block`) без minifilter / Outlook MAPI / десктопным мессенджерам.
- **Проверки**: клиентские unit-тесты (поля `usbMassCopy*`, значения по умолчанию), `node client/browser/test.mjs`, `tests/server-smoke.py` (политика и валидация `usb-mass-copy`), Release-сборки, `node --check`; живая проверка W002 (0.34.0) — массовое копирование и кнопка отправки в браузере.

## 0.33.0 — водяные знаки и ВКС-контроль

- **Водяные знаки**: категория `watermark` и поля политики `watermarkOpacity` (0–255, 96), `watermarkFontSize` (10–80, 24), `watermarkAngle` (0–90, 30), `watermarkRefreshSeconds` (60–1800, 60), миграция `050.sql` (schema 50); при активном разрешённом приложении клиент показывает поверх экрана полупрозрачный оверлей с именем ПК, учётной записью и локальным временем (обновление по периоду, не перехватывает ввод); статус `watermark` в heartbeat.
- **ВКС-контроль**: категория `conference`, поле `conferenceApplications` (1–50 процессов, по умолчанию `teams.exe`, `ms-teams.exe`, `zoom.exe`, `webex.exe`, `trueconf.exe`, `vkteams.exe`, `skype.exe`); `ConferenceMonitor` фиксирует `conference-started` и `conference-ended` с приложением и `durationMs`, сервер валидирует событие по политике (только разрешённые процессы, длительность 1–86 400 000 мс, без лишних полей), отображает метки и статус `conference` в heartbeat/покрытии; добавлены каналы в покрытие источников и подписи UI.
- **UI**: редактор политики — параметры водяного знака и список приложений ВКС; категории «Водяные знаки» и «ВКС-контроль» в фильтрах и карточках; подписи источников `windows-conference`/`windows-watermark`.
- **Проверки**: клиентские unit-тесты (десериализация и значения по умолчанию, старт/завершение ВКС только для разрешённых приложений), `tests/server-smoke.py` на чистом образе (валидация политики и событий ВКС, метки), Release-сборки, `node --check`; живая проверка W002 (0.33.0) — оверлей и события ВКС.

## 0.32.0 — эксплуатационные хвосты: автоочистка диска и уточнение политик видео

- **Автоочистка комплектов**: `scripts/install-release.sh` при свободном месте ниже порога `DLP_MIN_RELEASE_FREE_MIB` (по умолчанию 3 ГиБ) удаляет старые каталоги `v*` в каталоге комплектов, оставляя `DLP_KEEP_RELEASE_BUNDLES` (по умолчанию 2) самых новых, затем повторно проверяет минимальный порог 1 ГиБ (`1 048 576` КиБ).
- **Ротация бэкапов**: `scripts/backup.sh` после успешного бэкапа оставляет `DLP_KEEP_BACKUPS` (по умолчанию 4) самых новых `dlpsimple-*.gpg` в каталоге архивов (минимум 2), не затрагивая текущий архив и посторонние файлы.
- **Хост-очистка**: `scripts/prune-host-artifacts.sh` удаляет старые `/opt/dlpsimple/v*` (кроме текущей версии из `release.env`, `DLP_KEEP_OPT_VERSIONS`=2), старые бэкапы (`DLP_KEEP_BACKUPS`=4) и старые теги образа `ghcr.io/calleograph/dlpsimple-server` (кроме текущего контейнера, `DLP_KEEP_SERVER_IMAGES`=2), затем `docker image prune -f`; выводит `df -h /`.
- **Документация**: `docs/15_video_camera_microphone.md` — полный перечень параметров видео/камеры/микрофона, `silentModeEnabled` (0.31.0) и актуальные ограничения; ссылки на `docs/02_legal_flags.md`, `docs/24_stealth_and_selfdefense.md`.
- **Проверки**: `bash -n` скриптов, Release-сборки, `tests/server-smoke.py` на чистом образе (схема не меняется); живая проверка dlp1/W002 (0.32.0) — обновление и очистка диска.

## 0.31.0 — тихая установка, защита от закрытия и тихий режим

- **Политика**: миграция `049.sql` (schema 49) добавляет `policies.silent_mode_enabled` и `policies.tamper_protection_enabled` (boolean, по умолчанию false); поля в JSON политики, `PolicyInput`, `InsertPolicy`, rollback и редакторе политики; активные модули и флаги всегда видны администратору в консоли/heartbeat/аудите.
- **Тихий режим (`silentModeEnabled`)**: клиент скрывает значок в трее, окно статуса и индикатор «Идёт запись» при записи видео/камеры/микрофона; категории сбора остаются явными; `ClientPolicy.UserIndicatorsVisible`/`TrayVisible`.
- **Защита от закрытия (`tamperProtectionEnabled`)**: служба `DLPsimpleDeviceControl` (LocalSystem) раз в 3 с проверяет активные сеансы (`WTSEnumerateSessionsW`) и перезапускает завершённый `DLPsimple.Client.exe` в сеансе пользователя (`WTSQueryUserToken`/`CreateProcessAsUserW`), не дублируя процесс и не вмешиваясь в сеанс 0; SCM failure actions; администратор может выключить политику/остановить службу.
- **Установщик**: `/STEALTH=1` выставляет `hidden:true` в `client.json`, создаёт `stealth.flag`, скрывает запись в «Установленных приложениях», задаёт службе нейтральное отображаемое имя; `/TAMPER=1` создаёт `tamper.token` (24 случайных байта, ACL SYSTEM/Administrators) и `tamper.flag`; при `tamper.flag` удаление (`unins000.exe /TOKEN=…`, `DeviceControlService.ps1 -Uninstall -Token`) требует токен; `ConfigureAgentProtection.ps1` и `VerifyUninstallToken.ps1`.
- **Правовые границы**: `docs/02_legal_flags.md` переоткрывает три механики с ограничениями (без драйверов, без обхода AV/EDR/администратора, без скрытия от администратора), `docs/24_stealth_and_selfdefense.md`.
- **Проверки**: клиентские unit-тесты (`silentModeEnabled`/`tamperProtectionEnabled`, `TamperGuard.NeedsLaunch`, синтетические события `EtwFileMonitor`: корни/инициатор/блокировка USB), `tests/server-smoke.py` (миграция `049.sql`: запись/выдача/значения по умолчанию), Release-сборки, `node --check`, PowerShell parser, Inno/CI; живая проверка W002 (0.31.0) — политика, статусы в heartbeat, перезапуск агента после завершения процесса, тихий режим; после проверки политика снята.

## 0.30.0 — СКУД: импорт проходов из CSV

- **Схема**: миграция `048.sql` (schema 48): `users.pass_number` (уникальный индекс по `lower(pass_number)` для непустых) и таблица `skud_events` (`id`, `occurred_at`, `turnstile`, `card`, `account_name`, `imported_by`, `created_at`, уникальность `(occurred_at, turnstile, card)`).
- **API**: `POST /api/v1/skud/import` (право `manage`) принимает `{content}` CSV UTF-8 до 256 КиБ и 1000 строк данных с колонками `timestamp,turnstile,card` (заголовок необязателен, поля в кавычках по RFC 4180, timestamp ISO 8601 → UTC); валидация всех строк до импорта (ошибка `400` без частичного импорта), дубликаты игнорируются, карта сопоставляется с `users.pass_number`; ответ `{rows, imported, duplicates, matched}`, аудит `import_skud_csv`. `GET /api/v1/skud/events?q=&limit=` возвращает `{total, matched, items}` с поиском по турникету/карте/пользователю.
- **Пользователи**: `GET /users` отдаёт `passNumber`; `POST /users` принимает `passNumber`, `PATCH /users/{id}` — `passNumber` (нормализация к верхнему регистру, 1–64 буквы/цифры/`._-`, пусто очищает, дубликат — `409`), изменение только пропуска не сбрасывает сеансы.
- **UI**: раздел «Управление → СКУД» (импорт вставкой CSV или файлом UTF-8, итог, журнал проходов с поиском, пометка несопоставленных карт); в «Учётных записях» показывается пропуск и добавлено поле «Пропуск СКУД».
- **Проверки**: `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (миграция `048.sql`): `passNumber` (создание/дубликат/обновление), отказы CSV, импорт с кавычками/дубликатом/сопоставлением/UTC, список/поиск, аудит; Release-сборки и `node --check`; живая проверка dlp1 (0.30.0) — в отчёте выпуска.

## 0.29.0 — Power BI и прямой SQL: представление analytics_events

- **Представление**: миграция `047.sql` (schema 47) создаёт `analytics_events WITH (security_barrier=true)` — метаданные событий (время, устройство/хост/тип источника, категория/источник/действие/результат, учётная запись/имя/сеанс, субъектное устройство, назначенная учётная запись, поля инициатора ETW/печати). Зашифрованный контекст событий, снимки, записи, материалы и вложения в представление не входят.
- **Доступ**: документация `docs/22_bi_sql_access.md` — создание отдельной роли PostgreSQL только с `SELECT ON analytics_events`, подключение Power BI через шлюз/туннель без публикации порта 5432 в Интернет; порт PostgreSQL штатно не публикуется. OLAP-куб/`/analytics/*` не воспроизводится.
- **Проверки**: миграция применяется на чистом HTTPS/PostgreSQL 17 в `tests/server-smoke.py`; Release-сборки; живая проверка dlp1 (0.29.0) — временная роль только для чтения, выборка строк из `analytics_events`, отказ чтения базовой таблицы `events`, удаление роли.

## 0.28.0 — интеграции: Syslog/CEF и частный УЦ приёмника

- **Syslog/CEF**: проверка интеграции `syslog` отправляет синтетическое CEF-сообщение `DIAGNOSTIC` (RFC 5424 + TLS), доставка инцидента — `CEF:0|DLPsimple|DLPsimple|<версия>|INCIDENT|DLP incident|<severity>` с `externalId`, `cs1`/`cs2` (ID инцидента/события) и `outcome`; действие/приложение события и контекст в SIEM не передаются. Экранирование CEF — `Cef.Line`.
- **Частный УЦ для Syslog**: `POST /integrations` принимает `caPem` (1–8 сертификатов УЦ, до 64 КиБ) для `syslog` наравне с `ldaps`; TLS-проверка приёмника строит цепочку с `CustomRootTrust` по профильному УЦ, проверяет имя хоста и срок действия; неверный PEM/не-УЦ отклоняется с `400`; в UI добавлено поле «УЦ приёмника Syslog».
- **Остаточные направления среза 7**: AD/ALD Pro покрываются LDAPS-профилями (ALD Pro — LDAP-совместимый каталог); ICAP, внешний ML-сервер (речь/лица/биометрия) и краулеры SMB/NFS не развёрнуты по причинам в `docs/21_integrations_syslog_cef.md` и `docs/LIMITATIONS.md`; Power BI/прямой SQL и СКУД CSV вынесены в под-срез 7B (`docs/22_bi_sql_access.md`, `docs/23_skud_import.md`).
- **Проверки**: Release-сборки сервера/клиента/утилизатора, `node --check`, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (проверки `caPem` Syslog/Webhook и хранения Syslog-интеграции с УЦ), `tests/integration-flows-smoke.py` (CEF в Syslog-сообщении инцидента); живая проверка dlp1 (0.28.0) с локальным TLS-приёмником — в отчёте выпуска.

## 0.27.0 — кластер/ClickHouse-гибрид: месячные шарды событий

- **Месячные агрегатные шарды**: миграция `046.sql` (schema 46, таблица `event_shards`); `POST /api/v1/event-shards` с `month=ГГГГ-ММ` создаёт в PostgreSQL таблицу `event_shard_YYYYMM` с агрегацией событий `events` за UTC-месяц по дню, устройству, категории, источнику и действию (`day`, `device_id`, `category`, `source`, `action`, `events`), сохраняет строки, размер (`pg_total_relation_size`), оценку сырого объёма и автора; повтор — `409`, неверный месяц — `400`, сборка блокируется транзакционным advisory-lock и пишет аудит `build_event_shard`.
- **Управление шардами**: `GET /api/v1/event-shards` возвращает месяцы сырых событий (`rawRows`, `rawBytes`, `firstAt`, `lastAt`) и метаданные шарда; `DELETE /api/v1/event-shards/{month}` удаляет агрегатную таблицу и запись с аудитом `delete_event_shard`, не затрагивая сырые события `events`; повтор — `404`. Сырые события, дела, инциденты, записи и отчёты продолжают работать без изменений.
- **UI**: раздел «Эксплуатация → Шарды событий» — таблица месяцев, объём сырых событий, таблица/строки/размер шарда, форма постройки шарда за месяц и удаление с подтверждением.
- **Ограничения и кластер**: полноценный ClickHouse-кластер, Dask, шардирование сырых событий по узлам и pgBackRest/реплика не развёрнуты на одноузловом стенде; требования и границы зафиксированы в `docs/20_cluster_shards.md` и `docs/LIMITATIONS.md`. Гибридный слой работает поверх PostgreSQL; перевод `events` на партиционирование требует перестройки внешних ключей и нагрузочного стенда.
- **Проверки**: Release-сборка сервера, `node --check`, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:shards`, миграция `046.sql`): список месяцев, сборка `2025-01`, повтор `409`, отказы `400/403`, удаление с сохранением сырого события и аудитом, повторное удаление `404`. Живая проверка dlp1 (0.27.0) — в `docs/20_cluster_shards.md` и отчёте выпуска.

## 0.26.0 — буфер обмена: файлы и изображения; UDP-сокеты сети

- **Буфер обмена (файлы и изображения)**: миграция `045.sql` (schema 45: `policies.clipboard_files_enabled`, `policies.clipboard_images_enabled`, по умолчанию false; требуют категорию `clipboard`); `ClipboardMonitor` передаёт `files-copied` (приложение, число файлов 1–100, до 20 имён без путей и содержимого) и `image-copied` (SHA-256 PNG, размер байт до 16 МиБ, ширина/высота до 8192, без пикселей); `ClipboardMetadata.FileNames` нормализует имена; серверная валидация, метки, поля правил, отчёты и UI показывают метаданные; `text-copied` сохранён. Проверки: клиентские unit-тесты, `tests/server-smoke.py` (миграция `045.sql`) — отказы флагов без категории, приём/отказы событий, отчётные поля.
- **UDP-сокеты сети**: `NetworkMonitor` опрашивает `GetExtendedUdpTable` (владелец PID) и отправляет `windows-network`/`udp-endpoint-observed` с `protocol=udp`, приложением, PID, `localAddress`, `localPort`, `networkService` (сеанс текущего пользователя, исключения приложений и лимит событий); удалённый адрес не передаётся (таблица UDP его не содержит). Серверная валидация, метка, отчёт/UI `localAddress`, `tests/server-smoke.py` (приём/отказы); WLAN/SSID и содержимое UDP остаются ограничениями. Проверки: Release-сборки, клиентские тесты, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:clipboard`, миграция `045.sql`), живая проверка W002 (0.26.0) — clipboard file/image и UDP-сокет.

## 0.25.0 — командная строка процессов с редактированием секретов

- **Сбор**: Windows-клиент при включённой политике `commandLineCaptureEnabled` (категория `process`) читает поле `ProcessCommandLine` события Security 4688 и добавляет в контекст процесса `commandLine` до 1024 символов. Перед отправкой `CommandLineRedaction` удаляет значения паролей/токенов/ключей в формах `password=…`, `--password …`, `/token …`, `Authorization: Bearer …` и заменяет их на `***`, удаляет управляющие символы и ограничивает длину.
- **Политика и сервер**: миграция `044.sql` (schema 44: `policies.command_line_capture_enabled`, по умолчанию `false`); `commandLineCaptureEnabled` нельзя включить без категории `process`. Валидация событий принимает `commandLine` только у `windows-security`/`process-started`/`4688` при включённой политике, ограничивает длину 1024 и управляющие символы; отчётный раздел, поля правил (`commandLine`), метки и UI показывают командную строку в хронологии, карточке события и правилах. В `server-smoke` добавлены проверки политики, приёма, отказа при выключенной политике и отбрасывания слишком длинной строки.
- **Проверки**: Release-сборки сервера и клиента, переносимые клиентские тесты (включая `CommandLineRedaction`), `node --check`, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:cmdline`, миграция `044.sql`). Живая проверка W002 (0.25.0): группа `cmdline-live`, `windows-security: ready` и доставка 4688 `process-started` подтверждены; ОС не заполняла `ProcessCommandLine` без перезагрузки/перезапуска EventLog (настройка реестра вступает в силу после перезагрузки), поэтому непустая `commandLine` на W002 не подтверждена — подробности и очистка в `docs/17_command_line.md`.

## 0.24.1 — Linux- и macOS-агенты (исправление shellcheck)

- Исправлены замечания ShellCheck SC2015 в `agent/linux/agent-install.sh` и `agent/macos/agent-macos.sh` (проверка наличия аргументов и перезагрузка LaunchDaemon через `if`); функциональность 0.24.0 не менялась. Выпуск 0.24.0 не опубликован: job Shell lint остановил Signed release до подписи и публикации.
- **Проверки выпуска**: release run `50463858785` (`test-authenticode`) опубликован https://github.com/calleograph/DLPsimple/releases/tag/v0.24.1; dlp1 обновлён операцией `6db6fb46-9b33-4502-8ab8-101764ac8ce5` (schema 43), импорт клиента `d65baca1-84f6-4329-b925-983fc06c09e6`; W002 автообновление 0.23.1 → 0.24.1 (08:30:31Z → 08:30:49Z), служба Running, агенты в сеансах 0 и 34. Живая проверка Linux-агента в контейнере Ubuntu 24.04 (systemd, Xvfb/openbox/xterm, xclip): установка `agent-install.sh`, регистрация `dlp-linux-test`, политика `linux-live` v43, все 6 источников `ready`, 10 событий в API и веб-консоли (preload created/opened/renamed/deleted, log-changed, foreground-observed `dlpliveapp`, command-observed, text-copied, session-started), очередь 0; тестовый контейнер и устройство удалены. macOS — код и 16 unit-тестов.

## 0.24.0 — Linux- и macOS-агенты

- **Unix-агент**: `agent/unix/dlpsimple_agent.py` (стандартная библиотека Python 3) регистрирует устройство с `platform=linux|macos`, получает групповую/общую политику, отправляет события батчами и heartbeat со статусами источников; поддерживает `unixPaths`/`unixLogPaths`/`unixExcludedApplications`, резервные серверы (`backupServers`) с переключением только при сетевых ошибках/5xx, очередь JSONL с правами 0600.
- **Linux**: `agent/linux/preload.c` (прозрачный `LD_PRELOAD`: `open/openat/creat/unlink/rename` → JSON-строки), `agent/linux/agent-install.sh` (сборка preloader, `/etc/ld.so.preload`, конфиг 0600, systemd-юнит, обёртка `dlpsimple-agent`); сборщики `linux-preload`, `linux-file`, `linux-logfile`, `linux-window` (X11 `xprop` `_NET_ACTIVE_WINDOW`/`WM_CLASS`), `linux-tty` (история shell), `linux-clipboard` (`xclip`), `linux-session` (`who`).
- **macOS**: `agent/macos/agent-macos.sh` (установка, LaunchDaemon `com.dlpsimple.agent`, команды `start|stop|restart|status|logs|backup-server|server|version|uninstall`), сборщики `macos-file`, `macos-logfile`, `macos-window` (`osascript`), `macos-tty`, `macos-clipboard` (`pbpaste`), `macos-session`.
- **Сервер и UI**: миграция `043.sql` (schema 43): `source_kind` `linux`/`macos`, поля политики `unixPaths`/`unixLogPaths`/`unixExcludedApplications` с валидацией; `POST /enroll` принимает `platform`; строгая валидация событий `UnixAgent` (файлы/логи/окна/команды/буфер/сеансы); Linux/macOS-устройства в общем списке и карточке станций, фильтре хронологии, покрытии `linux-*`/`macos-*`, отчётах («Рабочие станции Linux и macOS»), метках действий, полях правил и политики; UI-поля политики и контекста событий. Лимит регистраций `/enroll` — 60 запросов в минуту на IP (было 30) для корпоративного NAT и стенда.
- **Проверки**: 16 unit-тестов `agent/unix/tests/test_agent.py`; `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (миграция `043.sql`): валидация политики, регистрация `platform=linux|macos`, отказы некорректных событий/путей, приём и метки Linux/macOS-событий, покрытие и видимость устройств; Release-сборки сервера и клиента, `node --check`. Живая проверка Linux-агента в контейнере рядом с dlp1: установка, preloader, `WM_CLASS`, TTY, лог-файлы, буфер, сеанс, heartbeat и события через API/консоль; macOS — код и unit-тесты, живой macOS-хост на стенде отсутствует.

## 0.23.1 — исправление захвата микрофона и отправки записей

- **Микрофон**: `MicrophoneRecorder` переведён на NAudio 2.2.1 `WaveInEvent` (16 бит, моно, устройство ввода по умолчанию) вместо ручного цикла `winmm` с блокирующим ожиданием. Ожидание буфера ограничено длительностью фрагмента и тайм-аутом, ошибки устройства возвращают статус `microphone-unavailable`, а не зависание `recording`; офлайн-очередь и WAV PCM не изменились.
- **Отправка записей**: записи выбираются до отправки пакета событий и загружаются только после подтверждения всех ожидающих событий (`storage.Count == 0`), поэтому событие записи уже существует на сервере. Постоянные отказы загрузки записи (400/409/413/422) удаляют осиротевший артефакт, 404 (событие ещё не доставлено) повторяется на следующей синхронизации.
- **Проверки**: живая проверка W002 с реальной камерой Logitech C270 HD WebCam и микрофоном Realtek в сеансе 34: загрузка `video`/`camera` (DLPmedia) и `microphone` (WAV 4 с, 16 кГц, 128 044 байта, ненулевой PCM-сигнал, RMS ≈ 302), очередь записей и ошибок пуста; тестовые политика и записи удалены, политика восстановлена. Release-сборки сервера и клиента, клиентские unit-тесты, `node --check` и серверный smoke 0.23.0 перепроверены.

## 0.23.0 — видео рабочего стола, веб-камера и микрофон

- **Каналы и политика**: категории `video`, `camera`, `microphone` (по умолчанию выключены), 17 параметров длительности/интервала/частоты/качества/размера, `videoTarget=screen|window`, частота микрофона; валидация всех диапазонов; явный индикатор записи у пользователя и статусы модулей в heartbeat/покрытии.
- **Клиент**: `ScreenVideoRecorder` (GDI, экран/активное окно), `CameraRecorder` (OpenCvSharp4/DirectShow, тестовый источник по env), `MicrophoneRecorder` (winmm PCM 16 бит, тестовый тон по env), `MediaContainer` (собственный MJPEG-контейнер `DLPmedia` и WAV), `MediaCaptureCoordinator`, `RecordingIndicator`, шифрованная офлайн-очередь (64 записи/256 МиБ) и идемпотентная отправка.
- **Сервер и UI**: миграция `042.sql` (schema 42): таблица `recordings` и `recording_retention_days`; строгая валидация событий и контейнеров; загрузка/идемпотентность; скачивание с `investigate` и аудитом; список/удаление записей с защитой дел/инцидентов; счётчики в устройствах; покрытие каналов; отчёты и правила-шаблоны; плеер DLPmedia/WAV и диалог «Видео и звук»; метки аудита.
- **Проверки**: клиентские unit-тесты (политика, контейнер DLPmedia, WAV, очередь), `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:recording`, миграция `042.sql`), Release-сборки и `node --check`; живая проверка W002 — видео экрана вживую, камера/микрофон через тестовые источники (физические камера/микрофон на стенде отсутствуют).

## 0.22.1 — надёжность ETW-атрибуции инициатора

- **Ожидание ETW-события**: буфер реального времени `Microsoft-Windows-Kernel-File` сбрасывается раз в секунду, поэтому окно поиска инициатора в `EtwFileMonitor.Lookup` увеличено с 800 до 2500 мс — файловые операции, пришедшие после `FileSystemWatcher`, больше не публикуются с `active-user-fallback` из-за таймаута.
- **Фильтрация и сопоставление**: из подписки исключены события чтения (`0x1EF0` вместо `0x1FF0`), пути проверяются по сырому NT-префиксу до нормализации и аллокаций, а карты `FileObject`/`FileKey`/`IRP` очищаются при повторном использовании ядра (Create/NameCreate для неотслеживаемых файлов); запись по `FileObject` принимается только от того же PID. Это исключает массовые ложные записи и подмену инициатора при переиспользовании хэндлов.
- **Проверки**: Release-сборки сервера и клиента без предупреждений, переносимые клиентские тесты, `node --check` модулей консоли; живая проверка W002 (0.22.1) подтвердила атрибуцию `etw` для создания/изменения/переименования/удаления файлов, попытки записи на USB и `print-owner` для печати после длительной работы и серии операций.

## 0.22.0 — ETW-атрибуция инициатора файловых операций, USB и печати

- **LocalSystem-служба и ETW**: `EtwFileMonitor` (`Microsoft.Diagnostics.Tracing.TraceEvent` 3.1.30) открывает real-time сессию `DLPsimple-KernelFile-Etw` провайдера `Microsoft-Windows-Kernel-File` только при разрешённых категориях `file`/`usb`; ID 10/11/12/16/24/26/27/30 сопоставляют создание/изменение/переименование/удаление и `OperationEnd`; пути `\Device\HarddiskVolumeN` переводятся через `QueryDosDevice`, а PID процесса — в SID, сеанс и имя EXE через токен. `file-ops` из LocalSystem-службы заменяет пользовательскую атрибуцию (пользовательский `FileSystemWatcher` остаётся резервным), `usb-file-copied` получает инициатора из ETW, при `STATUS_MEDIA_WRITE_PROTECTED` создаётся `usb-write-blocked`. Для печати владелец задания `Win32_PrintJob` получает `initiatorSource=print-owner`. Статус `etw`/`etwError` виден в `usb-control-status.json` и heartbeat; отключение категорий закрывает сессию.
- **Сервер**: миграция `server/Sql/041.sql` (`initiator_account`, `initiator_account_name`, `initiator_session`, `initiator_process_id`, `initiator_application`, `initiator_source` в `events`), строгая валидация `initiatorPid`/`initiatorApplication`/`initiatorSource`, новое действие `usb-write-blocked`, шаблон правила `usb-write-blocked`; поля инициатора в правилах, отчётах, метках и ответе API; канал покрытия `etw`; привязка верхнеуровневых account/session к фактическому инициатору (инциденты и хронология показывают `user2`, а не учётку агента).
- **UI и прозрачность**: подписи полей инициатора, статуса `etw`, источник «ETW-атрибуция инициатора», пояснение в панели «Активные модули политики»; новые поля в конструкторе правил и отчётах.
- **Проверки**: клиентские тесты (`InitiatorInfo.Apply` и политики), `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:etw`, миграция `041.sql`), Release-сборки сервера и клиента; живая проверка W002: файловые операции `00-0\gpt-audit` при активном агенте `W002\user1`, копирование и попытка записи на виртуальный USB-носитель, печать `W002\user2` — события и инциденты показывают фактического пользователя. Ограничения (PID приложения печати, offline-том `block`, pre-write и массовое копирование без minifilter, `active-user-fallback`) — `docs/14_etw_attribution.md`.

## 0.21.1 — исправление чтения таблицы TCP в сетевом мониторе

- Живая проверка 0.21.0 на W002 выявила, что DNS-запросы, письма Thunderbird и события расширения Chromium доставляются, но события `windows-network` / `connection-opened` не появляются. Причина: `NetworkMonitor.ReadTcpRows` начинал строки таблицы `GetExtendedTcpTable` со смещения `(index + 1) * rowSize` (24/56 байт), тогда как после 4-байтового заголовка счётчика первая строка расположена по смещению `sizeof(int) + index * rowSize` (4 байта для IPv4/24 для IPv6); из-за сдвига состояние соединения не совпадало с `Established`. Исправлено чтение IPv4/IPv6-строк с корректного смещения, адреса IPv4 разбираются из байтов.
- Порог опроса `NetworkMonitor` снижен с 2000 до 1500 мс: таймер выборки срабатывает каждые 2000 мс, и при пороге 2000 мс часть тиков пропускалась (фактически опрос раз в 4 с). Теперь таблица читается на каждом тике; период выборки остаётся 2 с, поэтому очень короткие соединения по-прежнему могут не попасть в выборку.
- Проверки: Release-сборки сервера и клиента, переносимые клиентские тесты, `node client/browser/test.mjs`; выпуск `v0.21.1` (run `50388519994`, `test-authenticode`) и CI пройдены, стенд dlp1 обновлён операцией `2b903f0f-e1be-400c-a03c-6cc260c8200d`, пакет клиента импортирован операцией `81654aa0-4b7a-4590-9b56-0485e9f9c312`, W002 автообновлён 0.21.0 → 0.21.1 (`ProductVersion 0.21.1+93aa827d1cd8ca23e66370e6b46f28c84ce1d4d4`). Живая проверка 0.21.1 зафиксировала `connection-opened` для `curl.exe` → `192.168.1.131:8080` (`http`, PID 18628, локальный порт 51804) и `scthost.exe` → `34.49.115.129:443` (`https`) с атрибуцией `W002\user1`, сеанс 34, письмо Thunderbird `Synthetic mail 0.21.1` с base64-текстом, а также события браузера и веб-мессенджера (`messenger-message`, `file-downloaded`, `form-submitted` без значений полей, `request-completed`, `page-opened`). Серверная схема и API не менялись (schema 40). После проверки политика возвращена к исходной версии 34, тестовые артефакты удалены.

## 0.21.0 — сеть, почта, мессенджеры и веб без TLS-интерцепции

- **Сеть и DNS**: категория `network`, `WindowsNetworkMonitor` собирает установленные TCP-соединения процессов текущего сеанса (`GetExtendedTcpTable`, опрос 2 с) с классификацией служб (`http`, `https`, `smtp`, `imap`, `pop3`, `ftp`, `dns`, `proxy`, `vpn`, `p2p`, `other`) и DNS-запросы из журнала `Microsoft-Windows-DNS-Client/Operational` (событие 3008, атрибуция по SID); исключения приложений/доменов, лимит событий в минуту, статус `network`, события `windows-network`, покрытие и отчёты.
- **Почта**: категория `mail`, `MailMonitor` читает новые письма Thunderbird из mbox-файлов профиля (заголовки, текст до 4000 символов, число/имена вложений, направление и протокол), события `windows-mail` / `mail-message` с DPAPI-состоянием смещений.
- **Веб**: управляемое расширение Chromium 0.5.0 добавляет `file-downloaded`, `file-uploaded` (без содержимого), `form-submitted` (типы и число полей без значений и паролей) и `messenger-message` для исходящих сообщений веб-мессенджеров на узлах из `webCommunicationHosts`; сохранена серверная привязка браузера.
- **Сервер и UI**: миграция `server/Sql/040.sql` (поля политики `networkExcludedApplications`, `networkExcludedDomains`, `networkMaxEventsPerMinute`, `webCommunicationHosts`), строгая валидация новых источников/действий, категории и метки, покрытие каналов `network`/`mail`, раздел отчёта «Сеть, почта и веб-коммуникации», шаблоны правил `mail-with-attachment`, `messenger-keyword`, `network-vpn`, поля политики и шаблоны в консоли, документация `docs/13_network_mail_web.md`.
- **Проверки**: клиентские unit-тесты (политика, классификация, MIME/mbox), `node client/browser/test.mjs`, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:network1`, журнал `/tmp/opencode/test-server-network1.log`), Playwright `ui-check-network-021.cjs`; живая проверка W002 — см. `docs/13_network_mail_web.md`. TLS-интерцепция, поля форм/пароли и содержимое файлов не собираются.

## 0.20.3 — штатная остановка службы перед автообновлением

- Живая проверка автообновления 0.20.1 → 0.20.2 на W002 выявила дефект `AutoUpdateClient.ps1`: скрипт останавливал все процессы `DLPsimple.Client.exe` через `Stop-Process -Force`, включая службу `DLPsimpleDeviceControl`. Диспетчер служб фиксировал сбой (событие 7031) и перезапускал службу через 5 секунд во время установки; Inno Setup не мог заменить занятый `System.Collections.Concurrent.dll` и при `/SUPPRESSMSGBOXES` завершался с кодом 5 с откатом. В 0.20.3 служба останавливается штатно (`Stop-Service` с ожиданием состояния `Stopped`) до завершения оставшихся процессов агентов; при сбое установки служба и агенты перезапускаются в `finally`. Установщик дополнительно выдерживает 6 секунд и повторно останавливает службу перед копированием файлов, поэтому обновление с уже установленных 0.20.0–0.20.2 (где работает старый скрипт) тоже проходит без перезапуска службы диспетчером. В `scripts/release/test-installer.ps1` добавлен контроль порядка остановки службы и процессов.
- Проверки: Release-сборки сервера и клиента, клиентские тесты, `node --check`, `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:0203`); Windows CI установщика EXE/MSI/утилиты; живая проверка W002: штатная установка 0.20.2 (exit 0), затем автообновление 0.20.2 → 0.20.3 через `DLPsimple Auto Update` (без `failed`: `installing 0.20.3 from 0.20.2` → `task-registered` → `updated 0.20.2 -> 0.20.3`), служба Running, агенты перезапущены, устройство онлайн (policy 32, очередь 0).

## 0.20.2 — исправление USB-enforcement, спулер в службе и владелец задания печати

- **USB-enforcement исправлен по живой проверке**: в 0.20.1 WMI-вызов `ManagementObject.InvokeMethod("Offline"/"SetAttributes")` не менял состояние диска, но служба считала ограничение применённым и отправляла `usb-device-blocked`/`usb-device-readonly`. В 0.20.2 ограничения применяются через `DeviceIoControl`/`IOCTL_DISK_SET_DISK_ATTRIBUTES` (`OFFLINE`/`READ_ONLY`), состояние читается через `MSFT_Disk`; событие применения создаётся только после успеха, ошибка остаётся в `lastError`, `cd-dvd`/`mtp` не дают ложного enforcement, WPD-узел `SWD\WPDBUSENUM\...USBSTOR...` отфильтрован от MTP.
- **Права спулера и владелец задания печати**: `PrintSpoolMonitor` перенесён в LocalSystem-службу `DLPsimpleDeviceControl` (ручные ACE на `spool\PRINTERS` не нужны, статус `printSpool` в `usb-control-status.json` и heartbeat `print-spool`); пользовательский агент оставляет резервный монитор при недоступной службе. Владелец задания определяется через `Win32_PrintJob` (ближайшее `TimeSubmitted`), SID — `NTAccount`, сеанс — через WTS; копия загружается службой через общую очередь.
- **Проверки**: `client/tests` (включая `UsbPolicy` для `cd-dvd`/`mtp`), Release-сборка сервера и клиента; на W002 (обновлённая сборка 0.20.2) проверены виртуальный USB-контроллер по USB/IP (`usbip-vudc` + `g_mass_storage`, подписанный `USBip-0.9.8.1-x64`): `monitor`/`block`/`readonly`, белые списки по классу/серийнику/VID-PID, исключение пользователя, `allow`/`block` ВНИ, `usb-file-copied`, mount/unmount; печать запущена через приостановленный PDF24 от `gpt-audit` при активном `W002\user1` и атрибутирована `00-0\gpt-audit` (сеанс 0), копия 65 536 байт совпала с SHA-256; Firefox в RDP-сеансе `user2`: пароль не записан, обычное поле записано (`firefox.exe`). Физическая флешка и реальная физическая клавиатура на стенде отсутствуют, чек-лист сохранён в `docs/12_usb_device_control.md`/`docs/05_keyboard_module.md`. Серверная схема не менялась (schema 39).

## 0.20.1 — управление USB и реестр внешних носителей (ВНИ)

- **Служба `DLPsimpleDeviceControl`**: входит в `DLPsimple.Client.exe` (`--device-control`), работает от LocalSystem, получает политику с токеном устройства, кэширует её под DPAPI LocalMachine, ведёт статус `usb-control` в heartbeat и локальную очередь событий; устанавливается Inno/MSI и обновляется вместе с агентом.
- **Режимы USB**: `monitor`, `block` (перевод диска в автономный режим через `MSFT_Disk.Offline`), `readonly` (`SetAttributes IsReadOnly`); белые списки по серийному номеру, VID/PID и префиксу ID, по классам `flash`/`external-disk`/`cd-dvd`/`mtp`; исключения по пользователю/группе (SID или `ДОМЕН\пользователь`). При остановке службы и отключении категории ограничения снимаются (fail-safe).
- **ВНИ**: миграция `039.sql`, таблица `external_media` с серийными номерами, классификацией, ответственным, описанием и режимом доступа; страница «Внешние носители» и API `GET/PATCH /api/v1/external-media`; режимы носителей доставляются агентам как `usbMediaRules`.
- **События и правила**: новый источник `windows-usb-control` (`usb-volume-mounted/unmounted`, `usb-device-blocked`, `usb-device-readonly`, `usb-file-copied`), строгая серверная валидация, русские подписи, поля отчётов, канал покрытия `usb-control`, шаблоны правил `usb-device-blocked` и `usb-file-copied`.
- **Исправление клавиатуры**: Edge/Chromium мог записать первые символы пароля и затем подавить обычное поле из-за устаревшего кэша UI Automation; в 0.20.0 состояние `IsPassword` опрашивается фоновым таймером каждые 50 мс. Закрыты хвосты 0.19.2 по спулеру и атрибуции документированы с планом.
- **Установщик**: служба регистрируется через `New-Service` вместо `sc create` (исправлена ошибка командной строки в установщике, выявленная CI); установка, запуск и удаление службы проверяются в Windows CI (`test-installer.ps1`, `test-msi.ps1`).
- **Проверки**: полный `tests/server-smoke.py` на чистом образе, клиентские тесты `UsbPolicy`, Playwright `ui-check-usb-020.cjs`, Windows CI установки/удаления службы; живая проверка на W002 (физический USB-том отсутствует — явный чек-лист в `docs/12_usb_device_control.md`).

## 0.19.2 — точный признак усечения теневых копий спулера

- `PrintSpoolMonitor` помечает теневую копию задания печати как усечённую (`shadowTruncated = true`), если на момент захвата файл спулера достиг предела `shadowMaxBytes` или читался во время роста; ранее быстрый захват при ровно достигнутом лимите мог ошибочно отмечать копию полной.
- Серверная проверка загрузки допускает для усечённой копии равенство заявленного размера и сохранённых байт (файл мог ещё дописываться в спулере), по-прежнему требуя совпадения `sha256` и запрещая заявленный размер меньше сохранённого.
- Проверки: Release-сборки сервера и клиента, переносимые тесты, полный `tests/server-smoke.py` на чистом образе и живая проверка печати на W002.

## 0.19.1 — исправления мониторов файлов и спулера по живой проверке

- `FileOperationMonitor`: после ошибки наблюдения, удаления и повторного появления корневого каталога или временной недоступности монитор заново создаёт `FileSystemWatcher` на следующем опросе и возвращает статус `ready`; ранее статус `watch-unavailable` мог сохраняться даже после смены области.
- `PrintSpoolMonitor`: отдельный таймер 100 мс сокращает задержку захвата быстрых заданий печати; один файл спулера даёт одно событие (повторные `Changed` и рост файла не создают дублей), после исчезновения файла путь освобождается для следующих заданий. Содержимое по-прежнему ограничено `shadowMaxBytes` и читается best-effort, пока задание находится в спулере.
- Проверки: Release-сборки сервера и клиента, переносимые клиентские тесты, повторная живая проверка W002 после обновления.

## 0.19.0 — теневые копии файлов и печати, файловые операции и лёгкий установщик

- **Теневые копии файлов и печати**: политика `fileShadowCopyEnabled`, `printShadowEnabled`, `shadowMaxBytes` (1 КиБ–8 МиБ); шифрованное хранение в `shadow_copies` (миграция `038.sql`), сверка размера и SHA-256 при загрузке и скачивании, ссылка на скачивание в событиях с правом `investigate` и аудитом `view_shadow_copy`; шаблон правила `file-archive` по расширению архива.
- **Файловые операции**: клиентский `FileOperationMonitor` (`FileSystemWatcher` по `fileScopes`): создание, изменение, удаление и переименование файлов с дебаунсом, ограничением потока событий и статусами; локальная зашифрованная очередь теневых копий с лимитом 64 объекта/32 МиБ и пакетной выгрузкой.
- **Печать и съёмные носители**: наблюдение за спулером `*.SPL` (`windows-print-spool`) с честным статусом доступа и съёмные тома (`windows-usb-device`: подключение/отключение, метка, ФС, серийный номер); новые каналы `file-ops`, `print-spool`, `usb-device` в покрытии, полях отчётов и русских подписях.
- **Установщик и клавиатура**: UI Automation определения парольных полей переведён с WPF на компактную COM-обёртку `UiaFocus`; публикация клиента `win-x64` уменьшилась с ~172 до ~119 МБ, установщик возвращается к ~37 МБ вместо ~53 МБ. Живая приёмка 0.18.0 на W002 закрыла занятый буфер, RDP-сеанс, смену пользователя, экран блокировки и парольные поля; подробности — `docs/05_keyboard_module.md`, `docs/09_clipboard_live_test.md`.
- **Проверки**: полный `tests/server-smoke.py` и `tests/keyboard-screen-smoke.py` на чистом образе, Release-сборки и переносимые клиентские тесты, Playwright `ui-check-shadow-019.cjs`, живая проверка на W002 (`docs/11_shadow_copies.md`).

## 0.18.0 — расширение DLP: клавиатура и приватность, отчёты, инциденты, API и вебхуки

- **Клавиатурный модуль**: фильтры приложений (`keyboardApplications`, `keyboardExcludedApplications`), привязка к приложению/сеансу/пользователю, подавление ввода в полях паролей (Win32 `ES_PASSWORD`, UI Automation `IsPassword`, менеджеры паролей), экране входа и заблокированном сеансе; аудит изменений политики; канал `keyboard` в покрытии источников.
- **Буфер обмена**: новый сборщик текста с привязкой к приложению и сеансу, серверная валидация и категория `clipboard`, покрытие источников, правила и отчёты.
- **Правила и DLP-детекторы**: логика условий И/ИЛИ, группы, описания, до 8 условий, готовые шаблоны правил, симуляция на исторических событиях; встроенные детекторы `ru-inn`, `ru-snils`, `bank-card`, `email`, `password-like`.
- **Политики**: шаблоны политик «Базовый аудит», «DLP-контроль», «Контроль ИИ-клиентов»; панель активных модулей; поля фильтров клавиатуры в редакторе.
- **Инциденты**: приоритет, группа/очередь, ответственный, решение, комментарии, массовые действия, архив и восстановление, статистика; защита событий и снимков открытых инцидентов от retention и очистки, запрет удаления устройства с открытыми инцидентами.
- **Отчёты и УРВ**: конструктор сохранённых отчётов (события, активность, рабочее время по наблюдениям, инциденты), предпросмотр JSON, экспорт CSV/HTML, расписание и SMTP-рассылка фоновым воркером, шаблоны отчётов.
- **Уведомления и хранение**: центр уведомлений с прочтением, фоновый контроль состояния устройств/интеграций, правила хранения по категориям событий.
- **Публичный API и Webhook**: ключи с правами `events.read`, `incidents.read`, `reports.read`, выключатель `apiEnabled` (по умолчанию выключен), публичные маршруты чтения событий/инцидентов и запуска отчётов; интеграция `webhook` с HMAC-SHA256 подписью, очередью и повторами; проверка подключения.
- **Проверки**: полный `tests/server-smoke.py` и `tests/keyboard-screen-smoke.py` на чистом HTTPS/PostgreSQL 17, Release-сборки сервера и клиента, переносимые клиентские тесты и Playwright-проверки интерфейса.

## 0.17.1 — исправление отправки длительных наблюдений

- Устранена ошибка `event-upload-failed` на рабочих станциях: сервер принимал наблюдения активности и простоя длительностью до 20 минут, но ограничение таблицы `workstation_observations` в PostgreSQL допускало только 60 секунд. Сегмент длиннее минуты приводил к ошибке транзакции, весь пакет очереди повторялся и не отправлялся. Миграция `032.sql` приводит ограничение БД к 20 минутам (1 200 000 мс).
- В `tests/server-smoke.py` добавлена регрессионная проверка максимального 20-минутного сегмента и его сохранения в базе; значение 1 200 001 мс по-прежнему отклоняется валидацией.
- Накопленная очередь на станции отправляется автоматически после обновления сервера — переустановка или обновление агента для исправления не требуется.

## 0.17.0 — имена пользователей вместо SID и активность пользователя

- Клиент Windows при каждом heartbeat передаёт известные имена профилей из списка профилей Windows (SID → `ДОМЕН\пользователь`). Сервер хранит соответствие для устройства (миграция `031.sql`), подставляет имя в новые события и снимки и дописывает имя в уже накопленные записи. В интерфейсе вместо машинного SID везде показывается имя пользователя; если имя ещё не сопоставлено, выводится «Пользователь не определён», а не код.
- Действия событий стали понятными: «Активным приложением выбрано: Проводник (explorer.exe)», «Приложение Блокнот (notepad.exe) оставалось активным», «Запущено приложение …», «Введён текст в приложении …», «Завершена печать на принтере …», «Сеанс Windows: простой/активность» и другие. Распространённые программы показываются с русским названием и именем EXE, служебные коды действий и результатов заменены русскими подписями, машинные SID скрыты из основных полей.
- Поиск в Хронологии ищет пользователя по имени или части логина среди событий за период, в том числе если пользователь работал на нескольких компьютерах. При выборе пользователя открывается сводка «Что делал пользователь»: активные приложения с временем и переключениями, введённый текст с приложением и компьютером, задания печати и снимки экрана. Сводка пересчитывается при смене периода.
- Снимок экрана открывается в окне с подписью: компьютер, пользователь и время. Список снимков компьютера и карточка события также показывают имя пользователя вместо SID.
- В отчётах по делу и выгрузках в поле учётной записи выводится имя пользователя; технический SID остаётся внутренним идентификатором API.

## 0.16.1 — плотная раскладка для небольших экранов

- На экранах до 760 и 560 px уменьшены поля панелей, заголовков, кнопок и зазоры между блоками; заголовки страниц выровнены по левому краю, основное действие остаётся рядом с заголовком.
- Короткие поля, фильтры, даты и списки чекбоксов перестроены в две колонки, быстрый доступ в обзоре — в две колонки, сводка рабочей станции — в три колонки. KPI Центра отчётов заполняют строки без пустых ячеек, обзорные показатели выстраиваются в одну строку без одиночного блока.
- В мобильных таблицах первая ячейка стала заголовком строки, остальные поля уплотнены. Уменьшены отступы в диалогах, временной шкале, календаре, установке агента и телеметрии; поля ввода на мобильных получили 16 px против автоприближения iOS, цели нажатия сохранены около 40 px.
- Быстрый поиск в Хронологии получил короткую подсказку «Действие или результат», чтобы она не обрезалась на узких экранах.

## 0.16.0 — UX-аудит: установка в три шага, быстрый поиск и меньше кликов

- «Удалённая установка» стала страницей «Установка агента»: сверху три шага и две основные кнопки — скачать единый пакет агента и утилиту. Старый способ через серверные задания убран в свёрнутый блок «Установка через задания сервера (старый способ)», полнота функций сохранена. Такой же блок установки добавлен в начало «Пакетов Windows».
- Обзор системы: карточки показателей стали ссылками на соответствующие разделы, добавлен показатель открытых инцидентов, в быстром доступе первым пунктом — «Установка агента», а при отсутствии станций появляется шаг «Установить первого агента». Пустой список устройств ведёт на установку пакета и утилиты вместо упоминания ключей.
- Хронология: над таблицей появился быстрый поиск по действию/результату и кнопки периода «За сутки / 7 дней / 30 дней»; строки таблицы открывают подробности события кликом или клавишей Enter, кнопка «Подробнее» сохранена.
- Создание расследования из события: название и основание уже заполнены по событию — дело можно создать одним нажатием. В инцидентах добавлены быстрые переходы статуса («Взять в работу», «Решён», «Открыть заново») и кнопка «В дело» прямо из инцидента.
- Политики: основные поля остались на виду, а заголовки окон, каталоги файлов, печать, параметры снимков, ИИ и поля корпоративного источника собраны в свёрнутый блок «Дополнительные параметры». В Центре отчётов KPI-плитки стали ссылками на связанные разделы.
- Журнал аудита: добавлены русские названия новых и ранее не подписанных действий (пакет агента, удаление по срокам, синхронизация каталога, снимки приложений и другие).

## 0.15.0 — прямая установка агентом без ключей и сервера в утилите

- Логика утилиты удалённой установки исправлена: она больше не входит в консоль по логину/TOTP и не создаёт серверные задания. Утилита подключается к каждому Windows-хосту напрямую по SMB (`ADMIN$`) с локальным администратором, копирует сформированный пакет и запускает установку от имени `SYSTEM` через временную службу. Пароль не сохраняется и очищается после операции.
- «Пакет агента» в разделе «Пакеты Windows» теперь один для всех компьютеров: ZIP с установщиком и `client.json`, содержащим адрес сервера и скрытый ключ автоматической регистрации (`enrollmentKey`). Персональные ключи и срок действия не выдаются; один и тот же пакет можно устанавливать на все ПК через утилиту или распаковать и запустить локально.
- Сервер поддерживает многоразовый ключ автоматической регистрации из пакета (миграция `030.sql`): агент при первом запуске сам регистрируется и сохраняет машинную регистрацию в `%ProgramData%\DLPsimple\shared`, поэтому остальные профили компьютера переиспользуют её без повторной регистрации. Одноразовые ключи ручной регистрации сохранены.
- Агент передаёт текущее имя хоста в каждом heartbeat, и сервер обновляет имя компьютера в центре: после переименования Windows новое имя отображается в устройствах, событиях и расследованиях без переустановки. Клиент дополнительно использует блокировку машинной регистрации при одновременном запуске нескольких профилей.
- Утилита принимает ZIP-пакет, папку или EXE с `client.json` рядом, проверяет адрес сервера и наличие автоматической настройки, поддерживает проверку DNS/SMB 445, установку и удаление агента, добавление ПК вручную, диапазоном IPv4/CIDR и из AD (`NetServerEnum`).

## 0.14.0 — утилита удалённой установки, встроенные инциденты и компактная консоль

- Добавлена портативная утилита Windows `DLPsimple-InstallerTool-vX.Y.Z-win-x64.exe` (WinForms, один self-contained EXE): вход в консоль по логину/паролю/коду TOTP без сохранения секретов, выбор пакета EXE или MSI, добавление компьютеров вручную, диапазоном IPv4/CIDR или из Active Directory (`NetServerEnum`), проверка DNS и SMB 445, установка и удаление агента через задания `/operations`, таблица статусов и журнал. Учётная запись установки вводится перед каждым заданием и очищается после постановки; пароль и TOTP очищаются после входа. Утилита подписывается вместе с установщиком, включается в каталог пакетов (`toolName`/`toolSha256`/`toolSize`/`toolDownloadUrl`) и доступна для скачивания из разделов «Пакеты Windows» и «Удалённая установка».
- Добавлена операция `uninstall_windows`: обработчик останавливает агент, запускает штатный деинсталлятор EXE или `msiexec /x` для MSI, удаляет задачу `DLPsimple Auto Update` и запись автозапуска, затем проверяет отсутствие исполняемого файла агента. Серверная удалённая установка поддерживает MSI; отчёт задания показывает прогресс и итог по каждой цели.
- Миграция `029.sql`: поля устройства `host_domain`, `ip_addresses`, `active_account` (передаются heartbeat-сигналом и показываются в таблице устройств и карточке компьютера), признак `content_rules.builtin` и шесть встроенных малошумящих правил: секрет в буфере ИИ-клиента, очистка журнала безопасности Windows, добавление в группу администраторов (`-512`/`-544`), подозрительная команда PowerShell 4104, остановка передачи документным шлюзом и нечитаемый документ Postfix. Инциденты шлюза и Milter по решениям `blocked`/`unscannable` создаются через `ContentRules.RecordOutcome` после решения, а не предварительным сопоставлением.
- PowerShell 4104: клиент передаёт ограниченный `scriptText` (до 4096 символов, управляющие символы кроме перевода строки и табуляции удаляются), сервер принимает его только для `script-block-processed` категории `powershell` источника Windows; текст команды показывается в карточке события, таблице телеметрии и диалоге подробностей, встроенное правило ищет подозрительные конструкции.
- Интервалы активности и фокуса теперь публикуются сегментами от 10 до 20 минут: короткие измерения не засоряют хронологию, длительные интервалы делятся по 20 минут.
- Телеметрия компьютера: все столбцы таблицы сортируются кликом, строки открывают диалог подробностей, снимки экрана показываются миниатюрой с увеличением, в диалоге события доступна кнопка «В дело» для добавления события в существующее расследование или создания нового дела сразу с событием. Карточка компьютера показывает домен, IP-адреса, активную учётную запись и пояснение «группа не назначена, действует общая политика»; в «Сведениях о компьютере» добавлен блок «Устройство и сеть».
- Центр отчётов переработан: компактная панель периода, KPI-плитки, вкладки отчётов и плотные таблицы с прежними выгрузками. Хронология и Расследования уплотнены: у временной шкалы компактная строка метаданных без дублирования полей, список дел показывает период и распределение статусов. Правила анализа показывают встроенные правила.
- Документация дополнена описанием утилиты, операции удаления, полей API и ограничений.

## 0.13.1 — защита ACL конфигурации при установке MSI

- `MsiActions.ps1` при установке MSI проверяет, защищены ли права каталога `%ProgramData%\DLPsimple` и существующего `client.json`. Если каталог был создан заранее с наследуемыми правами (например, групповой политикой или администратором), MSI применяет защищённый ACL: полный доступ `SYSTEM` и администраторам, чтение пользователям; общая папка `shared` получает право изменения для пользователей. Без этого клиент отклонял конфигурацию как имеющую недоверенного писателя и не выходил на связь.
- `test-msi.ps1` дополнительно проверяет, что после установки MSI у каталога и `client.json` отключено наследование прав.

## 0.13.0 — удалённая установка по шагам, MSI и читаемая карточка компьютера

- Раздел «Удалённая установка» переработан в пять последовательных шагов: сохранённая учётная запись, пакет Windows (EXE и MSI), параметры, выбор компьютеров и задания. Исправлены утечки DOM-объектов и `null` в тексте; общий вывод значений защищён от объектов.
- Выбор компьютеров доступен тремя способами: поиск в LDAPS, список имён и диапазон IPv4/подсеть CIDR с предпросмотром до 50 адресов. В заданиях показываются инициатор, прогресс по компьютерам, результаты по каждой цели, журнал и кнопка повтора неуспешных; статусы обновляются автоматически.
- Добавлен MSI-пакет агента `DLPsimple-Agent-vX.Y.Z-win-x64.msi` для GPO, SCCM и Intune: тихая установка `/qn`, свойство `SERVER_URL=https://...`, сохранение существующего `client.json`, запись автозапуска, задача `DLPsimple Auto Update`, удаление без осиротевших задач. MSI собирается WiX и подписывается тем же издателем; сервер хранит и отдаёт оба формата (EXE и MSI).
- Карточка компьютера стала компактнее: шапка и сводка в единой сетке, телеметрия переключается между карточками и таблицей, действия и наблюдения показываются по-русски, форматы секретов ИИ подписаны понятными названиями. Обзор системы перестроен в плотную сетку с быстрыми переходами и готовностью системы. Статические модули консоли отдаются с `no-cache`, чтобы обновление не оставляло старые подписи.
- Отдельная десктопная утилита установщика не делалась: веб-раздел и MSI закрывают сценарии, а второй клиент потребовал бы дублировать вход/права/хранение пароля и протокол удалённой установки. [Ограничения](docs/LIMITATIONS.md)

## 0.12.0 — контроль ИИ: инвентаризация, фокус и форматы секретов в буфере

- Добавлена первая пассивная итерация контроля ИИ: категория `ai` и параметры `aiControl` в политике (`clients`, `detectSecrets`, `captureOnFocus`). Агент Windows собирает инвентарь известных desktop- и CLI-клиентов и расширений редакторов, фиксирует переход фокуса в разрешённые приложения и проверяет текстовый буфер обмена на известные форматы секретов. Содержимое промптов и буфера не сохраняется и не передаётся.
- Сервер принимает `POST /device/ai-inventory` и хранит снимок до 500 записей в `ai_client_inventory`; события `client-focused` и `secret-detected` (категория `ai`, источник `windows-ai`) проходят строгую проверку и содержат только `application` и `detector`. Добавлен отдельный срок хранения `aiRetentionDays` (по умолчанию 30 дней) с защитой событий в расследованиях.
- В карточке компьютера появилась вкладка «ИИ-клиенты», в редакторе политик — поля `aiControl`, в настройках — срок хранения данных контроля ИИ. Документированы матрица покрытия ИИ-клиентов, детекторы, ложные срабатывания, оценка VS Code-расширения, CLI hooks, прокси и ETW; [подробности](docs/AI-CONTROL.md).

## 0.11.2 — надёжный перезапуск агентов после автообновления

- После установки автоматического обновления временная задача перезапуска агента в интерактивном сеансе пользователя выполняется с увеличенной паузой перед удалением, чтобы новый агент успел стартовать.
- Релиз проверяет полный путь автоматического обновления: установленный агент 0.11.1 получает пакет 0.11.2 с сервера через `DLPsimple Auto Update`, проверяет подпись и SHA-256, обновляет файлы с сохранением `client.json` и перезапускает агентов активных сеансов.

## 0.11.1 — исправление запуска задачи автообновления

- В `AutoUpdateClient.ps1` добавлена явная загрузка сборки `System.Security` перед чтением общей регистрации через DPAPI. Без неё задача `DLPsimple Auto Update` завершалась ошибкой `RuntimeException` до запроса сервера.
- В журнал `auto-update.log` при сбое записывается тип и краткое сообщение корневой ошибки (до 240 символов, без переводов строк); ключ устройства, пароли и события не записываются.
- `test-installer.ps1` теперь проверяет реальный запуск скрипта автообновления с временной машинной регистрацией и ожидаемую обработку сборки или недоступного сервера.

## 0.11.0 — очистка снимков, удаление компьютеров, установка из домена и автообновление агента

- Снимки экрана перестали создаваться всеми категориями сразу: `screen` работает по интервалу из политики, `screen-events` — с паузой между кадрами, `screen-continuous` остаётся явным отдельным режимом и исключён из политики новой установки. Качество JPEG, длинная сторона кадра и интервалы настраиваются в политике группы; значения по умолчанию снижены до 55 и 1280 пикселей. Локальная очередь снимков ограничена 64 кадрами и 32 МиБ.
- В настройках появился отдельный срок хранения снимков экрана (по умолчанию 14 дней); фоновый обработчик удаляет устаревшие снимки вне расследований независимо от общего срока событий.
- На странице компьютера и из контекстного меню доступны снимки экрана: общий объём, список снимков, удаление выбранных, всех снимков или снимков до даты. Снимки, привязанные к расследованиям, защищены от удаления. Контекстное меню строки устройства (правый клик или Shift+F10) открывает быстрые действия: открыть компьютер, обновить клиент, очистка снимков и удаление компьютера.
- Добавлено удаление компьютера из парка с очисткой его событий, снимков, инвентаря и ключей. Если события компьютера входят в расследования, удаление отклоняется с указанием числа связанных событий.
- В разделе «Удалённая установка» сохраняется учётная запись администратора в зашифрованном виде; пароль не возвращается API и не пишется в аудит. Компьютеры можно искать в подключённом каталоге LDAPS (`kind=computers`) и устанавливать агент кнопкой «Установить» без повторного ввода учётных данных.
- На сервере хранится один пакет Windows — последняя версия агента; импорт нового пакета заменяет каталог и удаляет старые файлы. Установщик регистрирует задачу `DLPsimple Auto Update` от SYSTEM: установленные агенты проверяют `/api/v1/device/update`, скачивают и применяют новый подписанный пакет от того же издателя автоматически, без участия администратора, с перезапуском агентов активных сеансов.
- Серверный API дополнен: `GET/PUT/DELETE /operations/install-account`, `GET /device/update`, `GET /device/update/package`, `GET /fleet/devices/{id}/screenshots`, `DELETE /fleet/devices/{id}/screenshots/{screenshotId}`, `POST /fleet/devices/{id}/screenshots/delete`, `DELETE /fleet/devices/{id}`, поиск `kind=computers` в `/integrations/{id}/directory`.

## 0.10.2 — общая регистрация агента, комплект установки и просмотр телеметрии

- Регистрация Windows-агента стала общей для всех профилей компьютера: смена пользователя Windows после перезагрузки сохраняет связь и поток данных. Файл регистрации хранится в `%ProgramData%\DLPsimple\shared` под DPAPI LocalMachine; очередь и политика остаются по профилям. Установщик создаёт общий каталог с правами изменения для пользователей.
- Добавлена страница компьютера: краткая карточка станции с действиями «Сведения о компьютере», «Обновить клиент» и «Группа», окно с оборудованием, пользователями, состоянием источников и поиском по установленным приложениям. Телеметрия показывается по дням с календарём и счётчиками событий, отдельными карточками ввода, снимков экрана, страниц и запросов браузера; владелец может открывать снимки устройства напрямую.
- В разделе «Пакеты Windows» добавлен «Комплект установки»: архив с установщиком, настроенным `client.json` для текущего сервера и одноразовым ключом регистрации. Установщик применяет файлы рядом с собой автоматически, а удалённая установка доставляет ключ в профиль пользователя.
- Новая установка получает включённую политику со всеми категориями аудита; в разрешённых приложениях поддерживается `*` для всех приложений.

## 0.10.1 — диагностика сервера и проверка доступности консоли

- В «Диагностике» добавлены сведения о резервных копиях, помощнике, ресурсах сервера и PostgreSQL. Станции Windows и остальные источники учитываются раздельно. Предупреждения входят в отчёты HTML и JSON.
- В «Обслуживании» последняя ошибка показана в истории вместе с датой последующей успешной серверной операции того же типа, если она есть.
- В прежнем интерфейсе клиента Windows добавлена команда «Проверить доступность консоли»: строгая проверка HTTPS-адреса, TLS и системного прокси по `GET /healthz`, классификация исходов, отмена и сохранение автономного HTML-отчёта без раскрытия лишних данных.
- В «Пакетах Windows» исправлено отклонение заданий формирования пакета для версий с префиксом `v` и кнопка формирования для текущей версии.


## 0.10.0 — пакеты из GitHub и удалённая установка

- В разделе «Пакеты Windows» добавлена кнопка «Сформировать пакет»: задание из веб-консоли скачивает установщик из GitHub Releases, проверяет его публичным ключом релизов и добавляет пакет в локальный каталог.
- Добавлена удалённая установка агента Windows на компьютеры домена из консоли. Задание выбирает совместимый пакет из локального каталога, копирует его по SMB на порт 445 и запускает установщик от SYSTEM через планировщик заданий; агент стартует при следующем входе пользователя.
- Пароль учётной записи установки передаётся обработчику одноразовым файлом с правами владельца и удаляется при захвате задания. Ответы API и журнал аудита содержат только идентификатор операции, пакет и статус; одноразовые коды регистрации выдаются на 15–120 минут.
- В разделе «Настройки системы» добавлена проверка основного HTTPS-адреса сервера кнопкой «Проверить адрес» по `/healthz`.
- Расширены проверки валидации новых операций в `tests/server-smoke.py`; для удалённой установки на хосте Linux требуется `python3-impacket`.
- В главном экране консоли для администратора и владельца добавлены чек-лист первоначальной настройки, быстрые переходы и показатели рабочих станций по состоянию; для аналитика сохранён прежний обзор.
- Добавлен «Центр отчётов» с периодами 7, 30 и 90 дней или произвольными 1–366 днями по UTC, движением дел, числами инцидентов и выгрузкой HTML по разделу.
- Редактирование статуса, вывода и ограничений дела защищено маркером `revision`: при конфликте сервер отвечает 409, а вторая вкладка сохраняет черновик и показывает актуальные поля.
- Сортировка в таблицах устройств, приложений, интеграций, обслуживания, пользователей, хранилищ и аудита выполняется на сервере по разрешённым столбцам; у остальных обычных таблиц отчёт ограничен загруженной страницей.
- Отказы аутентификации записываются в аудит как `login_failed` без копирования введённых полей; журнал аудита доступен владельцу с фильтрами по исполнителю, действию и периоду.
- Страница «Обслуживание» показывает установленную и доступную версии, этапы и результат задания; серверный помощник настраивается автоматически и обслуживает только серверные операции.

## 0.9.3 — версия сборки

- Сервер и Windows-клиент сообщают версию 0.9.3 в консоли, диагностике и проверке минимальной версии для пакетов Windows. В 0.9.2 версия в файлах проектов не была обновлена и оставалась 0.9.1.

## 0.9.2 — установка по IP и проверка цепочки УЦ

- Консоль открывается для клиентов без SNI: браузеры и утилиты не посылают SNI для адресов-IP, и раньше установка с IP-происхождением завершалась сообщением об успехе при недоступной консоли.
- Установщик с `--ca` проверяет цепочку доверия до создания экземпляра и отклоняет чужой УЦ с понятным сообщением, как заявлено в руководстве.
- Требования ссылаются на порядок установки Docker; в руководство добавлен рецепт стендового УЦ с обязательными расширениями для строгих клиентов, например Python-импортёров.
- При сбое импортёра Exchange в smoke-проверке видна причина ошибки; проверка развёртывания получила регрессионный экземпляр с IP-происхождением.

## 0.9.1 — проверка сбора, хранилищ и восстановления

- Поиск учётной записи открывает список машин с числом её событий. Выбор машины показывает действия пользователя именно на ней, что упрощает работу с терминальными серверами.
- Файловые хранилища показывают число и исходный объём оригиналов, прежних копий и очереди очистки. Исправлены SMB-пути с кириллицей и проверка краевых пробелов нового пароля.
- Ожидание места в очереди PDF больше не занимает соединение PostgreSQL и блокировку дела. Диагностика считает время работы от запуска процесса.
- Инструкции прямо различают содержимое архива и отдельные снимки SMB/внешних томов. Перед восстановлением требуется изолировать тестовый экземпляр от рабочих хранилищ. В установочный комплект включено руководство `FILE-STORAGE.md`.

## 0.9.0 — рабочие файловые хранилища и перенос материалов

- Владелец может подключить локальный каталог, проверяемый внешний том или SMB2/3 с подписью и назначить хранилище новым PNG, PDF и TXT. Автоматические модули сбора продолжают использовать прежние хранилища.
- Ручные материалы дел переносятся между PostgreSQL и подключёнными хранилищами до 40 файлов за запрос. Перед переключением сверяются зашифрованные байты; прежняя копия сохраняется до отдельного подтверждения очистки.
- Чтение материалов, S3-копии и отчёты поддерживают все размещения с прежней проверкой SHA-256 и прав доступа. Внешние файлы требуют отдельных снимков для восстановления вместе с резервной копией экземпляра.
- Проверка SMB скрывает реквизиты, использует разрешённый список узлов и ограничивает операции по времени. Локальные пути защищены от переходов через символические ссылки, а внешний том проверяется по точке монтирования и маркеру.

## 0.8.0 — скрытое развёртывание, события экрана и политики групп

- Агент Windows поддерживает тихую установку без ярлыка меню «Пуск» и защищённый параметр `hidden`, который отключает индикатор и диалоги. Запись в «Установленных приложениях» и системное удаление сохраняются.
- Добавлены снимки экрана при смене окна и непрерывная запись с интервалом одна секунду наряду с периодическими снимками. Локальная очередь ограничена 256 JPEG и 128 МиБ.
- Управляемый браузер по категории `screen-events` отправляет JPEG видимой области при смене вкладки с полным `pageUrl`. Сервер раздельно проверяет разрешённые режимы и лимитирует приём снимков.
- Windows-группа без собственной политики наследует политику ближайшего родителя, затем общую. Действующая политика доступна через `/policies/effective`; назначение пакетов остаётся привязанным к точной группе.
- В редакторе политик появились отдельные категории для периодических, событийных и непрерывных снимков; адаптивная сетка проверена на семи ширинах.

## 0.7.0 — запись ввода, снимки экрана и контроль передачи

- S3-шлюз классифицирует XLSX, включая скрытые листы, общие и встроенные строки, числовые ячейки и колонтитулы. Неподдерживаемые формулы и внешние связи останавливают передачу.
- На выделенном маршруте Postfix Milter проверяет вложения TXT, PDF, DOCX и XLSX до очереди. Запрещённое или нечитаемое вложение получает `5xx`, недоступность проверки — `4xx`. Дело связывает решение, SHA-256 и подтверждённый исход по идентификатору очереди без сохранения адресов, темы и содержимого.
- Для назначенных политикой служебных ПК доступны запись ввода с клавиатуры, периодические JPEG-снимки экрана и полная история страниц и сетевых запросов браузера. Режимы видны в статусе клиента, данные шифруются, а доступ владельца к снимку фиксируется в аудите.

## 0.6.0 — аудит рабочих мест и корпоративных операций

- Агент Windows передаёт штатные записи чтения и записи в согласованных каталогах, задания согласованных очередей печати и метаданные командлетов `Microsoft.PowerShell.LocalAccounts`. В хронологии можно отдельно выбрать каждый источник.
- Nextcloud Talk, выполненные пресеты поиска Nextcloud Files и журнал доставки Postfix дают результаты завершённых корпоративных действий с первичными идентификаторами.
- S3-шлюз классифицирует поддерживаемые текстовые DOCX и проверяет правила перед передачей. В хранилище поступают исходные байты разрешённого документа.
- Отчёт для руководства показывает источники с общей регистрацией компьютера, число наблюдений управляемых доменов и первичные реквизиты новых типов записей.

## 0.5.0 — штатные источники и предотвращение передачи

- Windows Security сообщает о входе, завершении и запросе выхода из сеанса, блокировке и разблокировке. Отдельно видны системный журнал и уведомления WTS. В административном аудите добавлены изменения учётной записи и параметров аудита.
- По имени, короткому логину и UPN из синхронизированного LDAPS можно найти события с соответствующим SID. Карточка объекта объединяет хронологию, инциденты и доступные материалы расследований за выбранный период.
- Nextcloud Activity поставляет штатные события о подтверждённых файловых операциях. Пользователь может разрешить захват одной видимой строки события из корпоративного интерфейса Nextcloud. Снимок поступает в дело по одноразовому разрешению.
- Шлюз S3 проверяет извлечённый текст и отпечаток документа. Правило может зарегистрировать инцидент и остановить передачу либо зарегистрировать инцидент при разрешённой отправке. Доставка в бакет фиксируется отдельно.
- Отчёт для руководства показывает измеренное время по приложениям и сеансам, корпоративные ресурсы, решения о передаче документов, срабатывания правил и связанные материалы.

## 0.4.0 — доказательства из рабочих источников

- Windows Security регистрирует операции над учётными записями и группами с SID исполнителя и цели, идентификатором сеанса, номером первичной записи и подтверждённым результатом аудита. Отчёт показывает границы вызова PowerShell отдельно от результата административной операции.
- На карточке компьютера и источника доступны поступившие записи за период и последнее диагностическое состояние. Время сеансов и разрешённых приложений считается по измеренным интервалам активности, простоя и фокуса.
- Коннектор Keycloak получает результат создания, изменения и удаления пользователей и групп из административного журнала. Эталонное приложение WinForms сохраняет результат согласования заявки и после подтверждения сотрудника отправляет снимок своей квитанции по одноразовому разрешению.
- PDF для руководства показывает реквизиты первичной записи и источники доставки, включая корпоративные операции, измеренные интервалы и связанные материалы.

## 0.3.0 — доказательства и источники аудита

- В верхнем поиске доступны компьютеры, учётные записи и дела. У компьютера есть переходы к событиям по категориям и инвентарю. В WEF-записях и отчётах видны исходный компьютер и коллектор. Браузерную регистрацию можно связать со станцией, сохранив происхождение записи.
- В Windows добавлены метаданные вызовов PowerShell, события изменения задач и членства в группах, точные разрешённые заголовки окон и отдельный снимок оборудования. Завершение вызова PowerShell само по себе не подтверждает успех операции.
- Корпоративное приложение получит разрешение на загрузку одного PNG в связанное событие. В карточке дела есть галерея, масштабирование и поиск по распознанному тексту.
- Для PDF и HTML можно выбрать преднастройку, период, разделы и тип приложений. В карточке дела сохраняются ограничения источников и пробелы, которые попадают в отчёт.
- Настройки LDAPS поддерживают профильный УЦ, поиск и синхронизацию каталога. Парк Windows поддерживает иерархию групп и ручное подтверждение основной фазы после пилота.
- Exchange принимает ограниченную выписку из журнала доставки. Из инцидента можно отправить уведомление SMTP и запись Syslog/TLS. Материал дела можно скопировать в S3 и скачать с проверкой SHA-256. Локальная модель возвращает черновик по одному материалу после подтверждения участника дела.

## 0.2.0 — хронология расследования

- Найдите компьютер или учётную запись в верхнем поиске либо в хронологии. Выбранный объект открывает свой срез событий. Источник, категория и период уточняют его, а старые записи доступны постранично.
- Из карточки дела открываются фильтры по связанным PNG, PDF и TXT. Оригиналы доступны участникам этого дела. Отчёт и архив сохраняют состав дела и контрольные суммы.
- Формы выравниваются при переносе подписей и перестраиваются по доступной ширине. Журнал и поиск используют локальный шрифт Onest с кириллицей.
- Новый Windows-установщик создаёт защищённый каталог управляемой конфигурации. Управляемый агент показывает индикатор состояния без меню. При обновлении ранее созданная конфигурация сохраняется.
- В Wiki появились справочник данных рабочего места и руководство по отчётам.

## 0.1.0 — первый тестовый цикл

- Первоначальная настройка сервера, TOTP и разделение административных ролей.
- Регистрация устройств, управляемые политики, аудит и хронология.
- Отдельные права дел, снимки в материалах, OCR и проверяемые отчёты.
- Windows-клиент со значком состояния и защищённой очередью.
- Изолированная установка, защищённое обслуживание, резервная копия и восстановление.
