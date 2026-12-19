# Сеть, почта, мессенджеры и веб без TLS-интерцепции

Источник идей: `recon/stofcop/04_data_model.md` (типы событий `NetworkConnection`, `Web`, `Mail`, `Im`, `FTP`, `FormData` и настройки сети/почты/мессенджеров), `05_hidden_zones_monitoring.md` (разделы 7–8: сеть, веб-трафик, веб-формы, почта, мессенджеры, локальные адреса), `10_integrations_and_api.md` (Integration API, ICAP, почтовый граббер, Syslog/CEF как отдельные интеграции). Код, схема, тексты и интерфейс собственные; исходники, дампы и формулировки вендора не копируются.

TLS-интерцепция и подмена сертификатов **не реализуются** (см. `docs/02_legal_flags.md`). Сбор идёт из штатных метаданных ОС, локальных файлов клиента, прозрачного управляемого расширения браузера и серверных интеграций.

## Каналы и события

Новые категории: `network` (Сеть), `mail` (Почта), `messenger` (Мессенджеры). Включение — отдельными категориями политики; по умолчанию в существующих политиках они не включены.

| Источник | Категория | Действие | Что содержит контекст |
| --- | --- | --- | --- |
| `windows-network` | `network` | `connection-opened` | `protocol` (`tcp`), `application`, `processId`, `remoteAddress`, `remotePort`, `localPort`, `networkService` (`http`, `https`, `smtp`, `imap`, `pop3`, `ftp`, `dns`, `proxy`, `vpn`, `p2p`, `other`) |
| `windows-network` | `network` | `dns-query` | `domain` (имя запроса в нижнем регистре), `queryType` (`A`, `AAAA`, `CNAME`, `MX`, `NS`, `PTR`, `SRV`, `TXT`, `HTTPS`, `SVCB`, `SOA`, `CAA`, `NAPTR`, `DS`, `TLSA`, `ANY`, `OTHER`) |
| `windows-mail` | `mail` | `mail-message` | `application`, `direction` (`incoming`/`outgoing`/`draft`), `protocol` (`local-store`/`imap`/`pop3`/`smtp`/`mapi`/`exchange`/`web`), `sender`, `recipients`, `subject`, `messageText` (до 4096 символов), `attachmentCount`, `attachmentNames` |
| `managed-browser` | `browser` | `page-opened`, `request-completed` | существующие поля: `pageUrl`, `requestUrl`, `requestStatus`, `requestType`, `requestMethod`, `requestError` |
| `managed-browser` | `browser` | `file-downloaded` | `requestUrl`, `fileName`, `fileSize`, `mediaType` |
| `managed-browser` | `browser` | `file-uploaded` | `pageUrl`, `fileName`, `fileSize`, `mediaType` (только выбранный файл, без содержимого) |
| `managed-browser` | `browser` | `form-submitted` | `pageUrl`, `formAction`, `formMethod` (`GET`/`POST`), `formFieldCount`, `formFields` (типы полей, без значений и паролей) |
| `managed-browser` | `messenger` | `messenger-message` | `pageUrl`, `service` (узел из `webCommunicationHosts`), `direction`, `messageText` (до 4096), `recipients`, `attachmentCount`, `attachmentNames` |

Атрибуция:

- `windows-network`, `windows-mail` — SID и номер интерактивного сеанса профиля агента; DNS-события дополнительно фильтруются по SID из Security-контекста события 3008;
- `managed-browser` — учётная запись и сеанс на клиенте не принимаются; компьютер и назначенная учётная запись берутся из серверной привязки браузера (`browser_bindings`), как и для существующих браузерных событий.

## Политики и ограничения

Миграция `server/Sql/040.sql` добавляет в `policies`:

- `network_excluded_applications text[]` — процессы, соединения которых не собираются (до 100 имён EXE, нижний регистр);
- `network_excluded_domains text[]` — домены и суффиксы, DNS-запросы к которым не собираются (нормализуются, `*.` приводится к суффиксу);
- `network_max_events_per_minute integer` — 30–600, по умолчанию 300; лишние сетевые события отбрасываются, статус источника показывает `network-throttled`;
- `web_communication_hosts text[]` — до 100 узлов (домен или суффикс), на которых расширение браузера извлекает исходящие сообщения веб-мессенджеров. Пустой список отключает извлечение контента мессенджеров; метаданные страниц/запросов/форм/загрузок при этом работают по категории `browser`.

