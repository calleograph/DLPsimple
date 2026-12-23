# API DLPsimple v1

Базовый путь — `/api/v1`. Весь внешний доступ осуществляется по HTTPS. Для веб-операций изменения данных обязателен заголовок `X-DLP-Request: 1`. Устройство предъявляет свой ключ в `Authorization: Bearer …`. Пакет событий ограничен 100 записями. Ошибки содержат HTTP-статус и, для валидации, поле `detail`.

## Учётные записи и устройства

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/session` | Статус настройки и роль текущего пользователя |
| POST | `/setup` | Однократная настройка по коду установки и выдача TOTP-ключа |
| POST | `/login` | Имя, пароль и шестизначный код |
| GET / POST | `/users` | Список и создание администраторов или аналитиков владельцем |
| POST | `/enrollment-tokens` | Одноразовый ограниченный по времени код регистрации (Windows, Linux, macOS) |
| GET | `/enrollment-tokens` | Список активных неистёкших ключей регистрации (`manage`, до 1000): `digest` (SHA-256 hex), `expiresAt`, `group`, `reusable`, `issuedBy` |
| DELETE | `/enrollment-tokens/{digest}` | Отзыв ключа регистрации по его SHA-256 hex-дайджесту (`manage`; `204`, `400` формат, `404` не найден; уже зарегистрированные агенты не отключаются) |
| GET / PUT | `/fleet/groups` | Список именованных групп с родителями (`manage`, учитывает группы устройств Windows, Linux и macOS, политик и `fleet_groups`) и создание/назначение родителя группы (`parent` в `PUT` проверяется на существование и циклы, `409` при цикле) |
| POST | `/client-releases/kit` | Архив комплекта установки: выбранный пакет Windows, `client.json` сервера и **общий многоразовый** ключ регистрации (`reusable=true`, срок 10 лет, привязан к выбранной группе; ключ в `enrollment_tokens`) |
| POST | `/enroll` | Регистрация по коду и получение индивидуального ключа; необязательные поля `platform` (`windows` по умолчанию, `linux`, `macos`) и `hostDomain`; действующая запись того же хоста/домена переиспользуется с ротацией ключа и объединением дублей |
| GET / POST | `/sources` | Управление источниками структурированного аудита |
| GET | `/device/policy` | Действующая политика |
| GET | `/fleet/devices/{id}` | Краткие сведения о рабочей станции Windows, Linux или macOS |
| POST | `/device/heartbeat` | Версия, состояние очереди и источников; необязательные `hostDomain`, `ipAddresses`, `activeAccount`, `hostname` (обновляет имя устройства после переименования) и `accounts` (объект SID → имя профиля Windows для отображения и бэкфилла событий/снимков); Linux/macOS-агент передаёт статусы источников `linux-*`/`macos-*` |
| POST | `/device/events` | Пакет событий, счётчики принятых, отброшенных и повторов |
| POST | `/device/screenshots/{id}` | JPEG-снимок Windows или управляемого браузера при разрешённой категории |
| GET | `/screenshots/{id}` | Зашифрованный снимок для роли расследования |
| GET | `/fleet/devices/{deviceId}/screenshots/{id}` | Снимок экрана устройства для роли владельца (с записью в аудит) |
| GET | `/fleet/devices/{deviceId}/screenshots` | Список снимков и объём данных компьютера (`manage`) |
| DELETE | `/fleet/devices/{deviceId}/screenshots/{screenshotId}` | Удаление одного снимка вне расследования (`manage`) |
| POST | `/fleet/devices/{deviceId}/screenshots/delete` | Массовая очистка снимков компьютера (`manage`) |
| DELETE | `/fleet/devices/{id}` | Удаление компьютера и его данных (`manage`) |
| GET / PUT / DELETE | `/operations/install-account` | Сохранённая учётная запись удалённой установки (`manage`) |
| POST | `/operations/install-precheck` | Предпроверка задания `install_windows` или `uninstall_windows` без постановки в очередь (`manage`, до 200 целей) |
| GET | `/client-releases/ad-bundle` | ZIP-комплект для AD / GPO / SCCM: последний MSI, `client.json` с групповым ключом регистрации, `install-gpo.ps1`, `install-sccm.cmd`, `README-GPO.txt` (`manage`; параметры `group`, `hidden`) |
| GET | `/device/update`, `/device/update/package` | Автоматическое обновление зарегистрированного Windows- или Linux-агента; `version` — необязательный параметр пакета, `format=exe` (по умолчанию) или `format=msi` для Windows-агента |
| POST | `/devices/{id}/revoke` | Отзыв индивидуального ключа |

В теле регистрации используются поля `token`, `hostname`, `os`, `version` и необязательное `hostDomain`. Одноразовый ответ содержит `deviceId`, `deviceToken`. Если активная (не отозванная) запись того же `source_kind`, имени хоста и домена уже есть, сервер возвращает её `deviceId`, заменяет ключ устройства, обновляет версию и ОС и сохраняет непустую группу; отозванная запись не переиспользуется. Случайные дубли одного хоста и домена объединяются при регистрации и при `POST /device/heartbeat`: события, снимки, записи, теневые копии, учётные записи, инвентарь и связанные данные переносятся в активную запись, дубли удаляются, действие фиксируется в аудите как `merge_devices`. Одинаковые имена в разных непустых доменах не смешиваются; клиенты без `hostDomain` переиспользуют запись, только если у хоста не более одного непустого домена. У события есть `id` (UUID), `occurredAt` (ISO 8601 с зоной), `category`, `source`, `action`, `result`, `account`, `session` и `context`. Контекст ограничен разрешёнными полями. Изменение, результат и связь с субъектом описываются источником отдельно.

Контекст браузерного источника содержит адрес страницы или запроса. Для `page-opened` принимается `pageUrl`; для `request-completed` — `requestUrl`, `requestStatus`, `requestType`, `requestMethod` и необязательный `requestError`.

`PUT /device/documents/{operation}` принимает документ зарегистрированного S3-шлюза. `PUT /device/mail-attachments/{operation}?route=...&queue=...` принимает одно вложение только от источника типа `postfix-milter`, применяет правила без записи документа в S3 и возвращает `allowed` (`201` либо `200` при повторе), `blocked` (`403`) или `unscannable` (`422`). Идентификатор операции связан с байтами вложения, маршрутом и источником. Изменение правил запрещает повторное использование прежнего разрешения. [Почтовый маршрут](POSTFIX-DELIVERY.md)

`POST /device/screenshots/{id}` принимает один JPEG до 4 МиБ и создаёт событие категории `screen`. Клиент Windows передаёт заголовок `X-DLP-Account` (SID) и использует категорию `screen`, `screen-events` или `screen-continuous`. Управляемый браузер передаёт полный HTTP(S) `pageUrl` в параметре запроса и требует категорию `screen-events`; SID для него не сохраняется. Повтор того же идентификатора и байтов идемпотентен, другие байты дают `409`. Для `GET /screenshots/{id}?caseId={caseId}` требуются роль владельца, членство в указанном деле и связь снимка с этим делом. Маршрут проверяет SHA-256 и записывает просмотр в аудит. Владелец также открывает снимок устройства через `GET /fleet/devices/{deviceId}/screenshots/{id}` без привязки к расследованию; просмотр фиксируется в аудите. `GET /events/activity` принимает необязательный параметр `tz` с именем часового пояса IANA, чтобы группировать дни в часовом поясе браузера. `GET /fleet/devices/{deviceId}/screenshots` возвращает `accountName` для каждого снимка.

`GET /fleet/devices/{deviceId}/screenshots?page=1&size=50` с правом `manage` возвращает список снимков компьютера (`total`, `totalBytes`, `inCases`, `retentionDays` и страницу метаданных снимков). `DELETE /fleet/devices/{deviceId}/screenshots/{id}` удаляет один снимок; при привязке к расследованию возвращается `409`. `POST /fleet/devices/{deviceId}/screenshots/delete` принимает `{ids:[…]}` (до 500), `{before:"ISO-8601"}` или `{all:true}` и удаляет только снимки вне расследований, возвращая `{deleted, bytes, kept}`. Связанные с делами снимки сохраняются. `DELETE /fleet/devices/{id}` удаляет компьютер и его события, снимки, инвентарь и ключи; при наличии событий компьютера в расследованиях возвращается `409` с числом связанных событий. `GET /fleet/devices/{id}` дополнительно показывает `screenshotCount`, `screenshotBytes`, `caseScreenshotCount` и `eventCount`.

## Работа с событиями и делами

- `GET /events` принимает `from`, `to`, `category`, `deviceId`, `account`, `q` и `limit`.
- `GET /events/activity` считает события по UTC-дням и категориям.
- `/cases` создаёт и перечисляет доступные текущему участнику дела.
- `/cases/{id}/members`, `/events`, `/comments` управляют привязками конкретного дела.
- `/cases/{id}/materials` принимает PNG через поле формы `file` и необязательный `eventId`. Доступ к оригиналу проверяется повторно.
- `GET /cases/{id}/report?format=pdf` также принимает `html`, `csv`, `xlsx` и `zip`.
- `/rules` управляет правилами по разрешённым полям (включая `scriptText` для категории `powershell`); встроенные правила помечены `builtin:true` и поставляются включёнными. `/incidents` показывает срабатывания, включая автоматические инциденты по `blocked`/`unscannable` шлюза документов и Postfix.

## Эксплуатация

Каждый профиль в ответе `GET /file-stores` содержит число текущих оригиналов `originalCount`, сумму их исходных размеров `originalBytes`, число прежних копий `previousCount` и число записей очереди очистки `pendingCleanup`. В очередь временно попадают и резервирования для незавершённых записей.

Владелец управляет профилями через `GET` и `POST /file-stores`, `PATCH` и `DELETE /file-stores/{id}` и `POST /file-stores/{id}/check`. `PUT /file-store-assignments` принимает `{format, storageId}` для `png`, `pdf` или `txt`. Значение `null` возвращает хранение новых файлов в PostgreSQL.

Владелец с доступом к делу может вызвать `POST /cases/{id}/materials/move` с `{materialIds, storageId}` и `POST /cases/{id}/materials/clean-sources` с `{materialIds}`. Каждый запрос принимает до 40 идентификаторов и возвращает результат по каждому материалу. [Файловые хранилища](FILE-STORAGE.md)

`/settings`, `/policies`, `/policies/effective`, `/diagnostics`, `/integrations`, `/client-releases` и `/operations` требуют административной роли. `GET /policies/effective?group=...` возвращает действующую политику Windows-группы с учётом родителей. Политика содержит настройки снимков `screenIntervalSeconds` (30–3600, по умолчанию 300), `screenEventDelaySeconds` (5–3600, по умолчанию 60), `screenJpegQuality` (40–85, по умолчанию 55) и `screenMaxSide` (800–2560, по умолчанию 1280). Настройки `/settings` содержат `screenshotRetentionDays` (1–3650, по умолчанию 14) — отдельный срок хранения событий-снимков вне расследований. `/audit` доступен владельцу. `GET /healthz` проверяет готовность БД и приложения.

`POST /client-releases/kit` формирует общий для всех ПК пакет агента только из последнего Windows-пакета каталога (ZIP с установщиком, `client.json` и скрытым `enrollmentKey`); ключ сохраняется в `enrollment_tokens` как многоразовый (`reusable=true`), персональные коды не выдаются. `POST /operations` также принимает `operation=uninstall_windows` с `targets` и `useSavedAccount:true` (или `username` и `password`); пакет не требуется, короткие имена разрешаются с учётом DNS-суффиксов и адреса сервера, а итоговый `log` содержит строки `TARGET <имя>: агент удалён` и `Компьютеров обработано: ...`. `GET /operations/install-account` возвращает `{configured, username, updatedAt}` и не содержит пароль. `PUT /operations/install-account` с `{username,password}` сохраняет учётную запись локального администратора в зашифрованном виде; `DELETE /operations/install-account` удаляет её. При `POST /operations` с `operation=install_windows` можно передать `useSavedAccount:true` вместо `username` и `password`. Целями могут быть до 50 имён компьютеров или IPv4-адресов; диапазон IPv4/CIDR разворачивается в массив целей на стороне консоли. В элементах `GET /operations` возвращается `actor`, а итоговый `log` задания `install_windows` содержит строки `TARGET <имя>: <результат>` и итог `Компьютеров обработано: ...`. Учётная запись хранится только зашифрованной, запись аудита содержит имя учётной записи без пароля.

**Предпроверка удалённой установки и удаления (`POST /operations/install-precheck`, право `manage`).** Тело: `{"operation":"install_windows"|"uninstall_windows", "releaseId":"<имя пакета последней версии EXE или MSI, необязательно>", "targets":[…]}` (до 200 целей на проверку; операция только из этих двух значений, иное — `400`). Запрос **только читает** состояние и не ставит задания в очередь обслуживания и не создаёт токенов регистрации. Ответ `200` (`camelCase`): `ok` (`true`, если нет ни одного issue с `level="error"`), `workerRecent`, `workerCheckedAt`, `impacketKnown`, `impacketAvailable`, `accountConfigured`, `accountUsername`, `accountUpdatedAt`, `originOk`, `serverOrigin`, `package` (`{available, version, releaseId, hasMsi, isMsi}`), `conflictActive`, `activeOperations` (массив `{id, operation, status}` текущих операций, конфликтующих по тому же правилу, что и немедленный `POST /operations`, — выполняющиеся или ожидающие немедленные задания; запланированное на будущее обновление сервера немедленной установке не мешает), `submittedCount` (число непустых после `Trim()` переданных целей), `acceptedTargets` (дедуплицированные без учёта регистра цели), `issues` (массив `{code, level, message}`, где `level` ∈ `error`/`warn`) и `targetInfos` (массив `{target, known, hostname, group, sourceKind, status, version, os, osSupported, latestAgent, warning}`). Коды `issues`: `package-missing`, `msi-missing`, `helper-offline`, `impacket-missing`, `impacket-unknown` (warn), `account-missing`, `origin-invalid`, `active-conflict`, `no-targets`, `too-many-targets`, `targets-invalid` (error), `os-unsupported`, `target-unknown`, `target-offline` (warn), `target-not-windows` (error). Сама постановка задания через `POST /operations` дополнительно проверяет `InstallTargets`: строго 1–50 переданных целей без дублей и без лишних пробелов (при нарушении — `400`). В SQL-запрос по зарегистрированным устройствам передаются только цели ≤128 символов, проходящие `TargetPattern`; более длинные строки получают `targets-invalid` и `known: false`, но не участвуют в запросе к БД. Чтение отчётов операций (`GET /operations`) не падает с `500` при `UnauthorizedAccessException` на отдельном файле отчёта. Отмена запланированного обновления `DELETE /operations/{id}` записывает аудит `cancel_scheduled_update` только после подтверждения отмены; при ответе `409` (обработчик уже забрал задание) маркер `.cancel` удаляется.

**Комплект AD / GPO (`GET /client-releases/ad-bundle?group=<имя>&hidden=true|false`, право `manage`).** Возвращает `200` с `Content-Type: application/zip` и именем файла `DLPsimple-AD-GPO-v<версия>-win-x64.zip`. Внутри: MSI последней версии (с потоковой сверкой размера и SHA-256 из каталога; при отсутствии MSI или неисправности файла — `409`), `client.json` (`serverUrl`, `managedUi: true`, `hidden` и свежий многоразовый `enrollmentKey` для указанной группы сроком 10 лет; при непустой `group` группа создаётся в `fleet_groups` через `ON CONFLICT DO NOTHING`), `install-gpo.ps1` (ASCII, CRLF), `install-sccm.cmd` (ASCII, CRLF) и `README-GPO.txt` (UTF-8 с BOM, CRLF). Выдача ключа записывается в аудит как `download_ad_bundle` (без значения ключа). Если основной адрес сервера не является чистым HTTPS-origin латиницей без пути/query — `400`.

При `POST /operations` с `operation=install_windows` одноразовые ключи регистрации создаются в транзакции; если `Enqueue` отклоняет задание (например `409` при уже выполняющейся операции обслуживания), созданные в этом запросе токены удаляются из `enrollment_tokens`. Файл `<id>.payload` с учётными данными и токенами публикуется с правами `0600` на Linux (права выставляются до записи содержимого).

`POST /operations` также принимает `operation=backup` (параметры `keep` 1–365 и `shareId` берутся из сохранённого расписания), `operation=rotate_backups` (удаляет архивы `dlpsimple-*.gpg` сверх `keep` в каталоге помощника и в `dlpsimple-backups` выбранного внешнего тома), `operation=verify_backup` с необязательным `backupName` (`dlpsimple-<UUID>.gpg`; проверяет расшифровку, формат, SHA-256 файлов архива, длину ключа и `pg_restore --list`) и `operation=database_maintenance` с `maintenanceAction=analyze|vacuum` (`ANALYZE` или `VACUUM (ANALYZE)`). Задания `mount_share` и `unmount_share` создаются только маршрутами внешних томов; параметры и пароль SMB передаются помощнику одноразовым файлом.

`GET /shares` (право `manage`) возвращает `{items}`: `id`, `name`, `kind` (`host`, `smb`, `nfs`), `address`, `username`, `domain`, `smbVersion`, состояние из отчёта помощника (`state`: `attached`, `detached`, `unreachable`, `error`; `free`, `total`, `fstype`, `source`, `error`, `containerPath`) и использование (`usedByFileStores`, `usedByBackup`). `POST /shares`, `PATCH /shares/{id}` (название и реквизиты SMB), `DELETE /shares/{id}`, `POST /shares/{id}/mount` и `POST /shares/{id}/detach` требуют права `owner`. Тип `host` принимает абсолютный путь внутри разрешённых корней, `smb` — `//сервер/ресурс[/путь]` с учётными данными, `nfs` — `сервер:/экспорт[/путь]`; пароли не возвращаются API. `mount` и `detach` ставят задания `mount_share`/`unmount_share` в очередь помощника и возвращают `202` с `id` задания.

