# ETW-атрибуция инициатора

Раздел описывает определение фактического инициатора файловых операций, копирования и попыток записи на внешние носители, а также печати по ETW `Microsoft-Windows-Kernel-File` и данным спулера Windows. Источник идей — `recon/stofcop/04_data_model.md` (измерения `account_id`, `application_id`, `device_id`; `FileOperation`/`PrintDoc`) и `05_hidden_zones_monitoring.md` (файловые операции, теневые копии, спулер, ВНИ и попытка записи); схема, контракты, код и тексты собственные. TLS-интерцепция, драйверы ядра и скрытые механизмы не используются.

## Назначение

До 0.22.0 `windows-file-ops` и `usb-file-copied` атрибутировались учётной записи и сеансу процесса агента или активному консольному пользователю, а печать — владельцу задания `Win32_PrintJob`. В 0.22.0 служба `DLPsimpleDeviceControl` (LocalSystem) принимает ETW-события `Microsoft-Windows-Kernel-File` и определяет для операции реальный процесс: PID, SID из токена процесса, сеанс и имя приложения. Сервер хранит эти поля отдельно, проверяет контракт и показывает инициатора в событиях, инцидентах, отчётах, правилах и покрытии источников.

## Архитектура клиента

- **ETW-сессия** — `client/EtwFileMonitor.cs` создаёт real-time сессию `DLPsimple-KernelFile-Etw` для провайдера `edd08927-9cc4-4e65-b970-c2560fb5c289` (`Microsoft-Windows-Kernel-File`) с ключевыми словами `0x1FF0` (имена, создание, чтение/запись, закрытие, delete/rename, создание нового файла) на уровне `Verbose`. Сессия работает только когда политика разрешает категорию `file` или `usb`; при выключении обеих категорий или остановке службы сессия закрывается. Статус (`ready`, `disabled`, `etw-unavailable`, `stopped`) пишется в `usb-control-status.json` и heartbeat как `etw` и `etwError`.
- **Обработка событий** — Kernel-File ID 12 (`Create`) даёт соответствие `FileObject`/IRP → путь; ID 30 (`CreateNewFile`) и 10 (`NameCreate`) — создание; ID 16 (`Write`) — запись по `FileObject`/`FileKey`; ID 27 (`RenamePath`) и 26 (`DeletePath`) — переименование/удаление; ID 24 (`OperationEnd`) — статус завершения IRP. Пути `\Device\HarddiskVolumeN\...` переводятся в буквы дисков через `QueryDosDevice`; учитываются только пути внутри `fileScopes` и смонтированных томов из `tracked` USB-устройств.
- **Определение инициатора** — PID из заголовка ETW-события (PID ≤ 4 и системные события записи кэша не подменяют инициатора) преобразуется через `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` → токен (`TokenUser` SID), `ProcessIdToSessionId`, `QueryFullProcessImageName`. Результат кешируется по PID; для каждого пути хранится последняя операция по типу (`create`, `write`, `delete`, `rename`) с временем, что исключает подмену пользовательской операции системным сканированием. При задержке доставки ETW буфером (`FileSystemWatcher` срабатывает раньше) поиск повторяется до 800 мс; `file-deleted` и `file-renamed` в `FileOperationMonitor` публикуются с задержкой 900 мс.
- **USB** — `usb-file-copied` формируется по появлению файла в томе (`FileSystemWatcher`) с инициатором из ETW-карты пути (иначе — активный консольный пользователь, `initiatorSource=active-user-fallback`). При `OperationEnd` со статусом `0xC00000A2` (`STATUS_MEDIA_WRITE_PROTECTED`) для смонтированного тома в режиме `readonly`/`block` формируется новое событие `windows-usb-control` / `usb-write-blocked` с относительным путём, именем файла, устройством и инициатором.
- **Печать** — захват спулера `PrintSpoolMonitor` остаётся в той же LocalSystem-службе. Владелец задания определяется по `Win32_PrintJob` (ближайшее `TimeSubmitted`), переводится в SID и сеанс; событие `print-shadow-captured` получает `initiatorSource=print-owner`. Точный PID и имя приложения, отправившего задание, через `Win32_PrintJob` недоступны; Kernel-File для `*.SPL` показывает процесс `spoolsv.exe`, а не приложение-источник. Это принятое ограничение без minifilter/PrintService API.

## Контракт событий и сервера

Новые поля контекста (строки, до 100 символов, проверяются на сервере):

| Поле | Значение |
| --- | --- |
| `initiatorPid` | PID процесса-инициатора, целое > 4, до 10 цифр (только при `initiatorSource=etw`) |
| `initiatorApplication` | имя EXE в нижнем регистре (до 100 символов, `^[a-z0-9][a-z0-9 ._-]{0,95}\.exe$`) |
| `initiatorSource` | `etw`, `print-owner` или `active-user-fallback` |