Поля входят в версии и откат политики, `/api/v1/device/policy`, шаблоны (`dlp-standard` включает `network`, `mail`, `messenger` и значения по умолчанию; `basic-audit` и `ai-control` — без новых категорий) и редактор политики в дополнительных параметрах. Сервер дополнительно применяет исключения приложений/доменов и список `webCommunicationHosts` при валидации событий, поэтому недоверенный клиент не может обойти политику.

Валидация событий строгая: проверяются IP/порты, имена процессов, классификация служб, домены и типы DNS, допустимые направления/протоколы почты, длины и отсутствие управляющих символов, URL http/https, имена файлов без путей, MIME-типы, метод и число полей формы, наличие узла в `webCommunicationHosts`, согласованность `attachmentCount`/`attachmentNames`. Неизвестные поля отбрасываются; неверные события отклоняются как `discarded`.

Шаблоны правил: `mail-with-attachment` (письмо с вложением), `messenger-keyword` (словарь в тексте исходящего сообщения), `network-vpn` (`networkService` равно или соответствует `vpn`/`p2p`). Правила по `messageText`, `subject`, `domain`, `remoteAddress`, `networkService`, `fileName`, `attachmentNames` доступны через конструктор правил.

Покрытие источников: в карточке устройства и `/events/coverage/{id}` добавлены каналы `network` (статус из `sourceStatus.network`) и `mail` (`sourceStatus.mail`); браузерный источник учитывает категории `browser` и `messenger`. Отчёт по делу содержит раздел **Сеть, почта и веб-коммуникации** и поля новых источников.

## Клиент Windows

- **`NetworkMonitor`** (`client/NetworkMonitor.cs`) — опрос `GetExtendedTcpTable` (`TCP_TABLE_OWNER_PID_ALL`, IPv4/IPv6) на каждом тике таймера выборки 2 с (порог 1,5 с) для установленных TCP-соединений процессов текущего интерактивного сеанса; сам агент и процессы других сеансов пропускаются. Классификация службы — по порту и имени P2P-клиента (`NetworkClassifier`). DNS-запросы читаются из журнала `Microsoft-Windows-DNS-Client/Operational` (событие 3008) с закладкой в DPAPI-состоянии `dns.cursor`; события другого SID игнорируются. Если операционный канал DNS выключен, соединения продолжают собираться; для DNS администратор включает канал `wevtutil sl Microsoft-Windows-DNS-Client/Operational /e:true`. При превышении лимита событий за минуту события отбрасываются до следующего окна.
- **`MailMonitor`** (`client/MailMonitor.cs`) — читает новые письма из mbox-файлов профиля Thunderbird (`%APPDATA%\Thunderbird\Profiles\*\Mail|ImapMail|Pop3Mail`, также `Mail`/`ImapMail` в корне). При первом включении существующие файлы запоминаются по текущему размеру и не выгружаются; новые и дописанные сообщения разбираются с сохранением смещений в DPAPI-состоянии `mail.cursor`. Извлекаются заголовки `From`/`To`/`Cc`/`Subject`, текст (MIME multipart, base64/quoted-printable, HTML очищается до текста, до 4000 символов), число и имена вложений; содержимое вложений не копируется. Направление и протокол определяются по папке (`Inbox`/`Sent`/`Drafts`, `ImapMail`/`Pop3Mail`).
- **Управляемое расширение Chromium** (`client/browser/`, версия 0.5.0) — добавлены разрешение `downloads`, content script `content.js` и обработка сообщений в service worker:
  - `file-downloaded` по завершении загрузки (`chrome.downloads`, URL, имя, размер, MIME);
  - `file-uploaded` при выборе файла в `input[type=file]` (имя, размер, MIME; содержимое не читается);
  - `form-submitted` при `submit` (адрес/метод, число и типы полей; значения и пароли не читаются);
  - `messenger-message` при нажатии Enter в поле ввода/`contenteditable` на узле из `webCommunicationHosts` (текст исходящего сообщения и имена выбранных файлов); на других узлах контент не передаётся.
  Расширение не передаёт учётную запись/сеанс и сохраняет привязку к серверной регистрации браузера.

## Ограничения

