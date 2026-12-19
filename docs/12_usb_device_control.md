# Управление USB-устройствами и учёт внешних носителей (ВНИ)

Источник идей: `recon/stofcop/05_hidden_zones_monitoring.md` (раздел 6, USB/устройства/ВНИ), `02_agents_windows.md` (службы и драйверы), `12_summary_for_builder.md`. Код, строки интерфейса и структура данных собственные; формулировки и ассеты вендора не копируются.

## Назначение

Срез добавляет машинный контроль съёмных носителей и реестр внешних носителей информации (ВНИ):

- режимы `monitor` (наблюдение и события без ограничений), `block` (блокировка доступа) и `readonly` (только чтение);
- белые списки устройств по серийному номеру, VID/PID и префиксу ID, а также по классам (`flash`, `external-disk`, `cd-dvd`, `mtp`);
- исключения по пользователю и группе (SID или `ДОМЕН\пользователь`; группы — по SID из токена активного пользователя);
- учёт томов и серийных номеров в реестре ВНИ, классификация, ответственный, описание и индивидуальный режим доступа (`default`/`allow`/`readonly`/`block`), который доставляется агентам как `usbMediaRules`;
- события подключения/отключения, применения блокировки/только чтения и записи файлов на съёмный носитель.

## Архитектура

- **Служба Windows `DLPsimpleDeviceControl`** (LocalSystem, автозапуск) входит в тот же исполняемый файл `DLPsimple.Client.exe` и запускается с аргументом `--device-control`. Установщик Inno и MSI регистрируют/запускают службу; при обновлении служба останавливается до замены файлов и запускается заново. При удалении служба удаляется. Служба также ведёт захват спулера печати (см. `docs/11_shadow_copies.md`), поэтому каталог `spool\PRINTERS` читается от LocalSystem без ручных ACE на каждом хосте.
- Служба читает общую машинную регистрацию `%ProgramData%\DLPsimple\shared\registration` (DPAPI LocalMachine) и получает политику `/api/v1/device/policy` с токеном устройства каждые 15 секунд. Последняя политика кэшируется в `%ProgramData%\DLPsimple\device-control\policy.dat` (DPAPI LocalMachine), поэтому при недоступности сервера enforcement сохраняется по последней известной версии; при отзыве регистрации (401/403) ограничения снимаются, кэш очищается, статус — `registration-rejected`.
- Служба пишет статус в `%ProgramData%\DLPsimple\shared\usb-control-status.json` (`status`, `policyVersion`, `mode`, `enabled`, `activeUser`, `lastError`, `printSpool`); агент в каждом heartbeat передаёт `usb-control` (`disabled`, `monitor`, `blocking`, `readonly`, `not-registered`, `registration-rejected`, `waiting-for-policy`, `service-unavailable`, `error`) и отключает резервный пользовательский монитор `usb-device`, пока служба активна. Если служба отсутствует/не отвечает дольше 45 секунд, остаётся прежний монитор `windows-usb-device`.
- События службы ставятся в локальную очередь `%ProgramData%\DLPsimple\device-control\events` (DPAPI LocalMachine, до 2000 записей) и выгружаются напрямую `POST /device/events`; атрибуция — SID и номер сеанса активного консольного пользователя (`WTSQueryUserToken`), при отсутствии — `S-1-5-18`/сеанс `0`.
- Служба отслеживает съёмные тома через `FileSystemWatcher` и отправляет `usb-file-copied` с путём, именем, размером и типом файла. Содержимое файлов на USB пока не копируется (встроенные теневые копии относятся к каналам `file`/`print`).

## Принудительное ограничение

Для дисков (USB/SD/MMC, кроме системного) служба использует документированный IOCTL `IOCTL_DISK_SET_DISK_ATTRIBUTES` (`DeviceIoControl` на `\\.\PhysicalDriveN`, буфер `SET_DISK_ATTRIBUTES`, `Version=sizeof`, `Persist=0`, маска `OFFLINE|READ_ONLY`). Состояние диска читается через `MSFT_Disk` (`Number`, `IsOffline`, `IsReadOnly`); запись атрибутов выполняется IOCTL, а не WMI-методом.

