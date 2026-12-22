# Linux- и macOS-агенты

Агент для Linux и macOS собирает файловые операции, изменения лог-файлов, активные окна, команды оболочки, буфер обмена и сеансы по политике группы. Агент прозрачный: не скрывается, не перехватывает пароли и не обходит ограничения ОС. Документация относится к [выпуску v0.39.0](https://github.com/calleograph/DLPsimple/releases/tag/v0.39.0). [Политики и сбор данных](Политики-и-сбор-данных) · [Ограничения и испытания](Границы-проверки)

![Карточка рабочей станции Linux в веб-консоли: телеметрия с событиями активного окна, лог-файла и файловых операций](images/linux-agent-workstation.png)

*Карточка станции `dlp-linux-test` (Linux): версия агента 0.24.1, группа `linux-live`, политика v43, очередь 0, в телеметрии — активное окно `dlpliveapp`, строка лог-файла и переименование файла. Синтетический стенд dlp1.*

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

Скачайте `DLPsimple-Agent-linux-x64.tar.gz` в панели **Пакеты Windows → Агент Linux** (или из релиза вместе с публичным ключом подписи), распакуйте и установите:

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
| `linux-preload` / `linux-file` / `macos-file` | `file` | `file-opened`, `file-created`, `file-written`, `file-changed`, `file-deleted`, `file-renamed`; область из `unixPaths` (`id|/путь`), относительный путь, предыдущий путь, приложение |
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

## Проверка 0.39.0

На Ubuntu 24.04 (systemd, Docker) установлен релизный пакет 0.39.0 с `--release-key`; служба и таймер активны, событие `log-changed` принято. При синтетически установленной версии `0.38.9` сервер вернул `426` и сохранил событие в очереди; `systemctl start dlpsimple-agent-update.service` применил подписанный пакет 0.39.0 с сохранением `agent.json`, CA, `release-public.pem`, `credentials.json`, `/etc/ld.so.preload` и drop-in, затем отложенное событие доставлено и устройство стало `online` `0.39.0` с очередью 0 и без ошибки. Контейнер и тестовое устройство после проверки удалены.

## Ограничения

- Linux preloader не перехватывает статические бинарники, прямые syscall, setuid-программы и некоторые sandbox-процессы; `/etc/ld.so.preload` действует на все динамические процессы хоста — проверьте совместимость с EDR/AV.
- `WM_CLASS` требует X11/`xprop` и оконного менеджера; Wayland не даёт активного окна. TTY — это файлы истории shell, а не перехват PTY/SSH в реальном времени.
- Печать, USB, скриншоты и клавиатура в Unix-агент не входят; локальная очередь JSONL не шифруется средствами ОС (права 0600; рекомендуется шифрование диска).
- macOS-агент проверен unit-тестами; живой macOS-хост на стенде отсутствует, разрешения Accessibility/System Events и версии ОС требуют отдельной проверки. Пакеты Astra/РЕД АДМ и PKG/MDM не входят в поставку.
