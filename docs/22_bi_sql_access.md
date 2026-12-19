# BI и прямой SQL-доступ (Power BI)

Раздел закрывает пункт «Power BI / Database API» среза 7 (`recon/stofcop/10_integrations_and_api.md`): выгрузка событий DLPsimple в Power BI и другие BI-инструменты через PostgreSQL без публичного OLAP API. Схема и тексты собственные.

## Представление `analytics_events`

Миграция `047.sql` (schema 47) создаёт представление `analytics_events` с метаданными событий:

| Поле | Содержание |
|---|---|
| `id`, `occurred_at`, `received_at` | идентификатор события и время (UTC) |
| `device_id`, `hostname`, `source_kind` | зарегистрированное устройство-источник и его тип (`windows`/`linux`/`macos`/корпоративный) |
| `category`, `source`, `action`, `result` | категория, источник, действие и результат события |
| `account`, `account_name`, `session` | учётная запись/SID, отображаемое имя и сеанс |
| `subject_device_id`, `subject_hostname` | связанный компьютер субъекта (браузерная привязка/субъект) |
| `configured_account` | назначенная учётная запись браузерной привязки |
| `initiator_account`, `initiator_account_name`, `initiator_session`, `initiator_process_id`, `initiator_application`, `initiator_source` | фактический инициатор для файловых/USB/печатных событий (ETW/владелец задания) |

Контекст события (`context_protected`) в представление **не входит**: он остаётся зашифрованным и доступен только через API/расследования. Представление не раскрывает снимки, записи, материалы дел и вложения.

## Доступ только для чтения

Порт PostgreSQL в штатном `deploy/compose.yaml` не публикуется на хост. Для Power BI используйте шлюз на том же хосте/в доверенной сети или SSH-туннель; не открывайте порт БД в Интернет. Создайте отдельную учётную запись только для чтения представления:

```bash
docker exec -i dlpsimple-db-1 psql -U dlpsimple -d dlpsimple <<'SQL'
CREATE ROLE dlpsimple_bi LOGIN PASSWORD 'замените-на-длинный-пароль';
GRANT CONNECT ON DATABASE dlpsimple TO dlpsimple_bi;
GRANT USAGE ON SCHEMA public TO dlpsimple_bi;
GRANT SELECT ON analytics_events TO dlpsimple_bi;
SQL
```

Роль не получает прав на таблицы `events`, `materials`, `screenshots`, `recordings`, `users`, `audit` и другие объекты; ей доступно только представление. Для отзыва доступа достаточно `DROP ROLE dlpsimple_bi` (или `REVOKE SELECT ON analytics_events FROM dlpsimple_bi`). Пароль и подключение не хранятся в DLPsimple; управление ими выполняет администратор PostgreSQL.

## Power BI

1. Откройте **Power BI Desktop → Получить данные → База данных PostgreSQL**.
2. Укажите сервер (через шлюз/туннель, например `127.0.0.1:5432`), базу `dlpsimple`, пользователя `dlpsimple_bi` и пароль; шифрование — по политике вашей сети (SSL на стороне PostgreSQL требует отдельной настройки).
3. В навигаторе выберите представление `analytics_events`; при необходимости используйте режим Import или DirectQuery.
4. Примеры мер/запросов: число событий по дням и категориям (`date_trunc('day', occurred_at)`), топ приложений/действий, активность по учётным записям и устройствам, доля событий без имени пользователя.

## Ограничения

- Это аналитическое представление для чтения, а не OLAP-куб Staffcop; конструктор отчётов и `/analytics/*` не воспроизводятся.
- В представлении нет текстового содержимого/контекста событий, снимков, записей, материалов и вложений; для их просмотра используйте расследования/API с правами и аудитом.
- Роль и сетевой доступ настраиваются вне DLPsimple; порт 5432 по умолчанию не публикуется, публичный интернет-доступ запрещён. Для внешнего BI-шлюза требуется решение администратора инфраструктуры.
- Сроки хранения событий действуют и на представление: после retention события исчезают.

## Проверки

- Миграция `047.sql` применяется на чистом HTTPS/PostgreSQL 17 в `tests/server-smoke.py` (создание представления при старте сервера).
- Живая проверка dlp1 (0.29.0): создана временная роль `dlpsimple_bi_test` с `SELECT ON analytics_events`; роль прочитала 3426 строк представления (15 категорий, все с `hostname`), запрос к базовой таблице `events` отклонён (`permission denied for table events`), затем роль и её права удалены (`DROP OWNED BY`, `DROP ROLE`).
