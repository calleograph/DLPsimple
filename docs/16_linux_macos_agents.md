# Linux- и macOS-агенты

Раздел описывает кроссплатформенный Unix-агент DLPsimple: сбор на Linux и macOS, установку, команды управления, резервные серверы и контракт событий. Источник идей — `recon/stofcop/03_agents_linux_mac.md` (Linux: preloader, WM_CLASS, TTY, лог-файлы, установка; macOS: функции, установка, команды, резервный сервер) и `12_summary_for_builder.md`. Реализация и тексты собственные; исходники, бинарники и CLI вендора не используются.

## Состав

- `agent/unix/dlpsimple_agent.py` — общий агент для Linux/macOS на стандартной библиотеке Python 3 (без внешних зависимостей): регистрация, получение политики, heartbeat, очередь событий, резервные серверы, сборщики.
- `agent/linux/preload.c` — прозрачный `LD_PRELOAD`-preloader: перехватывает `open/openat/creat/unlink/rename` и пишет JSON-строки в `/var/run/dlpsimple/preload.log`; не перехватывает ввод паролей, не скрывается и не обходит ОС.
- `agent/linux/agent-install.sh` — установка Linux-агента: Python-агент, сборка preloader, `/etc/ld.so.preload`, systemd-юнит `dlpsimple-agent.service`, обёртка `/usr/local/bin/dlpsimple-agent`.
- `agent/macos/agent-macos.sh` — установка/управление macOS-агентом: `/Library/Application Support/DLPsimple`, LaunchDaemon `com.dlpsimple.agent`, обёртка `/usr/local/bin/dlpsimple-agent`, команды `start/stop/restart/status/logs/backup-server/server/version/uninstall`.
- `agent/unix/tests/test_agent.py` — unit-тесты (стандартный `unittest`): политика, области и исключения, клиент с резервным сервером, очередь/шифрование файла прав, tail-файлы, сборщики file/logfile/tty/window/clipboard/session.

## Контракт сервера

- Миграция `043.sql` расширяет `devices.source_kind` значениями `linux` и `macos` и добавляет поля политики `unixPaths` (области `id|/абсолютный/путь`), `unixLogPaths` (абсолютные пути лог-файлов) и `unixExcludedApplications` (имена процессов/WM_CLASS).
- `POST /api/v1/enroll` принимает необязательное поле `platform` (`windows` по умолчанию, `linux`, `macos`); устройство получает соответствующий `source_kind`. Политика для Unix-устройств выбирается по группе/общей политике, как для Windows.
- Валидация `UnixAgent.Validate`: для `linux`/`macos` принимаются источники `linux-*`/`macos-*` и только соответствующие действия:
  - файлы: `file-opened`, `file-created`, `file-written`, `file-changed`, `file-deleted`, `file-renamed` (`linux-preload`, `linux-file`, `macos-file`) с `scopeId`, `relativePath` (относительный безопасный путь без `..`), опциональными `previousPath`, `application`, `policyVersion`, `fileSize`; `scopeId` должен присутствовать в `unixPaths` политики;
  - лог-файлы: `log-changed` (`linux-logfile`, `macos-logfile`) с `logPath` из `unixLogPaths` и опциональной строкой `logLine` (до 240 символов, без управляющих);
  - окна: `foreground-observed`/`foreground-entered` (`linux-window`, `macos-window`, категория `application`) с `application` и `wmClass`, с учётом `applications` и `unixExcludedApplications`;
  - терминал: `command-observed` (`linux-tty`, `macos-tty`, категория `process`) с `application`, `tty` и `commandText` до 4096 символов;
  - буфер: `text-copied` (`linux-clipboard`, `macos-clipboard`, категория `clipboard`) с `application` и `clipboardText` до 4096 символов;
  - сеансы: `session-started`/`session-ended` (`linux-session`, `macos-session`, категория `session`).
