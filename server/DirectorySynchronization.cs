using System.DirectoryServices.Protocols;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;

internal static partial class DirectoryProfiles
{
    private const int SnapshotLimit = 250;

    private static async Task<IResult> ReadSnapshot(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        _ = await Load(db, secrets, id);
        await Store.Audit(db, Accounts.Actor(http), "view_directory_snapshot", id.ToString());
        return Results.Ok(await Snapshot(db, secrets, id));
    }

    private static async Task<IResult> Synchronize(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        var started = DateTime.UtcNow;
        DirectorySettings profile;
        await using (var db = await store.Open(token))
        {
            profile = await Load(db, secrets, id);
            await Store.Audit(db, Accounts.Actor(http), "start_directory_sync", id.ToString());
        }
        SnapshotDirectory snapshot;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(18));
        try
        {
            var uri = Integrations.Endpoint(profile.Endpoint, "ldaps");
            await Integrations.ValidateHost(uri, limit.Token);
            snapshot = await Connect(uri, profile.Details, connection =>
                new SnapshotDirectory(
                    SnapshotEntries(connection, profile.Details.Scope, PeopleFilter),
                    SnapshotEntries(connection, profile.Details.Scope, GroupsFilter)), limit.Token);
        }
        catch (Exception ex) when (ex is LdapProbeFailure or RequestError or LdapException or DirectoryOperationException
            or SocketException or IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            await using var db = await store.Open(token);
            await Store.Execute(db, """
                UPDATE integration_settings SET last_flow_at=now(),last_flow_status='error',last_flow_operation='directory_sync'
                WHERE id=$1 AND configuration=$2 AND (last_flow_at IS NULL OR last_flow_at <= $3)
                """, id, profile.Configuration, started);
            throw ex switch
            {
                RequestError error => error,
                LdapProbeFailure failure => new RequestError(failure.Message, 422),
                OperationCanceledException => new RequestError("Каталог не ответил вовремя. Предыдущий снимок сохранён.", 504),
                _ => new RequestError("Каталог не подтвердил полный снимок. Проверьте TLS, базу и права чтения.", 502),
            };
        }

        await using var write = await store.Open(token);
        await using var transaction = await write.BeginTransactionAsync(token);
        var current = await Load(write, secrets, id, editing: true);
        var previous = await Snapshot(write, secrets, id);
        if (!current.Configuration.AsSpan().SequenceEqual(profile.Configuration) || previous.SynchronizedAt > started)
            throw new RequestError("Профиль или снимок изменились во время чтения. Повторите синхронизацию.", 409);

