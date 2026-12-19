# Серверный добор и паритет со слепком

Раздел фиксирует результат сверки серверных пунктов задания со слепком (`recon/stofcop/04_data_model.md`, `09_web_console_and_ux.md`, `01_architecture_and_server.md`) и описывает добавленные справочники, `/readonly/` и CLI. Схема и тексты собственные; таблицы/энумы вендора не копируются.

## Что добавлено в 0.35.0

- **Каталог (`GET /api/v1/catalog`)** — доступен любой действующей роли консоли; возвращает `version`, `schema`, `categories` (ключ + русская подпись, включая `conference`/`watermark`), `actions`, `fileOperations`, `sessionTypes` (`console`/`rdp`), `notificationKinds` (`incident`/`device`/`integration`/`system`), `notificationSeverities`, `roles`, `workCalendar`, `licensing`, `catalogs` (`usbDeviceClasses` и др.). Это машиночитаемые справочники для интеграций и проверки конфигурации без копирования внутренних таблиц Staffcop.
- **Read-only дашборд (`/readonly/`)** — HTML-страница только для чтения: проверяет сессию и показывает пользователя/роль/организацию и сводку (`version`, `devices`, `online`, `events`, `incidents`) через `/api/v1/overview`; без входа предлагает перейти в основную консоль. Доступ к данным остаётся под cookie-аутентификацией; отдельных прав на запись страница не даёт. Стили и скрипт вынесены в `/readonly.css` и `/readonly.js`, чтобы страница работала под строгой CSP (`script-src 'self'; style-src 'self'`) без inline-кода.
- **CLI `scripts/dlpsimple`** — административная обёртка на хосте: `help`, `version`, `health` (по `DLP_ORIGIN`), `status` (systemd и контейнеры), `update-info`, `backups`, `backup`, `restore`, `prune`, `logs`. Скрипт использует существующие `backup.sh`/`restore.sh`/`prune-host-artifacts.sh` и `release.env`.
- **Автоочистка диска**: см. 0.32.0 (`install-release.sh` — старые комплекты при свободном месте < 3 ГиБ / порог 1 ГиБ; `backup.sh` — хранит 4 последних архива; `prune-host-artifacts.sh` — `/opt`, бэкапы, теги образов).

## Сверка серверных пунктов слепка

