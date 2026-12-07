# DLPsimple

DLPsimple помогает специалисту ИБ восстановить ход событий на корпоративном компьютере. Если аудит Windows зарегистрировал запуск разрешённого процесса, аналитик находит запись в хронологии, связывает её с делом и прикладывает материал, который подтверждает или уточняет вывод. Для передачи материалов система готовит архив с оригиналами и контрольными суммами.

Сервер разворачивается внутри организации на Linux. Клиент Windows работает в профиле пользователя и показывает состояние мониторинга в области уведомлений. Данные также поступают из утверждённых источников через API, например с коллектора Windows Event Forwarding.

![Обзор DLPsimple v0.1.0 на стенде с синтетическими устройствами и событиями](wiki/images/overview.png)

## С чего начать

| Задача | Где искать ответ |
| --- | --- |
| Установить сервер и войти впервые | [Руководство по развёртыванию](https://github.com/calleograph/DLPsimple/blob/v0.1.0/DEPLOYMENT.md) |
| Подключить компьютер к серверу | [Руководство клиента Windows](https://github.com/calleograph/DLPsimple/blob/v0.1.0/client/README.md) |
| Собрать хронологию и подготовить материалы дела | [Работа с расследованиями](https://github.com/calleograph/DLPsimple/blob/v0.1.0/docs/INVESTIGATIONS.md) |
| Определить подходящий источник события | [Источники аудита](https://github.com/calleograph/DLPsimple/blob/v0.1.0/docs/SOURCES.md) и [API](https://github.com/calleograph/DLPsimple/blob/v0.1.0/docs/API.md) |
| Спланировать проверку в организации | [Программа испытаний](https://github.com/calleograph/DLPsimple/blob/44ad0f139cb688666312dec422a96217950e7fb0/docs/TESTING.md), [границы поставки](https://github.com/calleograph/DLPsimple/blob/v0.1.0/docs/LIMITATIONS.md) и [оценка хранилища](https://github.com/calleograph/DLPsimple/blob/v0.1.0/docs/CAPACITY.md) |

Инструкции по ролям и сценариям собраны в [GitHub Wiki](https://github.com/calleograph/DLPsimple/wiki).

## Что есть в первом выпуске

Администратор регистрирует устройства, назначает группы и публикует версионируемые политики. Аналитик ищет события в таблице, на временной шкале и в календаре, ведёт дела и разграничивает доступ к ним. Дело хранит связанные события и оригиналы PNG, PDF и UTF-8 TXT. Текст извлекается локально. Отчёт доступен в HTML и PDF, хронология — в CSV и XLSX. ZIP объединяет отчёт, сведения о деле и оригиналы с манифестом SHA-256.

Консоль использует отдельные роли и обязательный одноразовый код аутентификатора (TOTP). Для установки и обновления сервера проверяются подписанные артефакты. Состояние экземпляра можно сохранить в зашифрованной резервной копии и восстановить в отдельном проекте. [Модель угроз и правила безопасности](SECURITY.md), [архитектура](ARCHITECTURE.md).

## Как получить v0.1.0

[Тестовый выпуск v0.1.0](https://github.com/calleograph/DLPsimple/releases/tag/v0.1.0) содержит Linux-комплект для AMD64, архив серверного образа и EXE для Windows x64. Для проверки Linux-комплекта нужен доверенный публичный PEM-ключ релиза. Установщик Windows подписан самоподписанным тестовым сертификатом без доверенной отметки времени. Используйте этот пакет в изолированном тестовом окружении.

Порядок проверки подписей, условия для TLS и режим установки на общем хосте описаны в [руководстве по развёртыванию](https://github.com/calleograph/DLPsimple/blob/v0.1.0/DEPLOYMENT.md). Перед пилотом пройдите [испытания](https://github.com/calleograph/DLPsimple/blob/44ad0f139cb688666312dec422a96217950e7fb0/docs/TESTING.md) на выбранных Windows-сборках, в нужных сеансах RDP и с действующей политикой Kaspersky.

## Сборка из исходников

Понадобится .NET 10 SDK. Запустите из корня репозитория.

```bash
dotnet restore server/DlpSimple.Server.csproj --locked-mode
dotnet build server/DlpSimple.Server.csproj -c Release --no-restore
dotnet run --project client/tests/DLPsimple.Client.Tests.csproj -c Release
```

[История решений](HISTORY.md), [изменения выпусков](CHANGELOG.md), [план развития](PROJECT.md) и [Apache License 2.0](LICENSE).