- Содержимое TLS/HTTPS не расшифровывается: сетевой канал даёт метаданные TCP-соединений и DNS, а содержимое веб-трафика — только из прозрачного расширения браузера (URL, запросы, загрузки, формы, явно разрешённые веб-мессенджеры) и серверных интеграций.
- TCP-соединения опрашиваются раз в 2 секунды: очень короткие соединения могут не попасть в выборку. В 0.21.0 из-за ошибки смещения строк таблицы `GetExtendedTcpTable` события `connection-opened` не создавались; в 0.21.1 чтение строк исправлено и порог опроса снижен до 1,5 с, чтобы таймер выборки 2 с не пропускал каждый второй тик. UDP-потоки, кроме DNS из журнала, не собираются; WLAN, P2P- и VPN-трафик представлены только классификацией сетевых соединений без анализа содержимого. Процесс DNS-запроса в событии 3008 не передаётся (атрибуция по SID из Security-контекста).
- Почтовый клиентский сбор покрывает Thunderbird (mbox); Outlook/MAPI, The Bat, Р7-Органайзер и веб-почта не имеют локального mbox-сборщика. Для Exchange/Postfix используются существующие серверные интеграции; веб-почта даёт метаданные браузера и форм. Вложения писем не копируются, сохраняются только имена/количество.
- Извлечение сообщений веб-мессенджеров эвристическое: исходящее сообщение фиксируется по Enter в поле ввода и (с 0.34.0, расширение Chromium 0.5.1) по нажатию кнопки отправки рядом с полем на разрешённом узле; повтор одинакового текста в пределах 1,5 с подавляется. Нестандартные виджеты без DOM-связи поля и кнопки, входящие сообщения, звонки, десктопные клиенты Telegram/WhatsApp/Teams/Bitrix24 и локальные мессенджеры не перехватываются. Для получения содержимого из корпоративных серверов используйте API-коннекторы.
- Значения полей веб-форм и пароли не собираются; `form-submitted` содержит только типы и число полей. Имена файлов и вложений могут содержать персональные данные и регулируются общей политикой хранения.
- Сетевые соединения и DNS требуют включённых категорий и (для DNS) операционного журнала; при остановленной/отозванной политике сбор останавливается, ожидающие события в очереди отправляются по общим правилам офлайн-очереди клиента (до 5 000 событий, DPAPI).

## Проверки

- Unit: `client/tests` — десериализация новых полей политики и значения по умолчанию, ограничения исключений и лимита, классификация служб и типов DNS, разбор mbox/MIME (UTF-8 тема, quoted-printable тело, HTML, вложение, черновик).
- Расширение: `node client/browser/test.mjs` — страницы/запросы, загрузка, форма, выбор файла, веб-мессенджер, отбрасывание чужого узла, конфигурация `dlp-web`/`dlp-config`, ограничение очереди.
- Сервер: `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (образ с миграцией `040.sql`) — валидация/нормализация политики, шаблоны политики и правил, строгий контракт network/DNS/mail/browser-событий (принятые и отклонённые), метки, инциденты по новым правилам, покрытие и статусы `network`/`mail`, отчёт по делу с разделом сети/почты, привязка браузера для сообщений мессенджеров.
- UI Playwright: поля новых политик, шаблон, отправка формы, отображение событий и ширина 390/1024/1440.
- Живая проверка W002: сетевой запрос, DNS-запрос, письмо Thunderbird, исходящее сообщение веб-мессенджера на тестовом узле, скачивание файла через браузер — события видны в хронологии, контент и метаданные извлечены, атрибуция корректна. Результаты и ограничения — ниже.

## Живая проверка W002 (0.21.0 и 0.21.1)

### Стенд и политика

- Сервер dlp1 (0.21.0/0.21.1, schema 40); рабочая станция W002 (`192.168.1.144`) с агентом 0.21.0, затем 0.21.1; интерактивный профиль `W002\user1` (сеанс 34), SID `S-1-5-21-3093162260-4220840065-2587181259-1001`. Включён операционный журнал `Microsoft-Windows-DNS-Client/Operational`.
- Временная политика версии 33 (после проверки её исходное содержимое версии 32 опубликовано заново как версия 34): категории `network`, `mail`, `messenger`, `browser`; `networkExcludedApplications=[]`, `networkExcludedDomains=[]`, `networkMaxEventsPerMinute=300`, `webCommunicationHosts=["192.168.1.131"]`.
- Тестовый HTTP-сервер на `http://192.168.1.131:8080`: страница с формой, полем сообщения и ссылкой загрузки (`browser-test.html`), `/download/network-test.txt`, `/submitted`, `/slow` (4 с) и `/slowlong` (10 с).
- Синтетический профиль Thunderbird `Profiles\stand.default` с mbox `ImapMail\stand.test\INBOX`; управляемое расширение Chromium 0.5.0 загружено в Chrome for Testing 136 (`--headless=new --no-sandbox --load-extension=C:\Temp\dlp-ext`). Браузерный источник `694b4c85-c788-47fb-89c1-0f31c2335c32` привязан к W002 и `W002\user1`, managed storage задан реестровой политикой `3rdparty\extensions\<id>\policy` (`serverUrl`, `deviceToken`). Политика сработала после записи ключа `Google\Chrome for Testing` вместе с совместимыми ключами `Google\Chrome` и `Chromium`; отдельный вендорный ключ не изолировался.