| Пункт слепка | Состояние в DLPsimple | Решение/причина |
|---|---|---|
| 9 конфигураций агента (163 поля) | Политики групп Windows/Linux/macOS с типизированными полями и 5 шаблонами (`basic-audit`, `dlp-standard` и др.), история версий/откат, наследование групп | Не копируем 163 поля вендора: специфичные для Staffcop переключатели (LMDB, драйверы ядра, Dask, mule, локальные БД, Windows-шрифты) не применимы. Наши поля описаны в `docs/API.md`, UI и `/catalog`. Часть полей (рабочий график смен, водяные знаки по домену/заголовку, произвольные шаблоны) реализована в сокращённом объёме — см. ниже. |
| 308 фильтров по типам | Конструктор правил (AND/OR, равенство/подстрока/regex/словарь, детекторы ИНН/СНИЛС/карт/email/паролей), шаблоны, симуляция, правила хранения, покрытие | Числовое совпадение 308 не цель: функциональность фильтрации покрыта; справочник действий/категорий — в `/catalog`. |
| `incident_*` (статусы/группы/шаблоны/архив) | Инциденты: статусы `new/review/resolved`, приоритет, ответственный, группа, комментарии, архив/восстановление, шаблоны правил | Реализовано в 0.19–0.20; отдельные таблицы `incident_*` вендора не копируются. |
| `agent_feedbacktype` (29 типов) | Уведомления/инциденты с видами `incident`, `device`, `integration`, `system` и важностью `info/warning/critical`; типы алертов задаются правилами | 29 вендорских кодов (паспорт/лица/штампы и т. п.) относятся к биометрии/ML и не реализуются; список видов — `/catalog`. |
| `agent_fileoperationtype` (14) | Действия файлов/USB (`file-created/changed/deleted/renamed/copied/moved`, `usb-file-copied`, `usb-mass-copy`, `usb-write-blocked`, `print-shadow-captured`) | Справочник в `/catalog`; HTree/LMDB-операции вендора не применимы. |
| `agent_acl` / `analytics_session*` | Роли `owner/admin/analyst`, членство в делах, видимость устройств, покрытие источников; сессии WTS/Security и учёт рабочего времени (`workstation_observations`) | Отдельные ACL-таблицы и `analytics_session` вендора заменены нашими моделями; сессии и RDP-события уже пишутся в `events`/`workstation_observations`. |
| Рабочий график/календарь | Часовой пояс экземпляра, `activityState`/`durationMs`, отчёты рабочего времени и сводки; `workCalendar` в `/catalog` фиксирует режим `timezone` | Календарь смен/праздников и автоматическое «выключение ПК по расписанию» не входят: требуют HR-модели и отдельного UX; деятельность учитывается по наблюдениям активности. |
| `django_settings` (несекретные) | `/api/v1/settings`, `/api/v1/catalog`, `/api/v1/diagnostics` | Вендорские внутренние настройки не копируются; несекретные параметры экземпляра доступны в API/консоли. |
| Обратные счётчики/агрегаты | `/overview`, `/events/activity`, `/diagnostics`, отчёты, `analytics_events`, шарды `event_shard_YYYYMM` | Реализовано в 0.27–0.29; отдельные счётчики вендора не нужны. |
| Лицензии на пользователей (пул/автоназначение) | Роли и учётные записи без лимита по ключу; `licensing` в `/catalog` (`mode=self-hosted`, `perUserLicensing=false`) | Лицензирование/DRM по числу пользователей отвергнуто ранее (`docs/02_legal_flags.md` / матрица); self-hosted продукт не ограничивает число учётных записей. |
| 29 типов уведомлений / Telegram | Центр уведомлений (`/notifications`), e-mail-рассылка/SMTP, вебхуки, Syslog/CEF, правила и отчёты | 29 вендорских типов не переносятся; каналы доставки реализованы (0.18–0.28). Telegram-бот не входил в задание. |
| `/readonly/` | Реализован в 0.35.0 (HTML-сводка только для чтения) | Данные — через `/api/v1/overview` под сессией; записи не выполняются. |
| Новый/старый интерфейс | Единая адаптивная веб-консоль; старый AngularJS и Django-admin вендора не копируются | Отдельный «старый интерфейс» не нужен; API и `/readonly/` покрывают сценарии чтения. |
| CLI (~100 команд) | `scripts/dlpsimple` (10 команд: help/version/health/status/update-info/backups/backup/restore/prune/logs) + скрипты выпуска/обслуживания | Команды вендора для LMDB, mule-процессов, ClickHouse, Dask, OCR/ML и шардов ClickHouse не применимы к нашему стеку; операции обновления/бэкапа/очистки доступны через консоль, API и скрипты. |
| CA/PKI | Самоподписанный TLS-сертификат/CA экземпляра (`install.sh --self-signed`, `scripts/install-tls.sh`, `ca.pem`), профильные `caPem` для LDAPS/Syslog, подписанные релизы | Отдельный PKI-сервис/клиентские mTLS-сертификаты агентов не развёрнуты: агенты используют индивидуальные Bearer-ключи и HTTPS; CA экземпляра доступен для доверия. |
| Рабочий график/HR, цифровые метки, биометрия | Не реализованы | Причины: HR/биометрия/DRM вне ядра DLP и требуют правовой оценки; метки docx/xlsx/pptx — сложная документная технология (см. `docs/LIMITATIONS.md`). |

## Проверки

- `tests/server-smoke.py`: `GET /api/v1/catalog` под ролью аналитика/владельца — категории `conference`/`watermark`, действия, `fileOperations`, `sessionTypes`, `notificationKinds`, `roles`, `usbDeviceClasses`; `GET /api/v1/catalog` без входа — `401`.
- `/readonly/` — HTML 200 без входа (страница без данных), с сессией показывает сводку через `/overview`.
- `scripts/dlpsimple version|help` — проверка синтаксиса/вывода; ShellCheck.
- Release-сборки, `node --check`, `bash -n`; живая проверка dlp1 (0.35.0): `/catalog`, `/readonly/` (строгая CSP, внешние ассеты), `scripts/dlpsimple` (`version`/`help`/`update-info`/`status`/`backups`/`health`).