`GET /database` (право `manage`) возвращает `info` (`sizeBytes`, `connections`, `deadlocks`, `tempFiles`, `resetAt`, крупнейшие `tables` по размеру и оценке строк), `settings` (`enabled`, `time` `ЧЧ:ММ`, `everyDays` 1–30, `keep` 1–365, `shareId`, `shareName`, `shareState`, `shareError`, `updatedAt`), `backups` (`items` — до 50 архивов из инвентаря помощника, `archives`, `archiveBytes`, `newestAt`, `sameFilesystem`, свежесть помощника) и `lastAuto`. `PUT /database/settings` сохраняет расписание и авторотацию резервных копий (требует `time`, `everyDays`, `keep`; `shareId` — существующий внешний том или `null`), пишет аудит `save_backup_settings`. Планировщик сервера проверяет расписание примерно каждые 20 секунд и ставит задание `backup` от имени `backup-scheduler`; после успешной копии помощник удаляет старые архивы сверх `keep`. В профилях `/file-stores` типа `mounted` поле `shareId` выбирает внешний том (`GET /shares`); старые профили без `shareId` используют `DLP_FILE_STORAGE_MOUNT_PATH`.

`GET /device/update` с Bearer-ключом устройства возвращает последний совместимый пакет платформы или `204`, если пакета нет; для `source_kind=windows` это `{version, sha256, size, downloadUrl: "/api/v1/device/update/package"}` (форма сохранена для совместимости со старыми агентами) и, при наличии исправного MSI в каталоге, дополнительные поля `msiDownloadUrl` (`/api/v1/device/update/package?version=<версия>&format=msi`), `msiSha256`, `msiSize`, для `source_kind=linux` — `{version, sha256, size, downloadUrl: "/api/v1/device/update/package?version=<версия>", signature}` (base64 отсоединённой подписи OpenSSL SHA-256 всего tar.gz), для `macos`/`corporate`/прочих — `403`. `GET /device/update/package` отдаёт последний пакет платформы по ключу устройства (проверяет размер и SHA-256); параметр `format` принимает `exe` (по умолчанию; для `source_kind=linux` означает Linux tar.gz) или `msi` (иначе `400`; для Linux `format=msi` даёт `400`); если передан `version` и он не совпадает с текущим последним — `409`, без `version` отдаётся последний; отсутствующий MSI в каталоге даёт `404` при `format=msi`. Маршруты используют задачу `DLPsimple Agent Update` (каждые 5 минут, `-Download`/`-Apply`; Linux — `dlpsimple-agent-update.timer` каждые 15 минут) и общий счётчик частоты запросов.

