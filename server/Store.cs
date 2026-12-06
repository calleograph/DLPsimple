using System.Data;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal sealed partial class Store(NpgsqlDataSource data)
{
    internal ValueTask<NpgsqlConnection> Open(CancellationToken ct = default) => data.OpenConnectionAsync(ct);

    internal async Task Migrate()
    {
        await using var connection = await Open();
        await using var transaction = await connection.BeginTransactionAsync();
        await Execute(connection, """
            SELECT pg_advisory_xact_lock(402185741);
            CREATE TABLE IF NOT EXISTS schema_versions (
                name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now()
            );
            """);
        var assembly = Assembly.GetExecutingAssembly();
        var resources = assembly.GetManifestResourceNames().Where(item => item.EndsWith(".sql")).Order().ToArray();
        if (await Scalar<bool>(connection, "SELECT EXISTS(SELECT 1 FROM schema_versions WHERE NOT name=ANY($1))",
            (object)resources))
            throw new InvalidOperationException("The database schema is newer than this server build.");
        foreach (var name in resources)
        {
            if (await Scalar<bool>(connection, "SELECT EXISTS(SELECT 1 FROM schema_versions WHERE name=$1)", name))
                continue;
            using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
            using var reader = new StreamReader(stream);
            await Execute(connection, await reader.ReadToEndAsync());
            await Execute(connection, "INSERT INTO schema_versions(name) VALUES ($1)", name);
        }
        await transaction.CommitAsync();
    }

    internal static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object?[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        return command;
    }

    internal static async Task<int> Execute(NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        return await command.ExecuteNonQueryAsync();
    }

    internal static async Task<T?> Scalar<T>(NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        return await command.ExecuteScalarAsync() is T value ? value : default;
    }

    internal static async Task<JsonElement> Json(NpgsqlConnection connection, string sql, params object?[] values)
    {
        var output = await Scalar<string>(connection, sql, values);
        using var document = JsonDocument.Parse(output ?? "null");
        return document.RootElement.Clone();
    }

    internal static Task Audit(NpgsqlConnection db, string actor, string verb, string target)
        => Execute(db, "INSERT INTO audit(actor,action,target) VALUES ($1,$2,$3)", actor, verb, target);

    internal static async Task<string?> SettingOrigin(NpgsqlConnection db)
        => await Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton");

    internal static string Require(string? value, string name, int maximum, int minimum = 1)
    {
        var normalized = value?.Trim() ?? "";
        if (normalized.Length < minimum || normalized.Length > maximum || normalized.Any(char.IsControl))
            throw new RequestError($"Поле «{name}» должно содержать от {minimum} до {maximum} символов.");
        return normalized;
    }

    internal static string Paragraph(string? value, string name, int maximum, int minimum = 0)
    {
        var normalized = value?.Trim() ?? "";
        if (normalized.Length < minimum || normalized.Length > maximum ||
            normalized.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')))
            throw new RequestError($"Недопустимый текст в поле «{name}».");
        return normalized;
    }

    internal static string EnumValue(string? value, string field, params string[] choices)
        => value is not null && choices.Contains(value) ? value : throw new RequestError($"Недопустимое значение поля «{field}».");

    internal static string Origin(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new RequestError("Введите HTTPS-адрес без пути и параметров.");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name + "_FILE") is { Length: > 0 } file
            ? File.ReadAllText(file, Encoding.UTF8).Trim()
            : Environment.GetEnvironmentVariable(name)?.Trim() ?? "";

    [GeneratedRegex(@"^[\p{L}\p{Nd}_.@-]{3,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();
    internal static string Username(string? raw)
    {
        var name = raw?.Trim().ToLowerInvariant() ?? "";
        if (!UsernamePattern().IsMatch(name))
            throw new RequestError("Имя пользователя должно содержать от 3 до 80 букв, цифр или знаков . _ @ -.");
        return name;
    }
}

internal sealed class RequestError(string message, int status = 400) : Exception(message)
{
    internal int Status { get; } = status;
}
