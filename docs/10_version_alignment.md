# Сверка версий агента и сервера (аналог проверки 2602 vs 2613)

Источник проблемы в слепке: `recon/stofcop/02_agents_windows.md`, `11_gaps_and_questions.md` — в живой инсталляции Staffcop версия агента в БД (`2602`) расходилась с MSI/веб-консолью (`2613`), из-за чего нельзя было понять, какая версия реально установлена.

## Как устроено в DLPsimple

- Единый источник версии — файл `VERSION` (сейчас `0.18.0`), синхронизированный с `<Version>` сервера, клиента, установщика-утилиты и `client/installer/DLPsimple.iss`.
- Workflow `Signed release` проверяет, что тег имеет вид `vX.Y.Z` и совпадает с `VERSION` в коммите тега; сборка Windows подписывает EXE/MSI/утилиту и публикует их вместе с `server-release.json` (версия, образ, schema).
- Агент передаёт свою сборку в каждом heartbeat (`version`), сервер сохраняет её в `devices.version`; `GET /api/v1/fleet/devices` и `GET /api/v1/overview` показывают версию сервера и версии станций. Установленный EXE содержит `InformationalVersion` с версией и commit-хэшем сборки.
- Автообновление `DLPsimple Auto Update` сверяет `FileVersion` установленного EXE с версией из `/api/v1/device/update`, скачивает подписанный пакет и перезапускает агент.

## Фактическая сверка на стенде 2026-12-18

### До обновления

- Сервер dlp1: `/api/v1/overview` — `0.17.1`.
- W002: установленный `C:\Program Files\DLPsimple\DLPsimple.Client.exe`: `FileVersion 0.17.1.0`, `ProductVersion 0.17.1+6ab8ec88a6f56edeb5ef72345792c7680a086cbd`; в `/api/v1/fleet/devices` — `version: "0.17.1"`, `queueDepth: 0`, активный сеанс `W002\user1`.

### После публикации 0.18.0

- Сервер dlp1 обновлён через операцию `d7f01188-1bac-4361-b2a0-d11ff499a8c4` (режим backup → restore → publish, backup `dlpsimple-d7f01188-1bac-4361-b2a0-d11ff499a8c4.gpg`); `/api/v1/overview`: `version: "0.18.0"`, `commit: "5e295d763e0cad0b3abeb90eaaa34f76a3a8d3ee"`, `schema: 37` в `server-release.json`.
- Пакет клиента импортирован операцией `9cbc0654-f41a-4752-b0a2-34f804868a5e`: в каталоге `DLPsimple-Setup-v0.18.0-win-x64.exe` (SHA-256 `3319316eabea9f45c32c3be787b90dbd9282f933488fbbc2ec2c539356138307`), MSI (SHA-256 `baab95c0d539ca137c2fb3e7f00756ee7f6d0c1a2cd1f579d4bb8bf9c809184f`), утилита (SHA-256 `0d89c2b280500feb63beb5ecff766b70db9d526ac937827eaf27780dd3501692`).
- W002: запланированная задача обновила `0.17.1 -> 0.18.0` за 9 секунд (`auto-update.log`: `installing 0.18.0 from 0.17.1`, `updated 0.17.1 -> 0.18.0`), процесс в сеансе `W002\user1` перезапущен; установленный EXE: `FileVersion 0.18.0.0`, `ProductVersion 0.18.0+5e295d763e0cad0b3abeb90eaaa34f76a3a8d3ee` — commit совпадает с сервером.
- `/api/v1/fleet/devices?q=W002`: `version: "0.18.0"`, `status: "online"`, `queueDepth: 0`, `sourceStatus` содержит `keyboard: "ready"`, `clipboard: "ready"` (во время теста) и `disabled` после восстановления политики.
- Сервер после обновления: 3 шаблона политик, 5 шаблонов отчётов, `apiEnabled: false`, 9 версий политик, обработка миграций `033.sql`–`037.sql` прошла в операции обновления без ошибок.

## Вывод

Расхождение версий, характерное для слепка, в DLPsimple не воспроизводится: версия из тега, `VERSION`, сборки сервера, установленного клиента и heartbeat совпадают с точностью до commit-хэша. Дополнительная проверка в heartbeat уже представлена полем `version` и отображением в парке станций; отдельное предупреждение о несовпадении версии с сервером можно добавить в P1, когда появятся разные каналы обновления.

Примечание: в 0.18.0 подключение `Microsoft.WindowsDesktop.App.WPF` для UI Automation увеличивало установщик Windows до ~53 МБ. В 0.19.0 WPF заменён COM-обёрткой `UiaFocus`, публикация `win-x64` уменьшилась со ~172 до ~119 МБ; фактический размер установщика 0.19.0 подтверждается артефактами выпуска.