        var assigned = previous.Groups.Where(group => group.Role is not null).ToDictionary(group => group.Id, group => group.Role);
        var groups = snapshot.Groups.Select(group => group with { Role = assigned.GetValueOrDefault(group.Id) }).ToArray();
        var at = await Store.Scalar<DateTime>(write, "SELECT now()");
        var state = snapshot with { Groups = groups };
        await Store.Execute(write, """
            INSERT INTO directory_snapshots(integration_id,synchronized_at,state_protected) VALUES($1,$2,$3)
            ON CONFLICT(integration_id) DO UPDATE SET synchronized_at=excluded.synchronized_at,
                state_protected=excluded.state_protected
            """, id, at, SealSnapshot(secrets, id, state));
        await Store.Execute(write, """
            UPDATE integration_settings SET last_flow_at=$2,last_flow_status='ok',last_flow_operation='directory_sync'
            WHERE id=$1 AND (last_flow_at IS NULL OR last_flow_at <= $3)
            """, id, at, started);
        await InvalidateAliases(write, id);
        await Store.Audit(write, Accounts.Actor(http), "synchronize_directory", id.ToString());
        await transaction.CommitAsync(token);
        return Results.Ok(new DirectorySnapshot(at, state.Users, state.Groups));
    }

    private static Entry[] SnapshotEntries(LdapConnection connection, string scope, string filter)
    {
        var request = new SearchRequest(scope, filter, SearchScope.Subtree,
            "objectGUID", "entryUUID", "cn", "displayName", "userPrincipalName", "sAMAccountName", "uid")
        {
            SizeLimit = SnapshotLimit + 1,
            TimeLimit = TimeSpan.FromSeconds(5),
            Aliases = DereferenceAlias.Never,
        };
        SearchResponse result;
        try { result = (SearchResponse)connection.SendRequest(request, LdapTimeout); }
        catch (DirectoryOperationException ex) when (ex.Response?.ResultCode is ResultCode.SizeLimitExceeded or ResultCode.AdminLimitExceeded)
        {
            throw new RequestError("Каталог превысил предел чтения. Сузьте Base DN. Предыдущий снимок сохранён.", 413);
        }
        if (result.Entries.Count > SnapshotLimit)
            throw new RequestError("Снимок поддерживает до 250 пользователей и 250 групп. Сузьте Base DN.", 413);
        if (result.References.Count != 0)
            throw new RequestError("Каталог вернул ссылки на другие области. Укажите точный локальный Base DN.", 422);

        var entries = new List<Entry>();
        var ids = new HashSet<Guid>();
        foreach (SearchResultEntry item in result.Entries)
        {
            var id = ExternalId(item);
            var name = First(item, "displayName", "cn");
            var dn = Safe(item.DistinguishedName, 1024);
            if (id == Guid.Empty || !ids.Add(id) || name.Length == 0 || dn.Length == 0)
                throw new RequestError("В части записей каталога нет однозначного ID, имени или DN. Предыдущий снимок сохранён.", 422);
            entries.Add(new Entry(id, name, First(item, "sAMAccountName", "userPrincipalName", "uid"), dn, null));
        }
        return entries.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id).ToArray();
    }

    private static Guid ExternalId(SearchResultEntry entry)
    {
        if (entry.Attributes["objectGUID"] is { Count: 1 } attribute)
        {
            var raw = attribute.GetValues(typeof(byte[]));
            if (raw[0] is byte[] { Length: 16 } bytes)
                return new Guid(bytes);
            return Guid.Empty;
        }
        return Guid.TryParseExact(First(entry, "entryUUID"), "D", out var id) ? id : Guid.Empty;
    }

    private static async Task<IResult> UpdateRole(Guid id, Guid groupId, DirectoryRoleInput input, HttpContext http,
        Store store, Secrets secrets)
    {
        if (input.Role is null)
            throw new RequestError("Укажите роль admin, analyst или пустую строку для снятия сопоставления.");
        var role = input.Role.Length == 0 ? null : Store.EnumValue(input.Role, "Роль группы", "admin", "analyst");
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        _ = await Load(db, secrets, id, editing: true);
        var snapshot = await Snapshot(db, secrets, id);
        var group = snapshot.Groups.SingleOrDefault(item => item.Id == groupId);
        if (group is null)
            throw new RequestError("Группа отсутствует в текущем снимке этого профиля.", 404);
        if (string.Equals(group.Role, role, StringComparison.Ordinal))
            return Results.NoContent();
        var groups = snapshot.Groups.Select(item => item.Id == groupId ? item with { Role = role } : item).ToArray();
        await Store.Execute(db, "UPDATE directory_snapshots SET state_protected=$2 WHERE integration_id=$1",
            id, SealSnapshot(secrets, id, new SnapshotDirectory(snapshot.Users, groups)));
        await InvalidateAliases(db, id);
        await Store.Audit(db, Accounts.Actor(http), "map_directory_group", $"{id}:{groupId}:{role ?? "none"}");
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    private static async Task<DirectorySnapshot> Snapshot(NpgsqlConnection db, Secrets secrets, Guid id)
    {
        await using var statement = Store.Command(db,
            "SELECT synchronized_at,state_protected FROM directory_snapshots WHERE integration_id=$1", id);
        await using var row = await statement.ExecuteReaderAsync();
        if (!await row.ReadAsync())
            return new DirectorySnapshot(null, [], []);
        var state = JsonSerializer.Deserialize<SnapshotDirectory>(
            secrets.Unprotect(row.GetFieldValue<byte[]>(1), $"directory-snapshot:{id}"))!;
        return new DirectorySnapshot(row.GetDateTime(0), state.Users, state.Groups);
    }
    private static byte[] SealSnapshot(Secrets secrets, Guid id, SnapshotDirectory snapshot) =>
        secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(snapshot), $"directory-snapshot:{id}");

    internal sealed record DirectoryRoleInput(string? Role);
    private sealed record DirectorySnapshot(DateTime? SynchronizedAt, Entry[] Users, Entry[] Groups);
    private sealed record SnapshotDirectory(Entry[] Users, Entry[] Groups);
    private sealed record Entry(Guid Id, string Name, string Login, string Dn, string? Role);
}