### Результаты 0.21.0 и исправление 0.21.1

- **DNS**: запрос `example.org` (AAAA) зафиксирован как `windows-network`/`dns-query` с доменом и типом, атрибуция `W002\user1`, сеанс 34 (время события 2026-12-18T20:40:43.246879Z). Повторные и фоновые DNS-запросы ОС (`dlp.00-0.ru`, `backend-gcp-us.activtrak.net`, `tile-service.weather.microsoft.com`, `self.events.data.microsoft.com`) также приняты.
- **Почта**: новое письмо в mbox Thunderbird породило `windows-mail`/`mail-message` (`W002\user1`, сеанс 34): `application: thunderbird.exe`, `direction: incoming`, `protocol: imap`, отправитель `Sender <sender@example.test>`, получатель `user1@example.test`, извлечены тема и текст. Письмо было синтетическим; в 0.21.1 проверка повторена на письме с чистым ASCII-заголовком и base64-текстом (см. ниже). Вложения не прикладывались, их содержимое не копируется.
- **Веб и мессенджер**: браузерный источник отправил heartbeat (`lastSeen` обновлён, `sourceStatus: {browser: "ready"}`, ошибка и очередь пусты) и события `managed-browser`:
  - `messenger-message` (20:47:13.16Z): `service: 192.168.1.131`, `direction: outgoing`, текст «Синтетическое сообщение 0.21.0»;
  - `file-downloaded` (20:47:18.353Z): `network-test.txt`, `fileSize: 34`, `mediaType: text/plain`;
  - `form-submitted` (20:47:23.163Z): `pageUrl: /browser-test.html`, `formAction: /submitted`, `formMethod: POST`, `formFieldCount: 3`, `formFields: email,password,textarea` — переданы только типы, значения и пароль не собирались;
  - `request-completed` (POST `/submitted`, 200) и `page-opened` (`/submitted`).
- **Дефект 0.21.0 и исправление 0.21.1**: в живой проверке 0.21.0 события DNS, почты и браузера доставлялись, но `connection-opened` отсутствовали. Диагностика на W002 показала, что `NetworkMonitor.ReadTcpRows` начинал строки таблицы `GetExtendedTcpTable` со смещения `(index + 1) * rowSize` (24/56 байт) вместо `sizeof(int) + index * rowSize` (4 байта заголовка счётчика), поэтому состояние соединения не совпадало с `Established`. Дополнительно порог опроса 2000 мс при таймере выборки 2000 мс пропускал каждый второй тик (фактически опрос раз в 4 с); в 0.21.1 порог снижен до 1500 мс. После установки исправления на W002 (проверочная сборка 0.21.1) события `connection-opened` появились: 21:04:16.579721Z `curl.exe` (PID 19504) → `192.168.1.131:8080`, `networkService: http`, локальный порт 49890; также `powershell.exe` → `192.168.1.131:8080` и `scthost.exe` → `34.49.115.129:443` (`https`) с атрибуцией `W002\user1`, сеанс 34.

### Проверка выпуска 0.21.1