- `block` — диск переводится в автономный режим (`DISK_ATTRIBUTE_OFFLINE`): тома исчезают, чтение и запись недоступны; при снятии ограничения атрибут очищается, диск возвращается в оперативный режим;
- `readonly` — устанавливается `DISK_ATTRIBUTE_READ_ONLY`: запись блокируется ядром Windows с ошибкой «The media is write protected»; чтение доступно; снятие возвращает запись;
- `monitor`/`allowed` — ограничения снимаются только если их применила служба (состояние применённых ограничений хранится в `applied.json`; чужие offline/read-only диски без записи службы не изменяются);
- при остановке службы, отзыве регистрации и отключении категории/регистрации применённые ограничения снимаются (fail-safe доступность), после запуска политика применяется заново.

События `usb-device-blocked` / `usb-device-readonly` создаются только после успешного применения ограничения. При ошибке (диск не найден, IOCTL вернул ошибку) событие не создаётся, а текст ошибки остаётся в `lastError` статуса службы и heartbeat; ранее в 0.20.1 ошибка WMI-вызова могла очищаться на следующем цикле — исправлено в 0.20.2.

**Найденный дефект 0.20.1 и исправление 0.20.2.** В 0.20.1 ограничения вызывались через `ManagementObject.InvokeMethod("Offline"/"SetAttributes")`; на виртуальном USB-диске этот вызов не менял состояние диска, но служба считала его успешным и отправляла событие `usb-device-blocked` (статус `blocking` при доступном томе). В 0.20.2 переход выполнен через `DeviceIoControl`/`IOCTL_DISK_SET_DISK_ATTRIBUTES`; живая проверка подтвердила фактическое отключение и защиту от записи.

Классы: `flash` (USB removable), `external-disk` (USB-диск с признаком Fixed/External), `cd-dvd` (оптические приводы), `mtp` (портативные устройства WPD). Для `cd-dvd` и `mtp` служба ведёт учёт и события, но не применяет `Offline`/`IsReadOnly` (оптические диски и так только для чтения; блокировка MTP требует управления PnP-устройством/драйвера — план). WPD-узлы `SWD\WPDBUSENUM\...USBSTOR...`, которые Windows создаёт для обычных USB-флешек, отфильтрованы от MTP (исправлено в 0.20.2: ранее такой узел давал ложное событие и строку MTP в ВНИ).

Kernel-minifilter для этого среза не потребовался: блокировка/только чтение/белые списки обеспечиваются штатным стеком хранения Windows по дискам, служба работает без драйвера и подписи драйвера. Ограничения подхода и план minifilter — ниже.

## Политика и сервер

Миграция `server/Sql/039.sql`:

- поля `policies`: `usb_control_enabled` (по умолчанию `false`), `usb_control_mode` (`monitor`/`block`/`readonly`), `usb_allowed_devices text[]`, `usb_allowed_classes text[]`, `usb_excepted_users text[]`;
- таблица `external_media`: серийный номер тома, аппаратный серийный номер, ID устройства, VID/PID, класс, метка, ФС, размер, первое/последнее появление, последний компьютер/пользователь/устройство, ответственный, описание, режим доступа `access_mode` (`default`/`allow`/`readonly`/`block`), уникальность по `(volume_serial, hardware_serial)`.

Валидация политики: включение управления требует категорию `usb`; режим только из допустимых; белый список устройств — до 100 записей формата «серийный номер», `vid:VVVV:PPPP` (нормализуется к нижнему регистру) или `id:префикс`; классы только `flash/external-disk/cd-dvd/mtp`; исключения пользователей — SID или `ДОМЕН\имя` без пробелов и управляющих символов. Поля входят в версии/откат политики, шаблоны (`dlp-standard` включает `usbControlEnabled: true`, режим `monitor`; `basic-audit` и `ai-control` — выключено), редактор политики и `/api/v1/device/policy` (включая `usbMediaRules` из таблицы `external_media` с режимами, отличными от `default`).

Порядок принятия решения в `UsbPolicy`: базовый режим `mode`; затем совпавшие правила `usbMediaRules` (приоритет `block` > `readonly` > `allow`; правило `allow` в базовом `monitor` оставляет `monitored`); затем исключение пользователя/группы или белый список устройств/классов снимает `blocked`/`readonly` до `allowed`. Если `usbControlEnabled=false`, правила ВНИ не применяются (устройства наблюдаются). Для `cd-dvd`/`mtp` решение всегда `monitored` и ограничение не применяется.

