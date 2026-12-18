using System.Security.Cryptography;
using System.Text.Json;

internal static class Configuration
{
    private static ReadOnlySpan<byte> Magic => "DLPcfg1"u8;
    private const int HeaderSize = 51;
    private const int Maximum = 1024 * 1024;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/configuration/export", Export).RequireAuthorization("owner");
        api.MapPost("/configuration/import", Import).RequireAuthorization("owner");
    }

    private static async Task<IResult> Export(ExportInput input, HttpContext http, Store store)
    {
        var passphrase = Passphrase(input.Passphrase);
        await using var db = await store.Open();
        var settings = await Administration.GetSettings(db);
        var policies = await Administration.CurrentPolicies(db);
        if (policies.GetArrayLength() > 100)
            throw new RequestError("Установка содержит более 100 областей политик. Используйте полную резервную копию.", 413);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { settings, policies }, JsonSerializerOptions.Web);
        if (plain.Length > Maximum - HeaderSize)
            throw new RequestError("Объём переносимой конфигурации превышает предел.", 413);
        var ciphertext = Encrypt(plain, passphrase);
        await Store.Audit(db, Accounts.Actor(http), "export_configuration", "settings_and_policies");
        return Results.File(ciphertext, "application/octet-stream", "dlpsimple-configuration.dlpcfg");
    }

    private static async Task<IResult> Import(ImportInput input, HttpContext http, Store store)
    {
        var passphrase = Passphrase(input.Passphrase);
        Document document;
        try
        {
            if (input.Content is not { Length: > 0 and <= 1_398_104 })
                throw new RequestError("Некорректный архив конфигурации.");
            var encoded = Convert.FromBase64String(input.Content);
            if (encoded.Length is <= HeaderSize or > Maximum || !encoded.AsSpan(0, 7).SequenceEqual(Magic))
                throw new RequestError("Неизвестный формат конфигурации.");
            var decoded = Decrypt(encoded, passphrase);
            document = JsonSerializer.Deserialize<Document>(decoded, JsonSerializerOptions.Web)
                ?? throw new RequestError("Конфигурация пуста.");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            throw new RequestError("Парольная фраза неверна или архив повреждён.");
        }
        if (document.Settings is null || document.Policies is not { Length: >= 1 and <= 100 } ||
            document.Settings.RetentionDays is < 1 or > 3650 || document.Policies.Any(x => x is null))
            throw new RequestError("Документ не содержит необходимых настроек.");
        var screenshotRetention = document.Settings.ScreenshotRetentionDays ?? document.Settings.RetentionDays;
        if (screenshotRetention is < 1 or > 3650)
            throw new RequestError("Архив содержит недопустимый срок хранения снимков экрана.");
        var aiRetention = document.Settings.AiRetentionDays ?? document.Settings.RetentionDays;
        if (aiRetention is < 1 or > 3650)
            throw new RequestError("Архив содержит недопустимый срок хранения данных контроля ИИ.");
        var organization = Store.Require(document.Settings.Organization, "Организация", 120);
        var timezone = Store.Require(document.Settings.Timezone, "Часовой пояс", 100);
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(timezone); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new RequestError("Архив содержит неподдерживаемый часовой пояс."); }
        var clauses = document.Policies.Select(Administration.ValidatePolicy).ToArray();
        if (clauses.DistinctBy(x => x.Group).Count() != clauses.Length)
            throw new RequestError("Архив содержит повторяющиеся группы.");
        var actor = Accounts.Actor(http);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185742)");
        await Store.Execute(db, """
            UPDATE settings SET organization=$1,timezone=$2,retention_days=$3,screenshot_retention_days=$4,
                ai_retention_days=$5,api_enabled=COALESCE($6,api_enabled) WHERE singleton
            """, organization, timezone, document.Settings.RetentionDays, screenshotRetention, aiRetention,
            document.Settings.ApiEnabled);
        foreach (var policy in clauses)
            _ = await Administration.InsertPolicy(db, policy, actor);
        await Store.Audit(db, actor, "import_configuration", "settings_and_policies");
        await tx.CommitAsync();
        return Results.Ok(new { policies = clauses.Length, organization, timezone });
    }

    private static byte[] Encrypt(byte[] plain, string passphrase)
    {
        var output = new byte[HeaderSize + plain.Length];
        Magic.CopyTo(output);
        var salt = output.AsSpan(7, 16);
        RandomNumberGenerator.Fill(salt);
        var nonce = output.AsSpan(23, 12);
        RandomNumberGenerator.Fill(nonce);
        var key = Derive(passphrase, salt);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, output.AsSpan(HeaderSize), output.AsSpan(35, 16), Magic);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        return output;
    }

    private static byte[] Decrypt(byte[] encoded, string passphrase)
    {
        var key = Derive(passphrase, encoded.AsSpan(7, 16));
        var plain = new byte[encoded.Length - HeaderSize];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(encoded.AsSpan(23, 12), encoded.AsSpan(HeaderSize), encoded.AsSpan(35, 16), plain, Magic);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        return plain;
    }

    private static byte[] Derive(string passphrase, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, 310_000, HashAlgorithmName.SHA256, 32);

    private static string Passphrase(string? phrase) =>
        phrase is { Length: >= 16 and <= 256 } && !phrase.All(char.IsWhiteSpace)
            ? phrase : throw new RequestError("Парольная фраза должна содержать от 16 до 256 символов.");

    internal sealed record ExportInput(string? Passphrase);
    internal sealed record ImportInput(string? Passphrase, string? Content);
    private sealed record Document(Administration.SettingInput Settings, Administration.PolicyInput[] Policies);
}