Сбор данных от Windows/Linux-агентов принимается только от последней версии: если `devices.version` не совпадает с версией последнего совместимого пакета платформы, `/device/events`, `/device/screenshots/{id}`, `/device/recordings/{id}`, `/device/shadow-copies/{id}`, `/device/software-inventory`, `/device/hardware-inventory`, `/device/ai-inventory` и `/device/visual-material` возвращают `426` с требуемой версией. Регистрация, политика, heartbeat и маршруты обновления не блокируются. В `/device/events` структурно неверный элемент батча увеличивает `discarded` и не отклоняет остальные элементы. `GET /client-releases` возвращает `[]` или одну последнюю совместимую запись (включая необязательные поля `linuxName`, `linuxSha256`, `linuxSize`, `linuxSignature`, `linuxDownloadUrl`); импорт пакета запрещает понижение версии и замену той же версии другой сборкой.

`GET /integrations/{id}/directory?kind=computers&q=…` с правом `manage` ищет компьютеры в подключённом каталоге LDAPS (поддерживаются `objectClass=computer` и `device`) и возвращает до 25 записей с `name`, `login` (DNS-имя или имя учётной записи) и `dn`. Префикс запроса — не менее двух символов.

Владелец может экспортировать настройки и активные политики в зашифрованный файл запросом `POST /configuration/export` с `{passphrase}`. Для импорта используется `POST /configuration/import` с `{passphrase,content}`, где `content` содержит Base64 без префикса. Импорт применяет настройки организации и версии политик, сохраняя адрес, ключи и учётные записи целевого экземпляра.