ВНИ API и интерфейс: `GET /api/v1/external-media` (право `investigate`) и `PATCH /api/v1/external-media/{id}` (право `manage`: ответственный, описание, класс, режим доступа; аудит `update_external_media`), страница «Внешние носители» в веб-консоли.

События (`windows-usb-control`, категория `usb`, метаданные в белом списке): `usb-volume-mounted`, `usb-volume-unmounted`, `usb-device-blocked`, `usb-device-readonly`, `usb-file-copied`; поля `deviceClass`, `deviceInstanceId`, `volumeSerial`, `hardwareSerial`, `vidPid`, `mountPoint`, `volumeLabel`, `fileSystem`, `totalBytes`, `usbPolicyMode`, `usbDecision`, для копий — `relativePath`, `fileName`, `fileSize`, `mediaType`. Валидация строгая: SID и цифровой сеанс, допустимые классы/форматы, для enforcement требуется `usbControlEnabled` и согласованные `usbPolicyMode`/`usbDecision`, для копий — относительный путь и непустой файл. Каждый принятый mount/enforcement/копия обновляют `external_media`. Добавлены русские подписи действий, поля отчётов, раздел отчёта «Файлы, USB и печать на рабочих местах», канал покрытия `usb-control` и шаблоны правил `usb-device-blocked`, `usb-file-copied`.

## Проверки

- `tests/server-smoke.py` на чистом образе (`/tmp/opencode/test-server-usb3c.log`, миграция `039.sql`): валидация/нормализация политики USB, шаблоны политики и правил, строгий контракт событий `windows-usb-control` (5 принятых, 9 отклонённых), подписи, реестр `external_media` для flash/external-disk/MTP, изменение ответственного/режима, отказы прав и валидации, передача `usbMediaRules` в политику устройства, покрытие `usb-control`. Полный набор также проходит в CI выпуска 0.20.1 (серверная часть в 0.20.2 не менялась; версия в smoke обновлена).
- Клиентские переносимые тесты: десериализация новых полей политики и значения по умолчанию для старых ответов; `UsbPolicy` — режимы, белые списки по serial/vid/id/class, пользовательские исключения, медиа-переопределения `allow/block/readonly`, `cd-dvd`/`mtp` не блокируются, статусы модуля.
- Playwright (`/tmp/opencode/ui-check-usb-020.cjs`): поля USB в политике, применение шаблона, отправка формы; страница ВНИ, диалог редактирования и PATCH; ширины 390/1024/1440 без переполнения и ошибок JS.
- Живая проверка W002 0.20.2 на виртуальном USB-контроллере — ниже.

## Живая проверка на виртуальном USB-контроллере (0.20.2)

W002 — физический ПК Gigabyte Z68XP-UD3 без гипервизора; физической флешки на нём нет. Для проверки USB-транспорта, драйвера Windows, службы, блокировок и ВНИ использован виртуальный USB-контроллер по USB/IP: на Linux-хосте `192.168.1.131` загружен `usbip-vudc`, создан composite-gadget (`g_mass_storage` с образом FAT32 128 МиБ, MBR, метка `SYNTHETIC`, файл `test.txt`; после проверки `removable=1`, Windows видит `DriveType=Removable`) и запущен `usbipd -e -D -4 -t3240`. На W002 установлен подписанный USB/IP-клиент `USBip-0.9.8.1-x64.exe` (Authenticode: Cloudyne Systems / Scheibling Consulting AB; SHA-256 дистрибутива `38cad6d4432b52d5bb9409d9ad03b72fdffc4ada4cd3a48fbeca1a2752a8518a`), устройство подключено командой `usbip.exe attach -r 192.168.1.131 -b usbip-vudc.0`. Windows видит реальный USB-диск `USBSTOR\DISK&VEN_LINUX&PROD_FILE-STOR_GADGET&REV_0700\0123456789&0`, `BusType=USB`, 128 МиБ.

Проверено на W002 (Windows 10 19045, служба `DLPsimpleDeviceControl` и агент обновлены из рабочей сборки 0.20.2; политики публиковались через API dlp1, затем исходная политика восстановлена версией 30):

