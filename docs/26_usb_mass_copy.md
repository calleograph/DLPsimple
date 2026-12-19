# Массовое копирование на USB, ВНИ и сессии

Раздел закрывает остаточные пункты среза 5: массовое копирование файлов на съёмный носитель и отправку сообщения кнопкой в веб-мессенджерах, а также фиксирует состояние классификации ВНИ, RDP/сессий, offline-тома и внешних почтовых/мессенджер-каналов.

## 1. Массовое копирование на USB (`usb-mass-copy`)

- Политика с категорией `usb` (миграция `051.sql`, schema 51):
  - `usbMassCopyEnabled` (boolean, по умолчанию `false`);
  - `usbMassCopyFiles` (2–1000, по умолчанию 20);
  - `usbMassCopyWindowSeconds` (10–3600, по умолчанию 300).
- Клиентская служба `DLPsimpleDeviceControl` (LocalSystem) уже формирует `usb-file-copied` по событиям ETW/наблюдателя; при включённом флаге она хранит времена успешных копирований по ключу устройства в окне `usbMassCopyWindowSeconds`. При достижении порога `usbMassCopyFiles` отправляется событие `usb` / `windows-usb-control` / `usb-mass-copy` / `observed` с контекстом устройства (`deviceClass`, `deviceInstanceId`, `volumeSerial`, `vidPid`/`hardwareSerial`, `mountPoint` при наличии, `usbPolicyMode`, `usbDecision`) и полями `fileCount`, `windowSeconds`, инициатор (`initiator*`). Повторное событие по тому же устройству — не чаще одного окна; счётчик сбрасывается после события.
- Сервер (`WindowsAssetAudit.ValidateUsbControl`) принимает `usb-mass-copy` только если:
  - `usbMassCopyEnabled=true` в политике устройства;
  - `fileCount` 2–100000 и не меньше `usbMassCopyFiles` политики;
  - `windowSeconds` 10–3600;
  - валидны SID/сеанс, устройство и инициатор; лишние поля отбрасываются.
- Метка действия — «Массовое копирование файлов на внешний носитель»; событие доступно в хронологии, отчётах, покрытии `usb-control` и правилах (поля `fileCount`, `windowSeconds`, `deviceClass` и др.).
- Ограничения: событие является пороговым сигналом по успешным копированиям, а не блокировкой; при потере ETW/наблюдателя или очень быстром копировании короче интервала опроса счётчик может быть неполным. Гарантированный pre-write для offline-тома и блокировка до записи требуют minifilter и не реализованы (см. `docs/12_usb_device_control.md`); `block` для смонтированного тома переводит диск в offline/readonly средствами `IOCTL_DISK_SET_DISK_ATTRIBUTES`.

## 2. Отправка кнопкой в веб-мессенджерах

- Расширение Chromium 0.5.1 (`client/browser/content.js`) на разрешённых узлах `webCommunicationHosts` фиксирует исходящее сообщение:
  - по Enter в `textarea`/`contenteditable` (как раньше);
  - по клику на кнопку отправки (`button`, `[role="button"]`, `input[type=submit|button]`) — текст ищется в связанном `textarea`/`contenteditable`/`input` внутри формы или ближайших родителей/предыдущего элемента; пустой/слишком длинный текст игнорируется;
  - одинаковый текст в пределах 1,5 с не дублируется (Enter + click по одной кнопке дают одно событие).
- Контекст события `messenger` / `managed-browser` / `messenger-message` прежний: `pageUrl`, `service`, `direction=outgoing`, `messageText` до 4000 символов, метаданные вложений (имена/число, без содержимого). Серверная валидация не менялась.
- Ограничение: эвристика кнопки покрывает типовые веб-чаты; нестандартные виджеты без DOM-связи поля и кнопки, входящие сообщения, звонки и десктопные клиенты не перехватываются; отправка через `contenteditable` без `textarea`/input может не найти текст, если кнопка находится далеко от редактора.

## 3. Классификация ВНИ, RDP/сессии и внешние каналы

