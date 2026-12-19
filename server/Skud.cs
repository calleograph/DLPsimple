using System.Globalization;
using System.Text;
using System.Text.Json;

internal static class Skud
{
    private const int MaxContent = 256 * 1024;
    private const int MaxRows = 1000;
    private static readonly string[] Header = ["timestamp", "turnstile", "card"];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/skud/import", Import).RequireAuthorization("manage");
        api.MapGet("/skud/events", List).RequireAuthorization();
    }

    private static async Task<IResult> Import(SkudImportInput input, HttpContext http, Store store)
    {
        if (input.Content is not { Length: > 0 } content || Encoding.UTF8.GetByteCount(content) > MaxContent)
            throw new RequestError("Передайте CSV UTF-8 размером до 256 КиБ.");
        var lines = content.Replace("\uFEFF", "", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
        if (lines.Count == 0)
            throw new RequestError("CSV не содержит строк данных.");
        var headerFields = ParseLine(lines[0]);
        var start = headerFields.Length == 3 &&
            headerFields.Select((value, index) => string.Equals(value, Header[index], StringComparison.OrdinalIgnoreCase)).All(match => match)
            ? 1 : 0;
        var dataRows = lines.Count - start;
        if (dataRows is < 1 or > MaxRows)
            throw new RequestError($"CSV должен содержать от 1 до {MaxRows} строк данных.");

        var times = new DateTime[dataRows];
        var turnstiles = new string[dataRows];
        var cards = new string[dataRows];
        for (var index = 0; index < dataRows; index++)
        {
            var number = start + index + 1;
            var fields = ParseLine(lines[start + index]);
            if (fields.Length != 3)
                throw new RequestError($"Строка {number}: ожидаются три колонки timestamp,turnstile,card.");
            if (!DateTimeOffset.TryParse(fields[0], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var moment) ||
                moment.Year is < 2000 or > 2100)
                throw new RequestError($"Строка {number}: укажите timestamp в ISO 8601 с зоной или UTC.");
            if (fields[1].Length is < 1 or > 120 || fields[1].Any(char.IsControl))
                throw new RequestError($"Строка {number}: турникет должен быть от 1 до 120 символов без управляющих.");
            if (fields[2].Length is < 1 or > 64 || fields[2].Any(char.IsControl))
                throw new RequestError($"Строка {number}: карта должна быть от 1 до 64 символов без управляющих.");
            times[index] = moment.UtcDateTime;
            turnstiles[index] = fields[1];
            cards[index] = fields[2];
        }
        var actor = Accounts.Actor(http);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var accounts = new string[dataRows];
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var command = Store.Command(db, """
            SELECT lower(pass_number), username FROM users
            WHERE pass_number <> '' AND lower(pass_number) = ANY($1::text[])
            """, (object)cards.Select(card => card.ToLowerInvariant()).Distinct().ToArray()))
        await using (var rows = await command.ExecuteReaderAsync(http.RequestAborted))
        {
            while (await rows.ReadAsync(http.RequestAborted))
                known[rows.GetString(0)] = rows.GetString(1);
        }
        for (var index = 0; index < dataRows; index++)
            accounts[index] = known.GetValueOrDefault(cards[index].ToLowerInvariant()) ?? "";
        var stats = await Store.Json(db, """
            WITH inserted AS (
                INSERT INTO skud_events(id,occurred_at,turnstile,card,account_name,imported_by)
                SELECT gen_random_uuid(), t, ts, c, a, $5
                FROM unnest($1::timestamptz[],$2::text[],$3::text[],$4::text[]) AS x(t,ts,c,a)
                ON CONFLICT (occurred_at,turnstile,card) DO NOTHING
                RETURNING account_name)
            SELECT jsonb_build_object('imported',count(*)::int,
              'matched',count(*) FILTER (WHERE account_name<>'')::int)::text FROM inserted
            """, times, turnstiles, cards, accounts, actor);
        var imported = stats.GetProperty("imported").GetInt32();
        var matched = stats.GetProperty("matched").GetInt32();
        await Store.Audit(db, actor, "import_skud_csv", $"{dataRows}:{imported}:{matched}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(new { rows = dataRows, imported, duplicates = dataRows - imported, matched });
    }

    private static async Task<IResult> List(HttpContext http, Store store, string? q, int? limit)
    {
        var search = Store.Require(q, "Поиск", 120, 0).Trim();
        var take = limit ?? 100;
        if (take is < 1 or > 500)
            throw new RequestError("Укажите limit от 1 до 500.");
        var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(await Store.Json(db, """
            WITH filtered AS MATERIALIZED (
                SELECT * FROM skud_events
                WHERE $1 = '' OR turnstile ILIKE $2 ESCAPE '\' OR card ILIKE $2 ESCAPE '\' OR account_name ILIKE $2 ESCAPE '\'
            ), totals AS (
                SELECT count(*)::bigint AS total, count(*) FILTER (WHERE account_name <> '')::bigint AS matched FROM filtered
            )
            SELECT jsonb_build_object('total',(SELECT total FROM totals),'matched',(SELECT matched FROM totals),
              'items',coalesce((SELECT jsonb_agg(jsonb_build_object('id',id,'occurredAt',occurred_at,
                'turnstile',turnstile,'card',card,'accountName',account_name,'importedBy',imported_by,
                'createdAt',created_at) ORDER BY occurred_at DESC,id DESC)
                FROM (SELECT * FROM filtered ORDER BY occurred_at DESC,id DESC LIMIT $3) x),'[]'))::text
            """, search, pattern, take));
    }

    private static string[] ParseLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quoted)
            {
                if (character == '"')
                {
                    if (index + 1 < line.Length && line[index + 1] == '"')
                    {
                        current.Append('"');
                        index++;
                    }
                    else quoted = false;
                }
                else current.Append(character);
            }
            else if (character == '"' && current.Length == 0) quoted = true;
            else if (character == ',')
            {
                fields.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(character);
        }
        if (quoted)
            throw new RequestError("Незакрытая кавычка в CSV.");
        fields.Add(current.ToString().Trim());
        return fields.ToArray();
    }

    internal sealed record SkudImportInput(string? Content);
}
