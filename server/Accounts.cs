using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using OtpNet;

internal static class Accounts
{
    private const string AuthVersionClaim = "dlp:auth-version";

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/session", Session);
        api.MapPost("/setup", Setup).RequireRateLimiting("auth");
        api.MapPost("/login", Login).RequireRateLimiting("auth");
        api.MapPost("/logout", Logout).RequireAuthorization();
        api.MapGet("/users", Users).RequireAuthorization("owner");
        api.MapPost("/users", CreateUser).RequireAuthorization("owner");
        api.MapPost("/users/directory", CreateDirectoryUser).RequireAuthorization("owner");
        api.MapPatch("/users/{id:guid}", UpdateUser).RequireAuthorization("owner");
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
        try
        {
            return await Authenticate(input, http, store, secrets, hashes);
        }
        catch (RequestError error) when (error.Status == 401)
        {
            // Unverified login fields may themselves contain credentials.
            await using var db = await store.Open();
            await Store.Audit(db, "anonymous", "login_failed", http.TraceIdentifier);
            throw;
        }
    }

    private static async Task<IResult> Authenticate(LoginInput input, HttpContext http, Store store, Secrets secrets,
        PasswordHasher<string> hashes)
    {
        var username = Store.Username(input.Username);
        if (input.Password is not { Length: > 0 and <= 256 } || input.Code is not { Length: 6 } ||
            input.Code.Any(ch => ch is < '0' or > '9'))
            throw InvalidLogin();

        var token = http.RequestAborted;
        LoginCandidate candidate;
        await using (var read = await store.Open(token))
        await using (var command = Store.Command(read, """
            SELECT u.id,u.role,u.password_hash,u.totp,u.auth_version,u.last_totp_step,l.integration_id,l.external_id
            FROM users u LEFT JOIN directory_user_links l ON l.user_id=u.id WHERE u.username=$1 AND u.active
            """, username))
        await using (var rows = await command.ExecuteReaderAsync(token))
        {
            if (!await rows.ReadAsync(token))
            {
                _ = hashes.HashPassword(username, input.Password);
                throw InvalidLogin();
            }
            candidate = new LoginCandidate(rows.GetGuid(0), rows.GetString(1), rows.GetString(2),
                rows.GetFieldValue<byte[]>(3), rows.GetInt64(4), rows.GetInt64(5),
                rows.IsDBNull(6) ? null : rows.GetGuid(6), rows.IsDBNull(7) ? null : rows.GetGuid(7));
        }

        var id = candidate.Id;
        var role = candidate.Role;
        if (candidate.ProfileId is null && (input.Password.Length < 12 ||
            hashes.VerifyHashedPassword(username, candidate.Hash, input.Password) == PasswordVerificationResult.Failed))
            throw InvalidLogin();

        long step;
        var seed = secrets.Unprotect(candidate.Totp, $"totp:{id}");
        try
        {
            var totp = new Totp(seed);
            if (!totp.VerifyTotp(input.Code, out step, new VerificationWindow(1, 1)) || step <= candidate.LastStep)
                throw InvalidLogin();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        if (candidate.ProfileId is Guid profile)
        {
            if (candidate.Role == "owner" || candidate.ExternalId is not Guid externalId)
                throw InvalidLogin();
            role = await DirectoryProfiles.AuthenticateAlias(store, secrets, profile, externalId, input.Password, token)
                ?? throw InvalidLogin();
        }

        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var authVersion = await Store.Scalar<long?>(db, """
            UPDATE users SET last_totp_step=$2,role=$4,auth_version=auth_version+CASE WHEN role<>$4 THEN 1 ELSE 0 END
            WHERE id=$1 AND active AND last_totp_step<$2 AND auth_version=$3 RETURNING auth_version
            """, id, step, candidate.Version, role) ?? throw InvalidLogin();
        await Store.Audit(db, username, candidate.ProfileId is null ? "login" : "login_directory", username);
        await tx.CommitAsync(token);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, id.ToString()),
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role),
            new Claim(AuthVersionClaim, authVersion.ToString(CultureInfo.InvariantCulture))
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.Ok(new { username, role });
    }

    internal static async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        if (!Guid.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            context.RejectPrincipal();
            return;
        }

        var store = context.HttpContext.RequestServices.GetRequiredService<Store>();
        await using var db = await store.Open(context.HttpContext.RequestAborted);
        var state = await Store.Scalar<string>(db,
            "SELECT role || ':' || auth_version::text FROM users WHERE id=$1 AND active", id);
        var role = principal!.FindFirstValue(ClaimTypes.Role);
        var version = principal.FindFirstValue(AuthVersionClaim) ?? "0";
        if (!string.Equals(state, $"{role}:{version}", StringComparison.Ordinal))
            context.RejectPrincipal();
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
            FROM (SELECT jsonb_build_object('id',u.id,'username',u.username,'role',u.role,'active',u.active,
                  'passNumber',u.pass_number,'createdAt',u.created_at,'directory',l.user_id IS NOT NULL) x
              FROM users u LEFT JOIN directory_user_links l ON l.user_id=u.id) u
            """));
    }

    private static async Task<IResult> CreateUser(UserInput input, HttpContext http, Store store,
        Secrets secrets, PasswordHasher<string> hashes)
    {
        var name = Store.Username(input.Username);
        var role = Store.EnumValue(input.Role, "Роль", "admin", "analyst");
        var passNumber = NormalizePassNumber(input.PassNumber);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (passNumber.Length > 0 && await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM users WHERE lower(pass_number)=lower($1))", passNumber))
            throw new RequestError("Пропуск СКУД уже назначен другому пользователю.", 409);
        var result = await InsertUser(db, secrets, hashes, name, Password(input.Password), role, passNumber);
        await Store.Audit(db, Actor(http), "create_user", name);
        await tx.CommitAsync();
        return Results.Ok(result);
    }

    private static async Task<IResult> CreateDirectoryUser(DirectoryUserInput input, HttpContext http, Store store,
        Secrets secrets, PasswordHasher<string> hashes)
    {
        var name = Store.Username(input.Username);
        if (input.ProfileId == Guid.Empty || input.ExternalId == Guid.Empty)
            throw new RequestError("Выберите профиль и пользователя из снимка каталога.");
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var result = await InsertUser(db, secrets, hashes, name, Secrets.NewToken(), "analyst");
        var user = await Store.Scalar<Guid>(db, "SELECT id FROM users WHERE username=$1", name);
        await DirectoryProfiles.LinkAlias(db, secrets, input.ProfileId, input.ExternalId, user);
        await Store.Audit(db, Actor(http), "create_directory_user", name);
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(result);
    }

    private static async Task<IResult> Disable(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var name = await Store.Scalar<string>(db, """
            UPDATE users SET active=false,auth_version=auth_version+1
            WHERE id=$1 AND role<>'owner' AND active RETURNING username
            """, id);
        if (name is null)
            throw new RequestError("Действующая учётная запись не найдена или защищена.", 404);
        await Store.Audit(db, Actor(http), "disable_user", name);
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateUser(Guid id, UserUpdateInput input, HttpContext http, Store store)
    {
        if (input.Role is null && input.Active is null && input.PassNumber is null)
            throw new RequestError("Укажите роль, состояние доступа или пропуск СКУД.");
        var role = input.Role is null ? null : Store.EnumValue(input.Role, "Роль", "admin", "analyst");
        var passNumber = input.PassNumber is null ? null : NormalizePassNumber(input.PassNumber);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (role is not null && await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM directory_user_links WHERE user_id=$1)", id))
            throw new RequestError("Роль пользователя каталога определяется действующими группами.");
        if (passNumber is { Length: > 0 } && await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM users WHERE id<>$1 AND lower(pass_number)=lower($2))", id, passNumber))
            throw new RequestError("Пропуск СКУД уже назначен другому пользователю.", 409);
        var name = await Store.Scalar<string>(db, """
            UPDATE users
            SET role=coalesce($2::text,role),active=coalesce($3::boolean,active),
                pass_number=coalesce($4::text,pass_number),
                auth_version=auth_version+CASE WHEN role IS DISTINCT FROM coalesce($2::text,role)
                  OR active IS DISTINCT FROM coalesce($3::boolean,active) THEN 1 ELSE 0 END
            WHERE id=$1 AND role<>'owner'
              AND (role IS DISTINCT FROM coalesce($2::text,role) OR active IS DISTINCT FROM coalesce($3::boolean,active)
                OR pass_number IS DISTINCT FROM coalesce($4::text,pass_number))
            RETURNING username
            """, id, role, input.Active, passNumber);
        if (name is null)
        {
            if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM users WHERE id=$1 AND role<>'owner')", id))
                throw new RequestError("Учётная запись не найдена или защищена.", 404);
        }
        else
        {
            await Store.Audit(db, Actor(http), "update_user", name);
        }
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<object> InsertUser(NpgsqlConnection db, Secrets secrets, PasswordHasher<string> hashes,
        string username, string password, string role, string passNumber = "")
    {
        var id = Guid.NewGuid();
        var seed = RandomNumberGenerator.GetBytes(20);
        try
        {
            var inserted = await Store.Execute(db, """
                INSERT INTO users (id,username,password_hash,role,totp,pass_number) VALUES ($1,$2,$3,$4,$5,$6)
                ON CONFLICT (username) DO NOTHING
                """, id, username, hashes.HashPassword(username, password), role, secrets.Protect(seed, $"totp:{id}"),
                passNumber);
            if (inserted != 1)
                throw new RequestError("Такое имя пользователя уже существует.", 409);
            var value = Base32Encoding.ToString(seed);
            return new
            {
                username, role, passNumber,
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
    private static string NormalizePassNumber(string? raw)
    {
        var value = (raw ?? "").Trim().ToUpperInvariant();
        if (value.Length == 0) return "";
        if (value.Length > 64 || !value.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            throw new RequestError("Пропуск СКУД: от 1 до 64 букв, цифр или символов ._-");
        return value;
    }

    internal sealed record SetupInput(string? Token, string? Organization, string? Username, string? Password);
    internal sealed record LoginInput(string? Username, string? Password, string? Code);
    internal sealed record UserInput(string? Username, string? Password, string? Role, string? PassNumber = null);
    internal sealed record UserUpdateInput(string? Role, bool? Active, string? PassNumber = null);
    internal sealed record DirectoryUserInput(string? Username, Guid ProfileId, Guid ExternalId);
    private sealed record LoginCandidate(Guid Id, string Role, string Hash, byte[] Totp, long Version, long LastStep,
        Guid? ProfileId, Guid? ExternalId);
}
