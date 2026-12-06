using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using OtpNet;

internal static class Accounts
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/session", Session);
        api.MapPost("/setup", Setup).RequireRateLimiting("auth");
        api.MapPost("/login", Login).RequireRateLimiting("auth");
        api.MapPost("/logout", Logout).RequireAuthorization();
        api.MapGet("/users", Users).RequireAuthorization("owner");
        api.MapPost("/users", CreateUser).RequireAuthorization("owner");
        api.MapPost("/users/{id:guid}/disable", Disable).RequireAuthorization("owner");
    }

    private static async Task<IResult> Session(HttpContext http, Store store)
    {
        await using var db = await store.Open();
        var organization = await Store.Scalar<string>(db, "SELECT organization FROM settings WHERE singleton");
        var user = http.User;
        return Results.Ok(new
        {
            setupRequired = organization is null,
            authenticated = user.Identity?.IsAuthenticated == true,
            username = user.Identity?.Name,
            role = user.FindFirstValue(ClaimTypes.Role),
            organization
        });
    }

    private static async Task<IResult> Setup(SetupInput input, Store store, Secrets secrets, PasswordHasher<string> hashes)
    {
        var token = Store.Setting("DLP_BOOTSTRAP_TOKEN");
        if (token.Length < 32)
            throw new RequestError("Первоначальная настройка недоступна. Проверьте конфигурацию установки.", 503);
        if (string.IsNullOrEmpty(input.Token) || input.Token.Length > 256 || !Secrets.EqualsToken(token, input.Token))
            throw new RequestError("Неверный код первоначальной настройки.", 403);

        var username = Store.Username(input.Username);
        var organization = Store.Require(input.Organization, "Организация", 120);
        var password = Password(input.Password);
        var origin = Store.Setting("DLP_PUBLIC_ORIGIN");
        // The installer fixes the binding. A different public origin in the browser is just a display setting.
        if (origin.Length > 0)
            origin = Store.Origin(origin);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "INSERT INTO settings (organization,public_origin) VALUES ($1,$2) ON CONFLICT DO NOTHING",
                organization, origin) == 0)
            throw new RequestError("Первоначальная настройка уже выполнена.", 409);

        var result = await InsertUser(db, secrets, hashes, username, password, "owner");
        await Store.Audit(db, username, "setup", username);
        await tx.CommitAsync();
        return Results.Ok(result);
    }

    private static async Task<IResult> Login(LoginInput input, HttpContext http, Store store, Secrets secrets,
        PasswordHasher<string> hashes)
    {
        var username = Store.Username(input.Username);
        if (input.Password is not { Length: >= 12 and <= 256 } || input.Code is not { Length: 6 } ||
            input.Code.Any(ch => ch is < '0' or > '9'))
            throw InvalidLogin();

        await using var db = await store.Open();
        Guid id;
        string role;
        string hash;
        byte[] encrypted;
        await using (var command = Store.Command(db,
            "SELECT id,role,password_hash,totp FROM users WHERE username=$1 AND active", username))
        await using (var rows = await command.ExecuteReaderAsync())
        {
            if (!await rows.ReadAsync())
            {
                // Use the password hasher on misses to reduce username enumeration by timing differences.
                _ = hashes.HashPassword(username, input.Password);
                throw InvalidLogin();
            }
            id = rows.GetGuid(0);
            role = rows.GetString(1);
            hash = rows.GetString(2);
            encrypted = rows.GetFieldValue<byte[]>(3);
        }

        if (hashes.VerifyHashedPassword(username, hash, input.Password) == PasswordVerificationResult.Failed)
            throw InvalidLogin();
        var seed = secrets.Unprotect(encrypted, $"totp:{id}");
        try
        {
            var totp = new Totp(seed);
            if (!totp.VerifyTotp(input.Code, out var step, new VerificationWindow(1, 1)))
                throw InvalidLogin();
            await using var tx = await db.BeginTransactionAsync();
            if (await Store.Execute(db,
                    "UPDATE users SET last_totp_step=$2 WHERE id=$1 AND active AND last_totp_step<$2", id, step) != 1)
                throw InvalidLogin();
            await Store.Audit(db, username, "login", username);
            await tx.CommitAsync();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, id.ToString()),
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role)
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.Ok(new { username, role });
    }

    private static async Task<IResult> Logout(HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await Store.Audit(db, Actor(http), "logout", Actor(http));
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    private static async Task<IResult> Users(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY x->>'username'),'[]')::text
            FROM (SELECT jsonb_build_object('id',id,'username',username,'role',role,'active',active,
                  'createdAt',created_at) x FROM users) u
            """));
    }

    private static async Task<IResult> CreateUser(UserInput input, HttpContext http, Store store,
        Secrets secrets, PasswordHasher<string> hashes)
    {
        var name = Store.Username(input.Username);
        var role = Store.EnumValue(input.Role, "Роль", "admin", "analyst");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var result = await InsertUser(db, secrets, hashes, name, Password(input.Password), role);
        await Store.Audit(db, Actor(http), "create_user", name);
        await tx.CommitAsync();
        return Results.Ok(result);
    }

    private static async Task<IResult> Disable(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var name = await Store.Scalar<string>(db, """
            UPDATE users SET active=false WHERE id=$1 AND role<>'owner' AND active RETURNING username
            """, id);
        if (name is null)
            throw new RequestError("Действующая учётная запись не найдена или защищена.", 404);
        await Store.Audit(db, Actor(http), "disable_user", name);
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<object> InsertUser(NpgsqlConnection db, Secrets secrets, PasswordHasher<string> hashes,
        string username, string password, string role)
    {
        var id = Guid.NewGuid();
        var seed = RandomNumberGenerator.GetBytes(20);
        try
        {
            var inserted = await Store.Execute(db, """
                INSERT INTO users (id,username,password_hash,role,totp) VALUES ($1,$2,$3,$4,$5)
                ON CONFLICT (username) DO NOTHING
                """, id, username, hashes.HashPassword(username, password), role, secrets.Protect(seed, $"totp:{id}"));
            if (inserted != 1)
                throw new RequestError("Такое имя пользователя уже существует.", 409);
            var value = Base32Encoding.ToString(seed);
            return new
            {
                username, role,
                totpSecret = value,
                otpauthUri = $"otpauth://totp/DLPsimple:{Uri.EscapeDataString(username)}?secret={value}&issuer=DLPsimple"
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    internal static string Actor(HttpContext http) => http.User.Identity!.Name!;
    internal static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static string Password(string? raw)
        => raw is { Length: >= 12 and <= 256 } && !raw.All(char.IsWhiteSpace)
            ? raw : throw new RequestError("Пароль должен содержать от 12 до 256 символов.");
    private static RequestError InvalidLogin() => new("Неверные учётные данные или код уже использован.", 401);

    internal sealed record SetupInput(string? Token, string? Organization, string? Username, string? Password);
    internal sealed record LoginInput(string? Username, string? Password, string? Code);
    internal sealed record UserInput(string? Username, string? Password, string? Role);
}
