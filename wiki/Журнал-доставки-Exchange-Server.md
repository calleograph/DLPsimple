# Журнал доставки Exchange Server

Источник **Exchange Server** принимает записи штатного журнала доставки локального Exchange. Аналитик фильтрует их в хронологии по источнику **Exchange Server**, открывает событие и сверяет тип операции, UTC-время, код области и `objectId` для корреляции событий одного сообщения. Идентификатор корреляции берётся из `NetworkMessageId`. `DELIVER` означает доставку в почтовый ящик, `SEND` — передачу на следующем этапе транспорта. [Журнал доставки Exchange](https://learn.microsoft.com/en-us/exchange/mail-flow/transport-logs/message-tracking)

## Подготовить источник и область

1. В консоли зарегистрируйте отдельный источник **Exchange Server** и укажите согласованный код области аудита. Сервер сопоставляет с ним каждую принятую запись. Сохраните ключ в файле с доступом только учётной записи импортёра. Разрешите источнику категорию **Корпоративные системы** через действующую политику.
2. На стороне Exchange назначьте уполномоченной учётной записи право читать журнал. Для каждого утверждённого ящика укажите его точный адрес в запросе `-Recipients` для входящего потока либо `-Sender` для исходящего. Назначьте нейтральный код области, например `audit-inbox-a`.
3. Сформируйте проекцию на административном узле и проверьте UTC-время по первичному журналу. Экспортируйте шесть столбцов, показанных ниже. Адрес согласованного ящика используется только при локальном запросе в Exchange Management Shell. [Параметры Get-MessageTrackingLog](https://learn.microsoft.com/powershell/module/exchangepowershell/get-messagetrackinglog)

```powershell
$trackingServer = 'exchange01.example.test'
$approvedMailbox = 'audit-test@example.test'
$scope = 'audit-inbox-a'
$end = Get-Date
$start = $end.AddHours(-1)
$rows = @(Get-MessageTrackingLog -Server $trackingServer -Start $start -End $end `
  -Recipients $approvedMailbox -ResultSize 20001)
if ($rows.Count -gt 20000) { throw 'Сузьте период выгрузки.' }
if ($rows.Count -gt 0) {
  $rows | Select-Object `
    @{Name='Timestamp';Expression={ ([DateTimeOffset]$_.Timestamp).ToUniversalTime().ToString('o') }}, `
    EventId, NetworkMessageId, InternalMessageId, `
    @{Name='TrackingServer';Expression={ $trackingServer }}, @{Name='Scope';Expression={ $scope }} |
    Export-Csv -LiteralPath .\exchange-approved.csv -Encoding UTF8 -NoTypeInformation
}
```

## Передать события

На административном узле с Python 3.11 или новее запустите импорт из распакованного комплекта DLPsimple.

```bash
python3 scripts/import-exchange-tracking.py \
  --origin https://dlp.example.test --key-file ./exchange-key \
  --csv ./exchange-approved.csv --tracking-server exchange01.example.test --scope audit-inbox-a
```

Для отдельного доверенного УЦ укажите `--ca` с PEM-файлом. Импортёр проверяет заголовки всех столбцов, сервер, область, время с часовым поясом и идентификаторы. Принимаются `RECEIVE`, `SEND`, `DELIVER`, `DEFER`, `FAIL`. Адреса, тема, содержимое, имена вложений и ответы SMTP не входят в формат импорта. Повтор той же проекции возвращает число дублей. Если импорт частично прервался, повторите его после исправления ошибки.

В **Источниках аудита** отметка **Последний приём журнала** появляется после сохранения события. Проверка HTTPS-подключения Exchange в **Интеграциях** показывает ответ интерфейса. Фактический результат импорта и журнал событий проверяются отдельно.