- Серверные метки действий, отчёты (раздел «Рабочие станции Linux и macOS» и реквизиты контекста), покрытие источников (`linux-window`, `linux-preload`, `linux-file`, `linux-logfile`, `linux-tty`, `linux-clipboard`, `linux-session`, аналогично для macOS) и фильтр хронологии по устройству поддерживают Linux/macOS. Устройства отображаются в общем списке рабочих станций и карточке устройства (`sourceKind` = `linux`/`macos`).
- Ограничение: проверка событий Unix-агента выполняется по контракту `UnixAgent`; правила, инциденты, дела, отчёты и права используют общие механизмы сервера.

## Сбор на Linux

1. **Preloader (`linux-preload`)**: при установке собирается `libdlp_preload.so` и добавляется в `/etc/ld.so.preload` (если не указан `--no-preload`). Перехватываются открытие/создание/запись/удаление/переименование файлов; события пишутся в `/var/run/dlpsimple/preload.log` и фильтруются агентом по `unixPaths`. Для тестового стенда можно задать `DLPSIMPLE_PRELOAD_FILTER=/etc/dlpsimple/preload-paths` (список корней по одному в строке) и `DLPSIMPLE_PRELOAD_LOG`. Если preloader не собран/не установлен, агент использует файловый монитор `PathPollCollector` (`linux-file`).
2. **WM_CLASS и активное окно (`linux-window`)**: агент опрашивает X11 через `xprop -root _NET_ACTIVE_WINDOW` и `xprop -id <id> WM_CLASS`; при смене активного окна отправляется `foreground-observed` с `application` (нормализованный class) и `wmClass`. Без X11/`xprop` статус `window-unavailable`. Системная systemd-служба не наследует `DISPLAY`/`XAUTHORITY` пользовательского сеанса: для сбора окон и буфера задайте drop-in `Environment=DISPLAY=:0` (и `XAUTHORITY=/home/<user>/.Xauthority`), иначе статусы `window-unavailable`/`clipboard-unavailable`.
3. **TTY/команды (`linux-tty`)**: агент следит за файлами истории shell (`~/.bash_history`, `~/.zsh_history`, fish, а также `/root` и `/home/*`), отправляет новые команды как `command-observed` (`application` = bash/zsh/fish, `tty=history`, `commandText`). Это не перехват PTY/SSH в реальном времени; ограничение описано ниже.
4. **Лог-файлы (`linux-logfile`)**: пути из `unixLogPaths` отслеживаются по новым строкам (`TailFile`), каждая строка — `log-changed` с `logPath` и `logLine` (до 240 символов). Ротация/усечение обрабатываются сбросом смещения.
5. **Буфер обмена (`linux-clipboard`)**: при наличии `xclip` и X11-дисплея читается текстовый буфер (до 4096 символов) и отправляется `text-copied` при изменении. Без `xclip`/DISPLAY статус `clipboard-unavailable`; для systemd-службы нужен drop-in с `DISPLAY`/`XAUTHORITY` (см. выше).
6. **Сеансы (`linux-session`)**: при старте и изменении списка `who` отправляются `session-started`/`session-ended` по именам пользователей.
7. **Установка**: `sudo bash agent/linux/agent-install.sh https://<server> <enrollment-token> [--ca ca.pem] [--state-dir /var/lib/dlpsimple] [--interval 3] [--no-preload]`. Скрипт создаёт конфиг `/etc/dlpsimple/agent.json` с правами 0600, systemd-юнит и запускает агента. Журнал `/var/lib/dlpsimple/agent.log`; команда `dlpsimple-agent logs 50` или `journalctl -u dlpsimple-agent`.

## Сбор на macOS

