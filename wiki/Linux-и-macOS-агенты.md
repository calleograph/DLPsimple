# Linux- и macOS-агенты

Агент для Linux и macOS собирает файловые операции, изменения лог-файлов, активные окна, команды оболочки, буфер обмена и сеансы по политике группы. Агент прозрачный: не скрывается, не перехватывает пароли и не обходит ограничения ОС. Документация относится к [выпуску v0.41.0](https://github.com/calleograph/DLPsimple/releases/tag/v0.41.0). [Политики и сбор данных](Политики-и-сбор-данных) · [Границы проверки](Границы-проверки)

![Карточка станции Linux 0.39.0 в веб-консоли: показатели и телеметрия по Unix-категориям](images/linux-agent-workstation.png)

*Карточка Linux-станции `LNX-SRV-01` (Ubuntu 24.04 LTS, группа «Серверы Linux», статус «На связи»): клиент версии **0.39.0**, политика **v6**, очередь 0, активная учётная запись `sysop`, адрес из диапазона документации `198.51.100.101`. В панели **Телеметрия** — представление **Карточки**, чипы категорий «Буфер обмена», «Приложения», «Сеансы», «Файлы и передача», «Процессы» и карточки событий «Начало сеанса», «Скопирован текст в буфер обмена», «Активное окно: xterm», «Команда в терминале» и «Изменён лог-файл» со строкой журнала nginx. Снимок снят на синтетических данных под учётной записью владельца.*

## Состав поставки

| Файл | Назначение |
| --- | --- |
| `agent/unix/dlpsimple_agent.py` | Общий агент Linux/macOS на Python 3 (стандартная библиотека): регистрация, политика, heartbeat, очередь JSONL (0600), резервные серверы |
| `agent/linux/preload.c` | Прозрачный `LD_PRELOAD`-preloader: перехват `open/openat/creat/unlink/rename` и запись JSON-строк в `/var/run/dlpsimple/preload.log` |
| `agent/linux/agent-install.sh` | Установка Linux-агента из пакета или репозитория: preloader, `/etc/ld.so.preload`, конфиг `/etc/dlpsimple/agent.json` (0600), ключ подписи, systemd-юниты агента и автообновления, `/usr/local/bin/dlpsimple-agent` |
| `agent/linux/dlpsimple_update.py` | Root-обновлятор: план `/device/update`, SHA-256, подпись OpenSSL, безопасная распаковка tar, атомарная замена с откатом, журнал |
| `DLPsimple-Agent-linux-x64.tar.gz` (`+ .sig`) | Релизный пакет: `VERSION`, агент, обновлятор, `preload.c`, установщик и unit-файлы `systemd/` |
| `agent/macos/agent-macos.sh` | Установка и управление macOS-агентом: `/Library/Application Support/DLPsimple`, LaunchDaemon `com.dlpsimple.agent`, команды `start`, `stop`, `restart`, `status`, `logs`, `backup-server`, `server`, `version`, `uninstall` |

## Установка

Linux:

Скачайте `DLPsimple-Agent-linux-x64.tar.gz` в разделе **Пакеты Windows** на панели **Агент Linux** (файл показан с именем `DLPsimple-Agent-v0.39.0-linux-x64.tar.gz`, кнопка **Скачать tar.gz**) (или из релиза вместе с публичным ключом подписи), распакуйте и установите:

```bash
tar -xzf DLPsimple-Agent-linux-x64.tar.gz
sudo bash dlpsimple-agent/agent-install.sh https://dlp.example.org <ключ-регистрации> \
  --ca ca.pem --release-key release-public.pem --state-dir /var/lib/dlpsimple
```

Ключ регистрации выпускается в консоли в **Устройства → Регистрация устройства**; группы Linux и macOS используют общую или групповую политику. Пакет сохраняет конфиг и данные при переустановке, ставит `dlpsimple-agent.service` и при наличии `--release-key` — `dlpsimple-agent-update.service` с таймером каждые 15 минут. Обновление проверяет план `/device/update` для Linux, SHA-256, подпись `/etc/dlpsimple/release-public.pem`, безопасно распаковывает tar и заменяет `/opt/dlpsimple` и unit-файлы с откатом при сбое, не меняя `agent.json`, CA, очередь и `credentials.json`; журнал — `/var/lib/dlpsimple/agent-update.log`, ручной запуск — `sudo dlpsimple-agent update`. Legacy-агентам 0.26.0 нужна однократная ручная установка пакета (сервер отвечает им `426` на сбор до обновления). После установки `dlpsimple-agent status` показывает версию, устройство, политику, очередь и статусы источников, `dlpsimple-agent logs 50` — журнал агента.

macOS:

```bash
sudo bash agent/macos/agent-macos.sh install https://dlp.example.org <ключ-регистрации> --ca ca.pem
```

Для работы окон и буфера обмена macOS требуются разрешения Accessibility/System Events и доступ к выбранным файлам/истории shell. Агент не обходит TCC.

## Что собирается

| Источник | Категория | Событие и данные |
| --- | --- | --- |
| `linux-preload` / `linux-file` / `macos-file` | `file` | `file-opened`, `file-created`, `file-written`, `file-changed`, `file-deleted`, `file-renamed`; область из `unixPaths` (`id\|/путь`), относительный путь, предыдущий путь, приложение |
| `linux-logfile` / `macos-logfile` | `file` | `log-changed`: новые строки (до 240 символов) только из файлов `unixLogPaths` |
| `linux-window` / `macos-window` | `application` | `foreground-observed`: приложение и `WM_CLASS` (Linux, X11 `xprop`) или bundle id/имя (macOS `osascript`), с учётом `applications` и `unixExcludedApplications` |
| `linux-tty` / `macos-tty` | `process` | `command-observed`: новые команды из файлов истории `bash`/`zsh`/`fish` |
| `linux-clipboard` / `macos-clipboard` | `clipboard` | `text-copied`: текст до 4096 символов (`xclip` / `pbpaste`) |
| `linux-session` / `macos-session` | `session` | `session-started` / `session-ended` по `who` и активному пользователю |

Для Linux preloader видит динамически слинкованные процессы; если preloader не установлен (`--no-preload`), используется периодический скан путей (`linux-file`). Окна и буфер требуют X11 (`DISPLAY`/`XAUTHORITY`); для systemd-службы задайте drop-in с переменными окружения:

```ini
[Service]
Environment=DISPLAY=:0
Environment=XAUTHORITY=/home/user/.Xauthority
```

Без X11 статусы источников показывают `window-unavailable` / `clipboard-unavailable`. На macOS аналогичную роль играют разрешения TCC.

## Политика и сервер

- Категории: `file`, `application`, `process`, `clipboard`, `session`; поля политики: `unixPaths` (до 32 областей `id|/абсолютный/путь`), `unixLogPaths` (до 32 абсолютных файлов), `unixExcludedApplications` (до 100 имён/WM_CLASS).
- Сервер проверяет события (`UnixAgent.Validate`): область должна быть в `unixPaths`, путь — относительным и безопасным, `logPath` — из `unixLogPaths`, приложение — разрешённым и не исключённым.
- Устройства Linux/macOS видны в **Устройствах**, карточке станции, **Хронологии** и **Покрытии источников** (`linux-*`/`macos-*`), входят в отчётный раздел «Рабочие станции Linux и macOS» и фильтр по устройству.

## Резервные серверы

Для macOS (`backup-server add https://…`, `remove`, `list`) и Linux (конфигурация `backupServers`) агент перебирает основной и резервные адреса только при сетевых ошибках или ответах 5xx. Ответы 401/403 не переключают сервер: это отказ регистрации, который нужно исправить.

Результаты испытаний этого механизма на тестовых стендах перенесены в раздел «Проверки модулей на тестовых стендах» страницы [Границы проверки](Границы-проверки).

## Ограничения

- macOS не входит под правило обязательной версии `426` (проверка актуальности сервер применяет к Windows и Linux-пакетам из каталога); пакета и автообновления для macOS нет.
- Linux preloader не перехватывает статические бинарники, прямые syscall, setuid-программы и некоторые sandbox-процессы; `/etc/ld.so.preload` действует на все динамические процессы хоста — проверьте совместимость с EDR/AV.
- `WM_CLASS` требует X11/`xprop` и оконного менеджера; Wayland не даёт активного окна. TTY — это файлы истории shell, а не перехват PTY/SSH в реальном времени.
- Печать, USB, скриншоты и клавиатура в Unix-агент не входят; локальная очередь JSONL не шифруется средствами ОС (права 0600; рекомендуется шифрование диска).
- macOS-агент проверен unit-тестами; живой macOS-хост на стенде отсутствует, разрешения Accessibility/System Events и версии ОС требуют отдельной проверки. Пакеты Astra/РЕД АДМ и PKG/MDM не входят в поставку.