- **Классификация ВНИ**: реестр `external_media` и `DeviceControlEngine` классифицируют устройства как `flash`, `external-disk`, `cd-dvd`, `mtp`, `unknown`, хранят VID/PID, аппаратный и томный серийные номера, метку/ФС/объём, ответственного и режим `default`/`allow`/`readonly`/`block`; используется для белых списков и правил `usbMediaRules` (0.20.2, 0.22.0). Маркеры-метки и персональные права по каждому пользователю в менеджер ВНИ не входят — зафиксировано в `docs/12_usb_device_control.md`.
- **Учётные записи, сессии, RDP**: `SessionMonitor` (WTS-уведомления `console-connected`, `remote-connected`, `remote-disconnected`, `logon`, `logoff`, `locked`, `unlocked`) и Security 4624/4634/4647/4800/4801 (с `LogonType` 2/10/11/12, атрибуция SID/сеанс) уже реализованы; события входят в категорию `session`, покрытие `session`/`windows-session-audit`, отчёты и правила. Смена пользователя/блокировка фиксируются событиями `locked`/`unlocked`/`logon`/`logoff`.
- **Приложения и активность**: `foreground-entered`/`foreground-left`/`foreground-observed`, `active`/`idle`, `workstation_observations` и отчёты рабочего времени реализованы в 0.18–0.21; `TTY` Linux/macOS — сбор команд из истории shell (0.24), Windows cmd-spy — через `commandLine` 4688 (0.25, ограничение с перезагрузкой EventLog) и PowerShell 4104.
- **Offline USB-том в `block`**: без minifilter ядро не перехватывает запись до ФС для offline-тома; для смонтированного тома применяется `IOCTL_DISK_SET_DISK_ATTRIBUTES` (0.20.2). Требуется драйвер/maxifilter — осознанно не внедрялось.
- **Outlook/MAPI и десктопные мессенджеры**: требуют COM/MAPI-перехватчика или доступа к зашифрованным локальным хранилищам клиентов; на стенде W002 эти клиенты не установлены, а серверные Exchange/Postfix-коннекторы уже работают. Реализация отложена с причиной (нет проверяемого канала/клиента и отдельного решения по учётным данным); веб-мессенджеры покрываются расширением, почта Thunderbird — mbox, Exchange/Postfix — серверными импортёрами.

## 4. Проверки

- Клиентские unit-тесты: десериализация `usbMassCopyEnabled`/`usbMassCopyFiles`/`usbMassCopyWindowSeconds` и значения по умолчанию для старых политик.
- `node client/browser/test.mjs`: отправка сообщения кнопкой (одно событие при двойном клике) и по Enter, дедупликация; `node --check`.
- `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (миграция `051.sql`): отказы диапазонов/без категории `usb`, сохранение/выдача политики, приём `usb-mass-copy` при `fileCount >= usbMassCopyFiles`, отказы при малом `fileCount`/неверном окне, метка действия.
- Release-сборки сервера/клиента/утилизатора; живая проверка W002 (0.34.0): политика с `usbMassCopyEnabled=true` и порогом на виртуальном USB-контроллере (копирование N файлов → `usb-mass-copy`), кнопка отправки в тестовом веб-чате; после проверки политика снята, тестовые события/файлы удалены.

## Живая проверка W002 (0.34.0)

- USB: политика `mass-live` v54 (`usbControlEnabled=true`, `usbControlMode=monitor`, `usbMassCopyEnabled=true`, `usbMassCopyFiles=2`, `usbMassCopyWindowSeconds=60`); запись 3 файлов на `F:` (`SYNTHETIC`, FAT32) пользователем `W002\user1` (сеанс 34) дала событие `usb-mass-copy` с `fileCount=2`, `windowSeconds=60`, `deviceClass=flash`, `initiatorSource=etw`, `initiatorApplication=powershell.exe`; метка действия «Массовое копирование файлов на внешний носитель».
- Веб-мессенджер: Chromium 136 с расширением 0.5.1 на тестовой странице — двойной клик по кнопке отправки дал одно событие `messenger-message`, отправка другого текста по Enter — второе; оба с `direction=outgoing`.
- Очистка: группа W002 снята (политика v42), тестовые файлы и USB-подключение удалены, Chrome остановлен, токен и ключи реестра удалены.