Организационные группы назначаются кодом регистрации или через `PATCH /devices/{id}/group`. Пустая группа использует глобальную политику. Для Windows-регистрации без собственной политики действует последняя политика ближайшей родительской группы, затем глобальная. Остальные источники используют собственную групповую либо глобальную политику. [Источник разрешённых полей](SOURCES.md)

### Диагностика сервера

`GET /api/v1/diagnostics` доступен владельцу и администратору. Параметр `download=true` возвращает JSON-файл и регистрирует выгрузку в аудите. Время снимка передаётся в `utc`. Поле `status` принимает значения `ok` и `warning`. Массив `warnings` указывает причины предупреждений.

| Поле | Содержание |
|---|---|
| `stations`, `stationsOnline`, `stationsPending` | Действующие регистрации Windows, станции на связи за последние три минуты и станции без первого сигнала. Вне сети остаётся разность этих чисел. |
| `devices`, `online` | Все действующие регистрации и регистрации на связи, включая другие источники |
| `databaseStats` | Подключения к текущей базе, накопленные взаимные блокировки, временные файлы и время сброса статистики PostgreSQL |
| `maintenance` | Наличие каталогов очереди, время последнего опроса и признак свежести сигнала |
| `maintenance.host` | Число логических процессоров, средняя нагрузка за минуту, общая и доступная память, количество и размер архивов, время изменения последнего файла и совпадение файловой системы с каталогом состояния |