- В `windows-file-ops`, `windows-usb-control` (`usb-file-copied`, `usb-write-blocked`) и `windows-print-spool` (`print-shadow-captured`) верхнеуровневые `account`/`session` содержат SID и номер сеанса фактического инициатора (если ETW/владелец задания определён), поэтому инциденты, поиск пользователя и хронология показывают `user2`, а не учётную запись агента. В контексте дополнительно сохраняются `initiatorPid`, `initiatorApplication`, `initiatorSource`.
- Миграция `server/Sql/041.sql` добавляет в `events` колонки `initiator_account`, `initiator_account_name`, `initiator_session`, `initiator_process_id`, `initiator_application`, `initiator_source` с проверками источника и PID; значения заполняются из проверенного события. API хронологии возвращает `initiatorAccount`, `initiatorAccountName`, `initiatorSession`, `initiatorProcessId`, `initiatorApplication`, `initiatorSource` рядом с обычными полями.
- Валидация `WindowsAssetAudit.ValidateInitiator`: `initiatorSource=etw` требует корректный PID > 4 и необязательное корректное имя EXE; `print-owner`/`active-user-fallback` не принимают PID/приложение. Поля допустимы только в перечисленных источниках; для остальных источников контекст очищается. `usb-write-blocked` требует `initiatorSource=etw|active-user-fallback`, `usbDecision=blocked|readonly`, корректные `relativePath` и `fileName`.
- Правила: новые поля доступны в конструкторе (`initiatorPid`, `initiatorApplication`, `initiatorSource`), добавлен шаблон `usb-write-blocked` («Попытка записи на заблокированный USB-носитель»); существующие `file-archive`, `usb-file-copied` и правила по `application`/`fileName` работают с новыми событиями.
- Отчёты: поля инициатора входят в раздел «Файлы, USB и печать на рабочих местах» и в колонку подробностей HTML/PDF/CSV/XLSX; метка действия `usb-write-blocked` — «Попытка записи на заблокированный внешний носитель».
- Покрытие и прозрачность: в `GET /events/coverage/{id}` добавлен канал `etw` (категории `file`,`usb`) со статусом из heartbeat; карточка покрытия показывает «ETW-атрибуция инициатора», а панель «Активные модули политики» поясняет использование ETW службой. При недоступности ETW приложение `file-ops` работает в резервном режиме пользовательского `FileSystemWatcher`, а `etw` показывает `etw-unavailable`/`service-unavailable`.

## Ограничения

- Точная атрибуция файловых операций работает для локальных томов, отображаемых в буквы дисков; для сетевых/нестандартных провайдеров и очень короткоживущих процессов без доступного токена используется `active-user-fallback`. Для приложений, работающих от `SYSTEM`, инициатор может быть `S-1-5-18` — это фактический процесс, а не ошибка.
- `usb-write-blocked` фиксируется по `STATUS_MEDIA_WRITE_PROTECTED` для смонтированного тома в `readonly`; при полностью отключённом/offline томе (`block`) Windows может отклонить обращение до файловой системы, и ETW не увидит операцию. Гарантированное событие pre-write для обоих режимов и массовое копирование требуют minifilter (план в `docs/12_usb_device_control.md`).
- Для печати точно определяются SID, пользователь и сеанс владельца задания; PID и имя приложения-отправителя не входят в `Win32_PrintJob` и требуют PrintService/XPS-расширения или minifilter. При нескольких одновременных заданиях владелец выбирается по ближайшему `TimeSubmitted` (существующее ограничение).
- ETW не является драйвером и не блокирует операции: он только наблюдает и атрибутирует. Скрытые сессии и сбор содержимого файлов не выполняются; ETW-сессия видна в `logman query -ets` и закрывается при отключении категорий `file`/`usb`.

## Проверки

- `client/tests`: `InitiatorInfo.Apply` (PID/application/source и отсутствие PID у fallback), политики и существующие проверки; `dotnet run --project client/tests/DLPsimple.Client.Tests.csproj -c Release`.
- `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ `dlpsimple-server:etw`, миграция `041.sql`): поля инициатора, валидация `etw`/`print-owner`/`active-user-fallback`, отклонение неверных комбинаций, новое действие `usb-write-blocked`, шаблон правила, колонки/API, покрытие `etw`.
- Живая проверка W002: файловые операции `00-0\gpt-audit` (сеанс 0) при активном агенте `W002\user1` (сеанс 34) — `file-created`/`changed`/`renamed`/`deleted` с `etw` PID/приложением; копирование на виртуальный USB-носитель; попытка записи в `readonly`; печать задания `W002\user2` (сеанс 0); инциденты показывают фактического пользователя. Результаты и ограничения — в `docs/11_shadow_copies.md`, `docs/12_usb_device_control.md` и `docs/TESTING.md`.
