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

Примечание: в 0.18.0 подключение `Microsoft.WindowsDesktop.App.WPF` для UI Automation увеличивало установщик Windows до ~53 МБ. В 0.19.0 WPF заменён COM-обёрткой `UiaFocus`, публикация `win-x64` уменьшилась со ~172 до ~119 МБ; установщик 0.19.2 весит 37 376 144 байта (~35,6 МиБ).

### После публикации 0.19.1 и 0.19.2

- Выпуски `v0.19.0` (run `50272475687`), `v0.19.1` (run `50277164096`) и `v0.19.2` (run `50280772707`, `test-authenticode`) прошли полностью; последний опубликован как https://github.com/calleograph/DLPsimple/releases/tag/v0.19.2. Артефакты 0.19.2: EXE SHA-256 `551bb0d0e40a21663d3a5c89235c7645760851c65574d23b4d199bdb29629a3a` (37 376 144 байта), MSI `be0c4e2c3117eaab9968e4cbcb84fe341813654a2bd32a0102018929d52b6726`, утилита `fb6109aa18d80c2cbdd8c4c323c81fa7b4539d172751d4a37692a92049259702`.
- Сервер dlp1: операция обновления `9c92f751-da4c-4ec1-9650-7f3d193c3190` (0.19.2; до неё — `7040e0b6-ce36-46a1-a56d-2985cbc2de15` для 0.19.0 и `b8333394-da66-4e1a-9cc7-06a24b48aab1` для 0.19.1), импорт клиента `4f6dd34f-ac9f-4efc-8e11-decf68728daf`; `/api/v1/overview`: `version: "0.19.2"`, `commit: "29736d06ba3d9cb8ecab081b9e20a7e6ec3820c8"`, `server-release.json`: `schema: 38` (миграция `038.sql` применена при переходе с 0.18.0).
- W002: `DLPsimple.Client.exe` — `FileVersion 0.19.2.0`, `ProductVersion 0.19.2+29736d06ba3d9cb8ecab081b9e20a7e6ec3820c8`; автообновление 0.18.0 → 0.19.0 (10:22:08Z → 10:22:16Z), 0.19.0 → 0.19.1 (10:51:40Z → 10:51:46Z), 0.19.1 → 0.19.2 (11:11:18Z → 11:11:25Z); после восстановления политики версии 16: `version: "0.19.2"`, `status: "online"`, `queueDepth: 0`, `error: ""`, `policyVersion: 16`.
### После публикации 0.20.1

- Выпуск `v0.20.1` (run `50291116201`, `test-authenticode`) опубликован: https://github.com/calleograph/DLPsimple/releases/tag/v0.20.1. Артефакты: EXE `24783c4791a4183b119b775496aa4267a10adfb439f32e5ccd63de42be3184b1` (37 512 168 байт, ~35,8 МиБ), MSI `04a86c50f632a34f44d839c232808bb190ed6a2e57c5b262ba489705de119c44`, утилита `40f73d8a0cf0e263c152e12d37fe0a01d4b7c8ed5097389f90a206d58a018388`, schema 39. Попытка `v0.20.0` (run `50289837023`) не опубликована из-за ошибки `sc create` в установщике; исправлено в 0.20.1.
- Сервер dlp1: операция обновления `cfa657aa-1876-4690-912b-20153a3830a9`, импорт пакета клиента `cc5f6d1b-601a-4ff0-9288-b75a8dd4da9b`; `/api/v1/overview`: `version: "0.20.1"`, `commit: "8e7070a90ddcf8aa9d113cfbc824b6b6aeecbb85"`; `server-release.json`: `schema: 39` (применена миграция `039.sql`).
- W002: `DLPsimple.Client.exe` — `FileVersion 0.20.1.0`, `ProductVersion 0.20.1+8e7070a90ddcf8aa9d113cfbc824b6b6aeecbb85`; автообновление 0.19.2 → 0.20.1 за 9 секунд (12:22:44Z → 12:22:53Z), служба `DLPsimpleDeviceControl` запущена от LocalSystem; после проверки политика восстановлена версией 18, устройство онлайн, `queueDepth: 0`, `error: ""`, `usb-control: monitor`, `usb-device: disabled`.

### После публикации 0.20.2 и 0.20.3

- Выпуск `v0.20.2` (run `50354394087`, `test-authenticode`) опубликован: https://github.com/calleograph/DLPsimple/releases/tag/v0.20.2. Артефакты: EXE `6c299d99b195356d7d17fb6b6a18407f6790bd1380c0eb6a12a5d868b8c3dc10`, MSI `b9fa3c32e1fd56990902a891c9aa42903e656545bfbe6024828fa1f75cb4bdc8`, утилита `10eb288d5e4ffc5c5f4530a683a4963ff88cd93c45a02b910291b2d895d96b62`, образ `97016499cd0097bc5dfae4fddccec854617e0a3e76b5c03398ba041f7a1d5d27`. Сервер dlp1 обновлён операцией `c70992ea-7523-4d50-8c78-e3ec75ff1f5f`, пакет импортирован операцией `f76e6a64-e1cf-4aee-a629-5d439a3a7331`.
- Живая проверка автообновления 0.20.1 → 0.20.2 на W002 выявила дефект: задача завершилась `installer-exit-5` (служба была остановлена через `Stop-Process`, SCM перезапустил её через 5 с, установщик не смог заменить `System.Collections.Concurrent.dll` и откатился). В 0.20.3 `AutoUpdateClient.ps1` останавливает службу штатно до завершения процессов, а установщик выдерживает 6 с и повторно останавливает службу; после восстановления на W002 штатной установки 0.20.2 автообновление 0.20.2 → 0.20.3 прошло без ошибок (`installing 0.20.3 from 0.20.2` 18:44:01Z → `updated 0.20.2 -> 0.20.3` 18:44:16Z), установлен `ProductVersion 0.20.3+46915249b61d4b48b9390124de0bce41afec9978`, `version: "0.20.3"`, `policyVersion: 32`, `queueDepth: 0`, устройство онлайн.
- Выпуск `v0.20.3` (run `50359879907`, `test-authenticode`) опубликован: https://github.com/calleograph/DLPsimple/releases/tag/v0.20.3. Артефакты: EXE `757115299134004a96a6f108ec409a20622ed7ddcc3e03840d5039856bc531e9`, MSI `641dbde29c9e3f734836bd2a0225ab88f9a800f31b369b5e13614f1af1f071a1`, утилита `cc3aac0629eb37a465e431c51722c4a2fb242f9aa2d634c84c09e272dbd43e65`, образ `97bc1271bad183b79234b9ffc7130190da88f36dc9659e1cad48d780a5b3778e`. Сервер dlp1 обновлён операцией `51c82113-9e5a-49a2-9117-cd0c38ab0526`, пакет импортирован операцией `74c55cb9-0c80-4f89-bfc8-7ff57913243b`.
