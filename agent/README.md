# Unix-агент DLPsimple (Linux/macOS)

Агент на Python 3 без внешних зависимостей. Linux: preloader, WM_CLASS, TTY (история shell), лог-файлы, буфер обмена, сеансы. macOS: файловый монитор, лог-файлы, история shell, окна (osascript), буфер (pbpaste), сеансы, установка через LaunchDaemon и резервные серверы.

## Установка

Linux (от root):

```sh
# из релизного пакета DLPsimple-Agent-linux-x64.tar.gz
tar -xzf DLPsimple-Agent-linux-x64.tar.gz
sudo bash dlpsimple-agent/agent-install.sh https://server.example <enrollment-token> \
  --ca ca.pem --release-key release-public.pem
```

Пакет сохраняет конфиг и данные при переустановке и при наличии `--release-key` ставит `dlpsimple-agent-update.timer` (каждые 15 минут). Обновление проверяет подпись `/etc/dlpsimple/release-public.pem` и безопасно заменяет `/opt/dlpsimple` с откатом; журнал — `/var/lib/dlpsimple/agent-update.log`, ручной запуск — `sudo dlpsimple-agent update`. Старые агенты 0.26.0 требуют однократной ручной установки пакета.

macOS (от root):

```sh
sudo bash agent/macos/agent-macos.sh install https://server.example <enrollment-token> [--ca ca.pem]
```

Ключ регистрации выдаётся в консоли (`POST /api/v1/enrollment-tokens`). Для управления:

```sh
sudo dlpsimple-agent status
sudo dlpsimple-agent logs 50
sudo dlpsimple-agent backup-server add https://backup.example
sudo dlpsimple-agent backup-server list
sudo dlpsimple-agent server set https://server.example
```

На Linux сервис `dlpsimple-agent.service`, конфиг `/etc/dlpsimple/agent.json`, состояние `/var/lib/dlpsimple`. На macOS LaunchDaemon `com.dlpsimple.agent`, конфиг `/Library/Application Support/DLPsimple/agent.json`, управление через `agent-macos.sh start|stop|restart|status|logs|uninstall`.

Подробности, контракт событий и ограничения — `docs/16_linux_macos_agents.md`. Тесты: `python3 -m unittest discover -s agent/unix/tests`.