Помощник передаёт сводку при опросе очереди. Без свежего снимка `host` равен `null`. При использовании старого помощника консоль может видеть свежий сигнал без сведений об архивах. Нагрузка за минуту не выражается в процентах. Объёмы передаются в байтах.

Предупреждения `diskReserve` и `databaseLimit` относятся к порогам хранилища. `workerDelayed` означает отсутствие свежего сигнала. Длительное задание может задержать следующий опрос. `archiveUnknown` означает отсутствие сведений, `archiveMissing` — отсутствие подходящих файлов, `archiveTime` — некорректное время, `archiveAge` — возраст более 24 часов, `archiveLocal` — общую файловую систему. Эти предупреждения не меняют расписание и не запускают задания.

## Парк Windows и эксплуатация

Роль `manage` получает `GET /fleet/devices` с параметрами `q`, `group`, `status`, `version`, `includeDescendants`, `sort`, `direction`, `page` и `size`. Не переданный параметр `group` выбирает все группы, а переданная пустая строка `group=` выбирает только станции без группы. Поиск `q` без `*` и `?` ищет подстроку в `hostname` без учёта регистра; при наличии `*` или `?` работает маска по `hostname` без учёта регистра (`*` — любая последовательность, `?` — один символ, `%`, `_` и `\` экранируются). `PATCH /fleet/devices/group` принимает `ids` (1–500 разных GUID, без `Guid.Empty`, иначе `400`) и `group` (до 80 символов) и изменяет весь выбранный набор в одной транзакции; если непустая группа ещё не существует в `fleet_groups`, она создаётся в той же транзакции. Если хотя бы один ID не относится к неотозванным рабочим станциям, возвращается `409` и откатывается весь пакет (включая создание группы). Ответ — `{updated: N}`; каждое назначение записывается в аудит как `assign_device_group`. `GET /fleet/versions` показывает версии зарегистрированных профилей по группам.

Для обновления выдайте отдельный ключ станции через `POST /fleet/windows-rollouts/key` с `deviceId`. Ответ содержит секрет только при выдаче. `POST /fleet/windows-rollouts` принимает `group`, `packageName` из локального каталога и необязательное `startsAt`. Станция получает доступное назначение через `GET /windows-deployment/assignment` со своим Bearer-ключом и скачивает только указанный сервером пакет по `GET /windows-deployment/package/{id}`. `GET /fleet/windows-rollouts` показывает назначения и состояние по сигналам агентов, `DELETE /fleet/windows-rollouts/{id}` закрывает выдачу пакета. Перевыпуск ключа и отзыв регистрации прекращают доступ по прежнему ключу.

`POST /device/ai-inventory` принимает `snapshotId`, `collectedAt` и массив `items` до 500 записей с полями `kind` (`desktop`, `cli`, `editor-extension`), `name` и `version`. Снимок требует действующую категорию `ai` и ключ регистрации Windows. События категории `ai` с источником `windows-ai` и действиями `client-focused` или `secret-detected` содержат только `application` и, для детектора, `detector`. `GET /events/workstations/{id}` возвращает последний снимок в поле `ai`. Политика хранит параметры в `aiControl`: `clients`, `detectSecrets`, `captureOnFocus`.

`GET /overview` возвращает счётчики устройств, событий, расследований и открытых инцидентов (для ролей с расследованиями) и состояние готовности. `GET /incidents` возвращает время события `occurredAt`. `GET /client-releases` возвращает пакеты из локального доверенного каталога: основное поле `name`/`sha256`/`size`/`downloadUrl` для EXE, необязательные `msiName`/`msiSha256`/`msiSize`/`msiDownloadUrl` для MSI и `toolName`/`toolSha256`/`toolSize`/`toolDownloadUrl` для портативной утилиты удалённой установки. Файлы скачиваются через `GET /client-releases/{filename}`. В каталоге одновременно хранится только последняя версия.

`POST /device/software-inventory` принимает `snapshotId`, `collectedAt` и массив `items` с `name`, `publisher` и `version`. Снимок требует ключ регистрации Windows и разрешение политики `software-inventory`. `GET /fleet/software` с правом `manage` агрегирует версии приложений. Поддерживаются `q`, `group`, `page`, `size`. `devices` считает зарегистрированные профили Windows.

`PATCH /users/{id}` с правом владельца принимает `role` и `active`. Фактическое изменение отзывает прежние сеансы. `GET /audit` с правом владельца поддерживает `q`, `action`, `before` и `limit`.

## Поиск и хронология расследования

`GET /events/subjects` доступен владельцу и специалисту ИБ. Передайте `q` от двух символов и при необходимости `from`, `to`, `limit`. Ответ содержит `devices` (`deviceId`, `hostname`, `sourceKind`, `lastSeenAt`) и `accounts` (`account`, `accountName`, `lastSeenAt`, `directoryName` — при сопоставлении через каталог). Поиск по устройствам идёт по началу имени, по пользователям — по вхождению имени или логина без учёта регистра; одинаковые имена с разных компьютеров объединяются. `accountName` — отображаемое имя пользователя; `account` сохраняет исходный идентификатор для точного фильтра. Выдаются только объекты с принятыми событиями за выбранный период. При поиске WEF имя относится к зарегистрированному коллектору. Исходная машина может быть указана в `context.originHost` самого события.

`GET /events/related` принимает те же объектные фильтры `deviceId`, `subjectDeviceId`, `account`, `accountName`, `configuredAccount` и период. Ответ `devices` содержит машины Windows с событиями объекта (`id`, `hostname`, `lastSeenAt`, `events`), а `cases` и `incidents` — доступные связанные расследования и инциденты. Для среза «пользователь на конкретной машине» передайте `account` вместе с `subjectDeviceId`.

`GET /events` и `GET /events/activity` принимают `from`, `to`, `deviceId`, `account`, `accountName` (фильтр по имени пользователя, в том числе по нескольким компьютерам и назначенной учётной записи), `configuredAccount`, `category`, `q`, `origin`, `caseId`, `material`. В ответе события есть `accountName` — отображаемое имя пользователя, вычисленное при приёме или сопоставленное из `device_accounts`/каталога. Поле `origin` относится к каналу сбора и принимает `browser`, `windows-security`, `powershell`, `wef`, `windows`, `directory`, `corporate`, `security`. При `caseId` сервер проверяет членство и выдаёт связанные события. `material` допускает `png`, `pdf` и `text` в выбранном деле. Для связанных материалов используется существующий защищённый URL `/cases/{id}/materials/{materialId}`. Без `caseId` список вложений отсутствует.

Для `GET /events` задайте `before` равным ID последнего полученного события, чтобы получить более ранние строки с теми же фильтрами и периодом. При смене любого фильтра передавайте запрос без курсора. Порядок стабилен при одинаковом времени событий. Сводка `/events/activity` рассчитывается по полному срезу, а время суток учитывается по UTC.

## Срез компьютера и происхождение записи

`deviceId` и `deliveryHostname` указывают регистрацию, принявшую участие в доставке. `eventHostname` указывает компьютер события, если он установлен по разрешённому источнику. Для WEF используется `originHost` из записи коллектора. Для управляемого браузера администратор может настроить привязку через `PUT /sources/{id}/browser-binding` с `{deviceId,configuredAccount}`. У будущих событий фиксируется снимок привязки. `subjectDeviceId` фильтрует компьютер с включением привязанного браузера. `configuredAccount` остаётся отдельным фильтром от `account` из первичной записи. Для Exchange используется `origin=exchange`.

`GET /events/workstations/{id}` возвращает имя регистрации Windows и разрешённые снимки оборудования и ПО. Для ПО доступны `q` и `page`. `GET /cases?q=...` ищет дела по названию в пределах членства.

## Снимок приложения и отчёт

Участник дела выдаёт одноразовое разрешение через `POST /cases/{id}/visual-upload-tickets` с `{eventId}`. Запись корпоративного приложения должна быть связана с делом. Зарегистрированное приложение передаёт утверждённый PNG в `POST /device/visual-material` с индивидуальным Bearer-ключом и заголовком `X-DLP-Visual-Ticket`. Сервер связывает оригинал с событием, рассчитывает SHA-256 и сохраняет локальный OCR. Разрешение действует десять минут и используется один раз.

`PATCH /cases/{id}` принимает `limitations` с пробелами и ограничениями источников. HTML и PDF поддерживают параметры `preset` (`full`, `management`, `operations`), `sections` (через запятую), `materials` (`all`, `images`, `documents`, `none`), `from` и `to` внутри периода дела. CSV, XLSX и ZIP выгружают текущее дело целиком.

## Фактический обмен

`POST /incidents/{id}/delivery` принимает `{integrationId,kind}` для `smtp` или `syslog`. `POST /cases/{id}/materials/{materialId}/analysis` запускает черновик Ollama по `{integrationId}`. `POST` и `GET /cases/{id}/materials/{materialId}/s3-copy` сохраняют или читают зашифрованную копию. Все действия с материалами проверяют членство. Фактический обмен авторизуется отдельно от проверки подключения. [Руководство по обмену](../wiki/Обмен-с-корпоративными-системами.md)

## Массовое копирование на USB

Политика с категорией `usb` может включать `usbMassCopyEnabled`, `usbMassCopyFiles` (2–1000, по умолчанию 20) и `usbMassCopyWindowSeconds` (10–3600, по умолчанию 300). Клиентская служба при достижении порога успешных `usb-file-copied` за окно отправляет `usb`/`windows-usb-control`/`usb-mass-copy` с контекстом устройства, `fileCount` и `windowSeconds`; сервер принимает событие только при включённом флаге политики и `fileCount >= usbMassCopyFiles`. [Массовое копирование на USB](26_usb_mass_copy.md)

## Водяные знаки и ВКС-контроль

Политика группы может включать категории `watermark` и `conference`. Для водяного знака доступны `watermarkOpacity` (0–255), `watermarkFontSize` (10–80), `watermarkAngle` (0–90) и `watermarkRefreshSeconds` (60–1800); оверлей показывается при активном приложении из `applications`. Для ВКС задайте `conferenceApplications` (до 50 имён процессов `*.exe`); клиент отправляет `conference` / `windows-conference` / `conference-started` (`application`) и `conference-ended` (`application`, `durationMs` 1–86 400 000), сервер проверяет приложение по списку политики. [Водяные знаки и ВКС](25_watermarks_conference.md)

## Каталог и режим только для чтения

`GET /api/v1/catalog` (любая действующая роль консоли) возвращает машиночитаемые справочники: `version`, `schema` (52), `categories` с подписями, `actions`, `fileOperations`, `sessionTypes`, `notificationKinds`, `notificationSeverities`, `roles`, `workCalendar`, `licensing`, `catalogs.usbDeviceClasses`. `GET /readonly/` — HTML-сводка только для чтения без операций записи; данные запрашиваются через `/api/v1/session` и `/api/v1/overview` под текущей сессией. [Серверный добор](27_server_parity.md)

## Тихий режим и защита от закрытия

Политика группы может включать `silentModeEnabled` (скрыть трей, окно статуса и индикатор записи у пользователя) и `tamperProtectionEnabled` (служба перезапускает завершённый агент в активных сеансах Windows); оба поля по умолчанию `false` и всегда видны администратору в JSON политики, статусах источников и аудите. [Тихая установка и защита](24_stealth_and_selfdefense.md)

## Интеграции и Syslog/CEF

`POST /integrations` принимает `kind` (`ldaps`, `smtp`, `exchange`, `syslog`, `s3`, `ollama`, `webhook`) и для `ldaps`/`syslog` — необязательный `caPem` (1–8 сертификатов УЦ в PEM, до 64 КиБ; неверный/не-УЦ отклоняется с `400`). Для `syslog` адрес имеет схему `tls://`, порт по умолчанию 6514: проверка `POST /integrations/{id}/test` отправляет CEF `DIAGNOSTIC`, а `POST /incidents/{id}/delivery` с `kind=syslog` — CEF `INCIDENT` в RFC 5424 с `externalId`, `cs1` (ID инцидента), `cs2` (ID события) и `outcome` (статус); действие/приложение/контекст события не передаются. [Интеграции: Syslog/CEF](21_integrations_syslog_cef.md)

## СКУД

`POST /skud/import` (право `manage`) принимает `{content}` с CSV UTF-8 (`timestamp,turnstile,card`, заголовок необязателен, RFC 4180-кавычки, до 1000 строк/256 КиБ) и возвращает `{rows, imported, duplicates, matched}`; дубликаты `(occurred_at, turnstile, card)` игнорируются, карта сопоставляется с `users.passNumber`, ошибки — `400` без частичного импорта. `GET /skud/events?q=&limit=` отдаёт `{total, matched, items}`. `POST /users` и `PATCH /users/{id}` принимают `passNumber` (1–64 символа `._-`, приводится к верхнему регистру, дубликат — `409`). [СКУД: импорт проходов](23_skud_import.md)

## Проверка адреса сервера

Владелец и администратор вызывают `POST /api/v1/settings/origin-check` с JSON `{"publicOrigin":"https://proxy.example.org:8443"}`. Пустой объект выбирает адрес из настроек. Проверка не сохраняет изменения. В разделе **Настройки системы** можно проверить введённый адрес до сохранения. Повторная проверка выполняется раз в минуту при видимой вкладке. Изменение адреса отключает повторение.

Сервер запрашивает `/healthz` без переадресации и cookies. Успех требует доверенной цепочки TLS, HTTP 200 и JSON с полем `status`, равным `ok`. Ответ проверки содержит `origin`, `status`, `code`, `message`, `checkedAt` и `elapsedMs`. Причины отказа — `dns`, `tls`, `timeout`, `connection`, `redirect`, `http`, `size` или `response`. В журнале действие `check_origin` содержит адрес и код результата.

Проверка отражает доступность с сервера. Она не устанавливает принадлежность ресурса к этому экземпляру и не проверяет разрешение DNS на других компьютерах. Адрес в настройках не меняет сетевую привязку, сертификат или конфигурацию обратного прокси.

## UDP-сокеты сети

`windows-network` принимает действие `udp-endpoint-observed` с контекстом `protocol=udp`, `application`, `processId`, `localAddress`, `localPort`, `networkService`. Удалённый адрес не передаётся (таблица UDP Windows его не содержит); DNS-запросы по-прежнему приходят как `dns-query`. [Сеть: UDP-сокеты](19_network_udp.md)

## Буфер обмена: файлы и изображения

Политика группы с категорией `clipboard` может включать `clipboardFilesEnabled` и/или `clipboardImagesEnabled` (по умолчанию `false`; без категории `clipboard` публикация отклоняется). При включённом флаге клиент отправляет `clipboard`/`windows-clipboard` события `files-copied` (`application`, `clipboardFileCount` 1–100, `clipboardFileNames` до 20 имён без путей) и/или `image-copied` (`application`, `clipboardImageSha256`, `clipboardImageBytes`, `clipboardImageWidth`, `clipboardImageHeight`) без содержимого. Текстовый `text-copied` работает как раньше. [Буфер обмена: файлы и изображения](18_clipboard_files_images.md)

## Командная строка процессов

Политика группы может включать `commandLineCaptureEnabled` (только вместе с категорией `process`; по умолчанию `false`). Событие `process-started` (`windows-security`, `eventId=4688`) может нести в контексте `commandLine` (1–1024 символа, без управляющих, кроме таба/переводов строк) — только при включённом флаге и после редактирования секретов клиентом. Сервер отклоняет событие с `commandLine` при выключенной политике или для другого действия/источника; поле доступно в правилах (`equals`/`contains`/`regex`/словарь/детекторы), отчётах и UI. [Командная строка процессов](17_command_line.md)

## Linux- и macOS-агенты

`POST /api/v1/enroll` с `platform=linux|macos` создаёт устройство с `source_kind` `linux`/`macos`; политика выбирается по группе/родительской/общей, как для Windows. Поля политики `unixPaths` (`id|/абсолютный/путь`, до 32), `unixLogPaths` (абсолютные пути лог-файлов, до 32) и `unixExcludedApplications` (имена процессов/WM_CLASS, до 100) валидируются `Administration.NormalizeUnix*`. Агент использует общие маршруты `GET /device/policy`, `POST /device/heartbeat`, `POST /device/events`; события `linux-*`/`macos-*` проверяются `UnixAgent.Validate` (файлы с `scopeId`/`relativePath`/`previousPath`, логи с `logPath`/`logLine`, окна с `application`/`wmClass`, команды с `application`/`tty`/`commandText`, буфер `clipboardText`, сеансы `session-started`/`session-ended`). `GET /events/coverage/{deviceId}` возвращает источники `linux-preload`, `linux-file`, `linux-logfile`, `linux-window`, `linux-tty`, `linux-clipboard`, `linux-session` и соответствующие `macos-*`. Устройства `linux`/`macos` входят в `/fleet/devices`, `/fleet/devices/{id}`, фильтр `/events?deviceId=...` и отчёты; отчёт по делу содержит раздел «Рабочие станции Linux и macOS».

## Шарды событий (гибридная аналитика)

`GET /api/v1/event-shards` (право `manage`) возвращает `months`: `month`, `rawRows`, `rawBytes`, `firstAt`, `lastAt` и `shard` (`table`, `rows`, `sizeBytes`, `rawRows`, `rawBytes`, `createdAt`, `createdBy`). `POST /api/v1/event-shards` с `{month:"YYYY-MM"}` создаёт агрегатную таблицу `event_shard_YYYYMM` за UTC-месяц (строки по дню/устройству/категории/источнику/действию), пишет `event_shards` и аудит `build_event_shard`; повтор — `409`. `DELETE /api/v1/event-shards/{month}` удаляет таблицу и метаданные с аудитом `delete_event_shard`, не затрагивая сырые события `events`. [Кластер и шарды](20_cluster_shards.md)

Дополнительные правила лимитов и ролей (0.40.1):

- `GET /windows-deployment/assignment` и `GET /windows-deployment/package/{id}` используют политику ограничения запросов `capture` (300 запросов в минуту на Bearer-ключ устройства/ключа развёртывания).
- Публичный API по ключу `GET /public/events`, `GET /public/incidents`, `GET /public/reports/{id}/run` ограничен политикой `public-api`: **300 запросов в минуту на IP-адрес клиента** (`429` при превышении). `last_used_at` ключа обновляется не чаще одного раза в минуту; проверка ключа, `scope` и аудит `api_access` выполняются на каждый запрос.
- `GET /external-media` (учёт внешних носителей) доступен всем аутентифицированным ролям (`owner`, `admin`, `analyst`) — раздел «Внешние носители» в консоли открывается и администратором; `PATCH /external-media/{id}` требует `manage` (`admin`, `owner`).
- Загрузка снимка `POST /device/screenshots/{id}` проверяет ключ устройства, актуальность версии и разрешение политики **до** чтения тела JPEG в память (при недействительном токене ответ `401` без чтения тела).
- `GET /client-releases/ad-bundle` проверяет наличие MSI в каталоге, отсутствие симлинка **и совпадение фактического размера файла с `MsiSize` каталога** (`HasUsableMsi`), а также потоковую сверку SHA-256 при сборке ZIP; соединение БД на время сборки ZIP не удерживается. Временные ZIP с `enrollmentKey` создаются с правами `0600` на Linux. Повторно скачиваемые пакеты (`Administration.Package`) кэшируют результат проверки SHA-256 по ключу `(путь, размер, mtime UTC, ожидаемый хеш)` и каждый раз проверяют размер файла.
