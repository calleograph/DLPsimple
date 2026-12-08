using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net.Sockets;
using Npgsql;

internal static partial class DirectoryProfiles
{
    internal static async Task LinkAlias(NpgsqlConnection db, Secrets secrets, Guid profileId, Guid externalId, Guid user)
    {
        _ = await Load(db, secrets, profileId, editing: true);
        var snapshot = await Snapshot(db, secrets, profileId);
        if (!snapshot.Users.Any(person => person.Id == externalId))
            throw new RequestError("Пользователь не найден в последнем снимке этого каталога.", 404);
        if (await Store.Execute(db, """
            INSERT INTO directory_user_links(user_id,integration_id,external_id) VALUES($1,$2,$3)
            ON CONFLICT(integration_id,external_id) DO NOTHING
            """, user, profileId, externalId) != 1)
            throw new RequestError("Для этой записи каталога уже создан псевдоним.", 409);
    }

    internal static Task InvalidateAliases(NpgsqlConnection db, Guid profileId) => Store.Execute(db, """
        UPDATE users SET auth_version=auth_version+1
        WHERE id IN (SELECT user_id FROM directory_user_links WHERE integration_id=$1)
        """, profileId);

    internal static async Task<string?> AuthenticateAlias(Store store, Secrets secrets, Guid profileId, Guid externalId,
        string password, CancellationToken token)
    {
        if (password.Contains('\0') || string.IsNullOrWhiteSpace(password))
            return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            DirectorySettings profile;
            DirectorySnapshot snapshot;
            await using (var db = await store.Open(limit.Token))
            {
                profile = await Load(db, secrets, profileId);
                snapshot = await Snapshot(db, secrets, profileId);
            }
            var groups = snapshot.Groups.Where(group => group.Role is not null).ToDictionary(group => group.Id, group => group.Role);
            if (groups.Count == 0 || !snapshot.Users.Any(person => person.Id == externalId))
                return null;

            var uri = Integrations.Endpoint(profile.Endpoint, "ldaps");
            await Integrations.ValidateHost(uri, limit.Token);
            var authorization = await Connect(uri, profile.Details,
                service => ResolveRole(service, profile.Details.Scope, externalId, groups), limit.Token);
            if (authorization is null)
                return null;

            var matches = await Connect(uri, profile.Details with { Username = authorization.Dn, Password = password },
                user =>
                {
                    var entries = FindExact(user, authorization.Dn, "(objectClass=*)", SearchScope.Base, IdAttributes, 2);
                    return entries.Count == 1 && ExternalId(entries[0]) == externalId;
                }, limit.Token);
            return matches ? authorization.Role : null;
        }
        catch (Exception ex) when (ex is LdapProbeFailure or RequestError or LdapException or DirectoryOperationException
            or SocketException or IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static readonly string[] IdAttributes = ["objectGUID", "entryUUID"];

    private static AuthorizedAlias? ResolveRole(LdapConnection service, string scope, Guid externalId,
        Dictionary<Guid, string?> groups)
    {
        var match = $"(&{PeopleFilter}{IdFilter(externalId)})";
        var users = FindExact(service, scope, match, SearchScope.Subtree, [.. IdAttributes, "userAccountControl"], 2);
        if (users.Count != 1 || ExternalId(users[0]) != externalId)
            return null;
        var accountControl = First(users[0], "userAccountControl");
        if (accountControl.Length > 0 &&
            (!int.TryParse(accountControl, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) || (flags & 2) != 0))
            return null;
        var dn = Safe(users[0].DistinguishedName, 1024);
        if (dn.Length == 0)
            return null;

        var escapedDn = EscapeFilter(dn);
        var mappedGroups = string.Concat(groups.Keys.Select(IdFilter));
        var filter = $"(&{GroupsFilter}(|{mappedGroups})(|(member={escapedDn})(uniqueMember={escapedDn})))";
        var roles = FindExact(service, scope, filter, SearchScope.Subtree, IdAttributes, groups.Count + 1)
            .Cast<SearchResultEntry>().Select(group => groups.GetValueOrDefault(ExternalId(group))).Distinct().ToArray();
        return roles is ["admin" or "analyst"] ? new AuthorizedAlias(dn, roles[0]!) : null;
    }

    private static SearchResultEntryCollection FindExact(LdapConnection connection, string scope, string filter,
        SearchScope range, string[] attributes, int size)
    {
        var request = new SearchRequest(scope, filter, range, attributes)
        {
            Aliases = DereferenceAlias.Never,
            SizeLimit = size,
            TimeLimit = TimeSpan.FromSeconds(5),
        };
        var response = (SearchResponse)connection.SendRequest(request, LdapTimeout);
        if (response.References.Count != 0 || response.Entries.Count >= size)
            throw new RequestError("Каталог не подтвердил точный результат.", 422);
        return response.Entries;
    }

    private static string IdFilter(Guid id) =>
        $"(|(objectGUID={string.Concat(id.ToByteArray().Select(value => $"\\{value:x2}"))})(entryUUID={id:D}))";

    private sealed record AuthorizedAlias(string Dn, string Role);
}
