# BI и прямой SQL

Power BI и другие BI-инструменты могут читать метаданные событий DLPsimple из PostgreSQL через представление `analytics_events` (миграция `047.sql`). Публичный OLAP API Staffcop не воспроизводится. Документация относится к [выпуску v0.39.0](https://github.com/calleograph/DLPsimple/releases/tag/v0.39.0). [Хранение данных](Хранение-данных) · [Шарды событий](Шарды-событий) · [Обмен с корпоративными системами](Обмен-с-корпоративными-системами)

## Представление

`analytics_events` содержит: `id`, `occurred_at`, `received_at`, `device_id`, `hostname`, `source_kind`, `category`, `source`, `action`, `result`, `account`, `account_name`, `session`, `subject_device_id`, `subject_hostname`, `configured_account` и поля инициатора (`initiator_account`, `initiator_account_name`, `initiator_session`, `initiator_process_id`, `initiator_application`, `initiator_source`).

Зашифрованный контекст события, снимки, записи, материалы дел и вложения в представление не входят.

## Доступ только для чтения

Порт PostgreSQL в штатной установке не публикуется. Создайте отдельную роль только для чтения представления:

```bash
docker exec -i dlpsimple-db-1 psql -U dlpsimple -d dlpsimple <<'SQL'
CREATE ROLE dlpsimple_bi LOGIN PASSWORD 'замените-на-длинный-пароль';
GRANT CONNECT ON DATABASE dlpsimple TO dlpsimple_bi;
GRANT USAGE ON SCHEMA public TO dlpsimple_bi;
GRANT SELECT ON analytics_events TO dlpsimple_bi;
SQL
```

Для отзыва доступа выполните `DROP ROLE dlpsimple_bi`. Не открывайте порт 5432 в Интернет; используйте шлюз в доверенной сети или SSH-туннель.

## Power BI

В Power BI Desktop выберите **Получить данные → База данных PostgreSQL**, укажите сервер (через шлюз/туннель), базу `dlpsimple`, пользователя `dlpsimple_bi` и пароль, затем выберите представление `analytics_events` (Import или DirectQuery). Стройте меры по дням, категориям, устройствам, учётным записям и инициаторам.

## Ограничения

- Представление — аналитические метаданные, а не OLAP-куб; `/analytics/*` и конструктор Staffcop не воспроизводятся.
- Сроки хранения событий действуют и на представление.
- Настройка роли, пароля, сети и шлюза выполняется администратором PostgreSQL/инфраструктуры вне DLPsimple.

## Проверка

На dlp1 (0.29.0) создана временная роль с `SELECT ON analytics_events`, проверены строки представления и отсутствие доступа к базовой таблице `events`, затем роль удалена.