- Выпуск `v0.21.1` (run `50388519994`, `test-authenticode`) опубликован 18.12.2026 21:15:11Z: https://github.com/calleograph/DLPsimple/releases/tag/v0.21.1, коммит `93aa827d1cd8ca23e66370e6b46f28c84ce1d4d4`; CI выпуска (Linux/HTTPS/backup restore, Windows/DPAPI/EXE/MSI, security, Authenticode) пройден. Сервер dlp1 обновлён операцией `2b903f0f-e1be-400c-a03c-6cc260c8200d` (21:24:22Z, backup `dlpsimple-2b903f0f-e1be-400c-a03c-6cc260c8200d.gpg`), `/api/v1/overview`: `version: "0.21.1"`, `commit: "93aa827d1cd8ca23e66370e6b46f28c84ce1d4d4"`, `/healthz`: `{"status":"ok"}`; пакет клиента импортирован операцией `81654aa0-4b7a-4590-9b56-0485e9f9c312` (21:25:52Z), `server-release.json`: schema 40.
- W002 обновлён через `DLPsimple Auto Update`: после восстановления подписанной установки 0.21.0 (тихая установка EXE, exit 0, служба Running) задача выполнила `installing 0.21.1 from 0.21.0` (21:29:12Z) → `task-registered` (21:29:26Z) → `updated 0.21.0 -> 0.21.1` (21:29:28Z) за 19,2 с, без `failed`; `ProductVersion 0.21.1+93aa827d1cd8ca23e66370e6b46f28c84ce1d4d4`, `FileVersion 0.21.1.0`, подпись тестового сертификата (отпечаток `9844873DB71FDB205C867FAD7DC5A74D8F0A189D`), служба `DLPsimpleDeviceControl` Running, агенты в сеансах 0 и 34 (`W002\user1`), SCM 7031 = 0.
- **TCP на 0.21.1**: событие `windows-network`/`connection-opened` создано агентом 0.21.1 в 21:29:51.093777Z (получено сервером 21:29:58.946771Z): `application: curl.exe`, `processId: 18628`, `remoteAddress: 192.168.1.131`, `remotePort: 8080`, `localPort: 51804`, `networkService: http`; атрибуция `W002\user1`, сеанс 34. В том же пакете приняты `scthost.exe` → `34.49.115.129:443` (`https`) и `dns-query` `backend-gcp-us.activtrak.net` (AAAA).
- **Почта на 0.21.1**: синтетическое письмо с ASCII-заголовком и base64-текстом (`From: Sender <sender@example.test>`, `To: user1@example.test`, `Subject: Synthetic mail 0.21.1`) зафиксировано как `windows-mail`/`mail-message` в 21:30:55.122323Z (получено 21:30:58.38097Z): `application: thunderbird.exe`, `direction: incoming`, `protocol: imap`, `sender: Sender <sender@example.test>`, `recipients: user1@example.test`, `subject: Synthetic mail 0.21.1`, `messageText: Synthetic mail body 0.21.1` (base64 декодирован), `W002\user1`, сеанс 34.
- **Веб и мессенджер на 0.21.1**: браузерный источник (managed storage, привязка к W002 и `W002\user1`) обновил `lastSeen` (21:33:33.34676Z), `sourceStatus: {browser: "ready"}`, очередь 0, и создал события по странице `browser-test-0211.html`: `messenger-message` (21:31:39.23Z, `service: 192.168.1.131`, текст «Синтетическое сообщение 0.21.1»), `file-downloaded` (21:31:44.37Z, `network-test (3).txt`, `fileSize: 34`, `mediaType: text/plain`), `form-submitted` (21:31:49.22Z, `formAction: /submitted`, `formMethod: POST`, `formFieldCount: 3`, `formFields: email,password,textarea` — без значений и пароля), `request-completed` (POST `/submitted`, 200) и `page-opened` (`/submitted`).

### Очистка стенда

- Сервер: тестовая политика возвращена к исходному содержимому версией 34 (категории `network`, `mail`, `messenger` отсутствуют, `webCommunicationHosts=[]`, исключения пусты), привязка браузера снята, тестовый браузерный источник `W002 Chrome 0.21 live` отозван (`revoked: true`; API не удаляет записи источников, только отзывает). W002 получил политику 34: `version: "0.21.1"`, `policyVersion: 34`, `status: "online"`, `queueDepth: 0`, `error: ""`, `sourceStatus`: `network: disabled`, `mail: disabled`, `session/screen/keyboard: ready`, `usb-control: monitor`.
- W002: остановлены процессы Chrome, удалены тестовые ключи managed storage реестра (`3rdparty\extensions\eajicacfhekdaaolfjgkgmaekdkjlpgf\policy` для `Google\Chrome`, `Google\Chrome for Testing`, `Google\Chromium`, `Chromium`), синтетический профиль Thunderbird (создан тестом, `C:\Users\user1\AppData\Roaming\Thunderbird`), отладочный журнал `netmon-debug.log`, временные файлы `C:\Temp` (Chrome for Testing, профили, расширение `dlp-ext`, архив проверочной сборки, резервная копия, скрипты `user1-*`, `launch-user1.ps1`, `run-user1-script.ps1`, установщик 0.21.0), задача `DLPsimpleUserTask`. Служба `DLPsimpleDeviceControl` Running, агент 0.21.1 работает в сеансе 34 (`W002\user1`).
- Linux-хост: тестовый HTTP-сервер на `192.168.1.131:8080` остановлен, порт свободен. dlp1 остаётся на 0.21.1 (свободно ~19 ГиБ).