- Агент использует те же сборщики: файловый монитор `PathPollCollector` (`macos-file`), `LogFileCollector` (`macos-logfile`), `TtyHistoryCollector` по `~/.zsh_history`/`~/.bash_history`/fish (`macos-tty`), `WindowCollector` через `osascript`/System Events (`macos-window`: имя и bundle id фронтового приложения, требуются разрешения Accessibility), `ClipboardCollector` через `pbpaste` (`macos-clipboard`), `SessionCollector` через `who` (`macos-session`). Preloader и сбор скриншотов/клавиатуры на macOS в этот контур не входят.
- Установка: `sudo bash agent/macos/agent-macos.sh install https://<server> <token> [--ca ca.pem]`; создаются `/Library/Application Support/DLPsimple/agent.json` (0600), LaunchDaemon `com.dlpsimple.agent`, обёртка `/usr/local/bin/dlpsimple-agent`. Команды: `start|stop|restart|status|logs [n]|backup-server add|remove|list [URL]|server set URL|version|uninstall`. После изменения сервера/резервного списка LaunchDaemon перезапускается.
- Резервные серверы: список `backupServers` в конфиге; `backup-server add <URL>`, `backup-server remove <URL>`, `backup-server list`. `HttpClient` перебирает основной и резервные адреса при сетевых ошибках/5xx и фиксирует активный origin; ответы 401/403 не переключают сервер (ошибка регистрации).
- Требования macOS: Python 3, для окон — разрешение Accessibility для `osascript`/System Events (либо запуск без оконных событий), для TTY — доступ к файлам истории пользователей, для логов/путей — права чтения выбранных файлов. Пользователю ОС может требоваться выдать разрешение на автоматизацию; агент не скрывается и не обходит TCC.

## Проверки

- `python3 -m unittest discover -s agent/unix/tests` — 16 unit-тестов: области/исключения, резервный сервер/failover, 401 без failover, очередь и права 0600, tail/ротация, file/log/preload/tty/window-парсеры (Linux и macOS на синтетических ответах), сессии, батчи и heartbeat failover.
- `tests/server-smoke.py` на чистом HTTPS/PostgreSQL 17 (миграция `043.sql`): валидация полей `unixPaths`/`unixLogPaths`/`unixExcludedApplications`, регистрация `platform=linux|macos`, отказы некорректных источников/путей/исключений, приём событий обоих агентов, метки/контекст, покрытие `linux-*`/`macos-*`, видимость устройств в `/fleet/devices` и `/fleet/devices/{id}`.
- Живая проверка Linux-агента в контейнере рядом с dlp1: регистрация как устройство, получение политики, preloader-события файлов, WM_CLASS (Xvfb/openbox/xterm), TTY-команда, лог-файл, буфер/сеанс при наличии окружения, heartbeat и отображение событий в API/консоли. Результаты фиксируются в отчёте выпуска.
- macOS: код и unit-тесты выполнены; живой macOS-хост на стенде отсутствует. Для живой проверки нужен macOS с Python 3, Accessibility/System Events и файлами истории; запуск скрипта `agent-macos.sh`, проверка регистрации, `osascript`-окна, `pbpaste`, `zsh_history`, лог-файлов, `backup-server add` и переключения при недоступности основного сервера.

## Ограничения

- Linux-агент не является драйвером ядра: preloader видит библиотечные вызовы динамически слинкованных процессов (статические бинарники, прямой syscall, setuid и некоторые sandbox-процессы не перехватываются); без `/etc/ld.so.preload` используется периодический скан путей с задержкой. `/etc/ld.so.preload` действует на все динамические процессы системы — для продуктивного развёртывания требуется проверка совместимости с EDR/AV и приложениями.
- WM_CLASS требует X11 (`xprop`) и работающего оконного менеджера с `_NET_ACTIVE_WINDOW`; Wayland/чистый Xvfb без WM не дают активного окна. Заголовки окон не собираются, только приложение и WM_CLASS.
- TTY реализован по файлам истории shell, а не через перехват PTY/SSH; команды появляются после записи истории, история может быть отключена пользователем/настройками оболочки.
- macOS-агент не проверялся на реальном хосте; `osascript`, `pbpaste` и история zsh зависят от TCC-разрешений и версии ОС. Скриншоты/клавиатура/сеть/почта/мессенджеры в Unix-агенте не реализованы; для этих каналов используются серверные интеграции или Windows-агент.
- Локальная очередь Unix-агента хранится в JSONL-файле с правами 0600 в каталоге состояния (без DPAPI/Keychain-шифрования); при продуктивном развёртывании рекомендуется шифрование диска/каталога состояния. Лимит очереди — 5000 событий.
- Резервный сервер переключается только при сетевых ошибках/5xx; при 401/403 агент сообщает об отказе регистрации и не пытается обойти его другим сервером.