- **monitor** (версия 20): подключение дало `usb-volume-mounted` (`deviceClass=external-disk`, серийник `0123456789`), запись `F:\copy-live-test.txt` дала `usb-file-copied` с `relativePath`, `fileName`, `fileSize=31`, `mediaType=text/plain`; отключение — `usb-volume-unmounted` и строка в `external_media`. После `removable=1` устройство классифицируется как `flash` (метка `SYNTHETIC`).
- **block** (версия 21/27): диск переведён в `IsOffline=true`, том `F:` исчез, чтение и запись невозможны (`Cannot find drive`), событие `usb-device-blocked`; `lastError` пуст.
- **readonly** (версия 22): `IsOffline=false`, `IsReadOnly=true`, чтение `test.txt` работает, запись отклонена «The media is write protected», событие `usb-device-readonly`; возврат в оперативный режим восстановил запись.
- **Белые списки** (режим `block`): класс `external-disk` (версия 23), серийный номер `0123456789` (версия 24), `vid:1d6b:0104` (версия 25) и исключение `W002\user1` (версия 26) — во всех случаях диск оставался доступен для чтения и записи, `applied.json` пуст.
- **ВНИ**: при политике `block` без списков `PATCH external-media` → `accessMode=allow` (версия 27) вернул доступ; при `usbControlEnabled=true`, `usbControlMode=monitor` правило `accessMode=block` перевело диск в offline (`usb-device-blocked`) и вернуло онлайн после `default`.
- **Ошибки 0.20.1**: проверка выявила, что WMI `Offline`/`SetAttributes` через `ManagementObject.InvokeMethod` не применял ограничения; после перехода на `IOCTL_DISK_SET_DISK_ATTRIBUTES` все режимы подтверждены фактическим состоянием диска. Также отфильтрован ложный WPD-узел `SWD\WPDBUSENUM\...USBSTOR...` (ранее давал `usb-device-blocked` для устройства класса `mtp`).

### Физический USB-том на W002

Физическая флешка/внешний диск на W002 по-прежнему отсутствуют, поэтому реальный физический носитель и другой USB-контроллер не проверялись. Виртуальный USB-контроллер подтверждает путь Windows (USBSTOR → `MSFT_Disk` → IOCTL → тому), но перед пилотом проверьте на реальной флешке (FAT32/NTFS) или внешнем USB-диске:

1. Подключить физический носитель к W002 или ВМ с пробросом USB; убедиться в `usb-volume-mounted` и строке в «Внешних носителях».
2. Проверить `block` (том исчезает, доступ невозможен, событие `usb-device-blocked`), `readonly` (запись — «The media is write protected», событие `usb-device-readonly`), возврат `monitor`.
3. Проверить белый список по серийному номеру/VID-PID/ID/классу и исключение пользователя, индивидуальный режим ВНИ.
4. Проверить `usb-file-copied` при записи файла и `usb-volume-unmounted` при извлечении.

### Ограничения и план

- **Попытка записи при блокировке**: с 0.22.0 служба формирует событие `windows-usb-control` / `usb-write-blocked` по ETW `Microsoft-Windows-Kernel-File` (`OperationEnd` со статусом `STATUS_MEDIA_WRITE_PROTECTED`) для смонтированного тома в режиме `readonly`/`block`; в контексте `relativePath`, `fileName`, устройство и инициатор (PID/SID/сеанс/приложение). Для полностью отключённого/offline тома Windows может отклонить обращение до файловой системы — тогда ETW-события нет; гарантированный pre-write и массовое копирование требуют minifilter (план: pre-write callback с SID/PID актора, подпись драйвера через HLK/EV — отдельный согласованный этап).
- **Точный инициатор** `usb-file-copied` и `usb-write-blocked` — процесс из ETW (PID, SID, сеанс, приложение), в том числе из другого сеанса; при недоступности ETW/несовпадении пути используется активный консольный пользователь (`initiatorSource=active-user-fallback`). Живая проверка 0.22.0: копирование и попытка записи из `00-0\gpt-audit` при активном агенте `W002\user1` дали `accountName: 00-0\gpt-audit` (сеанс 0), `initiatorSource=etw`.
- **MTP и CD/DVD**: классифицируются и учитываются в ВНИ и событиях, но принудительно не блокируются (MTP — нет дискового тома; CD/DVD — только чтение по природе). Для MTP план — управление PnP-устройством WPD.
- **Массовое копирование** (блокировка при N файлах/объёме за период) в срез не входит: есть события копий и лимит 300 событий/мин; пороговые правила — в правилах/отчётах и следующем этапе.
- **Остановка службы** снимает ограничения (fail-safe); сохранение блокировки при остановленной службе требует отдельного согласованного решения (драйвер/сервис).
