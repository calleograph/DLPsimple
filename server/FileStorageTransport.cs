using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

internal static partial class FileStorageTransport
{
    internal const int MaximumBytes = 8 * 1024 * 1024 + 29;
    private const int AtCurrentDirectory = -100;
    private const int NoLinks = 0x20000;
    private const int DirectoryFlag = 0x10000;
    private const int CloseOnExec = 0x80000;
    private const int NonBlocking = 0x800;
    private const int CreateExclusive = 0xc1;
    private const int Missing = 2;
    private const int Exists = 17;
    private const int InvalidArgument = 22;
    private const int NotImplemented = 38;
    private const int NotSupported = 95;
    private const uint OwnerOnly = 0x180;
    private const uint OwnerDirectory = 0x1c0;

    internal static string Normalize(string kind, string address)
    {
        if (kind == "smb")
        {
            var smb = ParseSmb(address);
            return $"smb://{smb.Host}/" + string.Join('/', smb.Parts.Select(Uri.EscapeDataString));
        }
        if (kind is not ("local" or "mounted"))
            throw new RequestError("Неизвестный тип файлового хранилища.");
        return string.Join('/', Segments(address));
    }

    internal static async Task Probe(FileStores.Profile profile, CancellationToken token)
    {
        var key = Guid.NewGuid();
        var value = "DLPsimple storage probe"u8.ToArray();
        await Put(profile, key, value, token);
        try
        {
            if (!(await Get(profile, key, token)).AsSpan().SequenceEqual(value))
                throw new RequestError("Хранилище вернуло изменённый пробный файл.", 409);
        }
        finally
        {
            await Delete(profile, key, CancellationToken.None);
        }
    }

    internal static async Task Put(FileStores.Profile profile, Guid key, byte[] encrypted, CancellationToken token)
    {
        if (encrypted.Length is 0 or > MaximumBytes)
            throw InvalidSize();
        var name = ObjectName(key);
        var temporary = $".{Guid.NewGuid():N}.partial";
        if (profile.Kind == "smb")
        {
            await WithSmb(profile, "записи", async (smb, work, ct) =>
            {
                await File.WriteAllBytesAsync(Path.Combine(work, "payload"), encrypted, ct);
                try
                {
                    await smb($"put payload {Remote(profile, temporary)}", false, ct);
                    await smb($"rename {Remote(profile, temporary)} {Remote(profile, name)}", false, ct);
                }
                catch (RequestError error) when (error.Message.Contains("учётные данные", StringComparison.Ordinal))
                {
                    throw;
                }
                catch
                {
                    await DeletePartial(smb, Remote(profile, temporary));
                    throw;
                }
                return Array.Empty<byte>();
            }, token);
            return;
        }

        using var directory = OpenProfileDirectory(profile, create: true)!;
        var fd = Descriptor(directory);
        try
        {
            using (var file = Open(fd, temporary, CloseOnExec | NoLinks | CreateExclusive, OwnerOnly))
            await using (var stream = new FileStream(file, FileAccess.Write))
            {
                await stream.WriteAsync(encrypted, token);
                stream.Flush(flushToDisk: true);
            }
            Publish(fd, temporary, name);
            if (profile.Kind == "local" && Sync(fd) != 0)
                throw StorageError(Marshal.GetLastPInvokeError());
        }
        catch (IOException)
        {
            throw new RequestError("Хранилище недоступно при записи файла.", 503);
        }
        finally
        {
            _ = UnlinkAt(fd, temporary, 0);
        }
    }

    internal static async Task<byte[]> Get(FileStores.Profile profile, Guid key, CancellationToken token)
    {
        var name = ObjectName(key);
        if (profile.Kind == "smb")
            return await WithSmb(profile, "чтения",
                (smb, _, ct) => smb($"get {Remote(profile, name)} -", true, ct), token);
        using var directory = OpenProfileDirectory(profile, create: false)!;
        using var file = Open(Descriptor(directory), name, CloseOnExec | NoLinks | NonBlocking);
        var attributes = Inspect(file);
        if ((attributes.Mode & 0xf000) != 0x8000 || attributes.Size is 0 or > MaximumBytes)
            throw InvalidSize();
        try
        {
            await using var stream = new FileStream(file, FileAccess.Read);
            return await ReadLimited(stream, MaximumBytes, token);
        }
        catch (IOException)
        {
            throw new RequestError("Хранилище недоступно при чтении файла.", 503);
        }
    }

    internal static async Task Delete(FileStores.Profile profile, Guid key, CancellationToken token)
    {
        var name = ObjectName(key);
        if (profile.Kind == "smb")
        {
            await WithSmb(profile, "удаления",
                (smb, _, ct) => smb($"del {Remote(profile, name)}", false, ct), token);
            return;
        }
        token.ThrowIfCancellationRequested();
        using var directory = OpenProfileDirectory(profile, create: false, missingOk: true);
        if (directory is null)
            return;
        var fd = Descriptor(directory);
        if (UnlinkAt(fd, name, 0) != 0 && Marshal.GetLastPInvokeError() != Missing)
            throw StorageError(Marshal.GetLastPInvokeError());
        if (profile.Kind == "local" && Sync(fd) != 0)
            throw StorageError(Marshal.GetLastPInvokeError());
    }

    private static SafeFileHandle? OpenProfileDirectory(FileStores.Profile profile, bool create, bool missingOk = false)
    {
        RequireLinux();
        var mounted = profile.Kind == "mounted";
        string root;
        if (mounted && profile.ShareId is Guid shareId)
        {
            var data = Store.Setting("DLP_DATA_DIR");
            root = Path.Combine(data.Length == 0 ? "/var/lib/dlpsimple" : data, "shares", shareId.ToString("D"));
        }
        else
            root = Store.Setting(mounted ? "DLP_FILE_STORAGE_MOUNT_PATH" : "DLP_FILE_STORAGE_ROOT");
        if (!mounted && root.Length == 0)
        {
            var data = Store.Setting("DLP_DATA_DIR");
            root = Path.Combine(data.Length == 0 ? "/var/lib/dlpsimple" : data, "file-stores");
        }
        if (!Path.IsPathFullyQualified(root) || Path.TrimEndingDirectorySeparator(root) == "/")
            throw new RequestError("Файловый каталог не настроен на Linux-хосте.", 503);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var directory = Open(AtCurrentDirectory, "/", CloseOnExec | DirectoryFlag | NoLinks);
        try
        {
            foreach (var segment in root.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Descend(ref directory, segment, create && !mounted, missingOk && !mounted))
                {
                    directory.Dispose();
                    return null;
                }
            }
            var mount = mounted ? VerifyMount(directory, root) : (ulong?)null;
            foreach (var segment in Segments(profile.Address))
            {
                if (!Descend(ref directory, segment, create, missingOk))
                {
                    directory.Dispose();
                    return null;
                }
                if (mount is not null && Inspect(directory).Mount != mount.Value)
                    throw new RequestError("Папка хранилища находится на другом томе.", 503);
            }
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static bool Descend(ref SafeFileHandle parent, string segment, bool create, bool missingOk)
    {
        var fd = Descriptor(parent);
        if (create && MkdirAt(fd, segment, OwnerDirectory) != 0 && Marshal.GetLastPInvokeError() != Exists)
            throw StorageError(Marshal.GetLastPInvokeError());
        var next = OpenAt(fd, segment, CloseOnExec | DirectoryFlag | NoLinks, 0);
        if (next.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            next.Dispose();
            if (missingOk && error == Missing)
                return false;
            throw StorageError(error);
        }
        parent.Dispose();
        parent = next;
        return true;
    }

    private static void Publish(int directory, string temporary, string target)
    {
        if (RenameAt2(directory, temporary, directory, target, 1) == 0)
            return;
        var error = Marshal.GetLastPInvokeError();
        if (error is not (InvalidArgument or NotImplemented or NotSupported))
            throw StorageError(error);
        // Some mounted filesystem drivers do not implement RENAME_NOREPLACE.
        if (LinkAt(directory, temporary, directory, target, 0) != 0)
            throw StorageError(Marshal.GetLastPInvokeError());
    }

    private static ulong VerifyMount(SafeFileHandle directory, string root)
    {
        var field = Inspect(directory).Mount;
        var id = field.ToString(CultureInfo.InvariantCulture);
        var found = File.ReadLines("/proc/self/mountinfo").Any(line =>
        {
            var fields = line.Split(' ', 6);
            return fields.Length == 6 && fields[0] == id &&
                fields[4].Replace(@"\040", " ", StringComparison.Ordinal)
                    .Replace(@"\011", "\t", StringComparison.Ordinal)
                    .Replace(@"\012", "\n", StringComparison.Ordinal)
                    .Replace(@"\134", "\\", StringComparison.Ordinal) == root;
        });
        if (!found)
            throw new RequestError("Внешний том не смонтирован.", 503);
        using var marker = Open(Descriptor(directory), ".dlpsimple-storage", CloseOnExec | NoLinks | NonBlocking);
        if ((Inspect(marker).Mode & 0xf000) != 0x8000)
            throw new RequestError("Неверная метка внешнего тома.", 503);
        return field;
    }

    private static SafeFileHandle Open(int directory, string path, int flags, uint mode = 0)
    {
        var handle = OpenAt(directory, path, flags, mode);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw StorageError(error);
        }
        return handle;
    }

    private static Snapshot Inspect(SafeFileHandle file)
    {
        if (StatX(Descriptor(file), "", 0x1000, 0x1201, out var details) != 0)
            throw StorageError(Marshal.GetLastPInvokeError());
        return details;
    }

    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();
    private static string ObjectName(Guid key) => $"{key:N}.protected";

    private sealed record SmbAddress(string Host, string[] Parts);

    private static SmbAddress ParseSmb(string address)
    {
        // The API limits input to 2048 characters. Stored percent-encoded paths can be longer.
        if (address.Any(char.IsControl))
            throw InvalidAddress();
        var unc = address.StartsWith(@"\\", StringComparison.Ordinal);
        if (!unc && (!address.StartsWith("smb://", StringComparison.OrdinalIgnoreCase) || address.Contains('?') || address.Contains('#')))
            throw InvalidAddress();
        var separator = unc ? '\\' : '/';
        var tail = address[(unc ? 2 : 6)..].TrimEnd(separator);
        var index = tail.IndexOf(separator);
        if (index <= 0)
            throw InvalidAddress();
        var host = tail[..index].ToLowerInvariant();
        if (host.Length > 253 || !Hostname().IsMatch(host))
            throw InvalidAddress();
        var parts = tail[(index + 1)..].Split(separator);
        if (!unc)
            parts = parts.Select(Uri.UnescapeDataString).ToArray();
        ValidateSegments(parts);
        return new SmbAddress(host, parts);
    }

    private static string[] Segments(string value)
    {
        if (value.Length > 1024)
            throw InvalidAddress();
        var parts = value.Split('/');
        ValidateSegments(parts);
        return parts;
    }

    private static void ValidateSegments(string[] parts)
    {
        if (parts.Length > 16 || parts.Any(part => part.Length is 0 or > 200 ||
                part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(ch => char.IsControl(ch) || "\"<>:/\\|?*;".Contains(ch))))
            throw InvalidAddress();
    }

    private static string Remote(FileStores.Profile profile, string file)
    {
        var path = ParseSmb(profile.Address).Parts.Skip(1).Append(file);
        return $"\"{string.Join('\\', path)}\"";
    }

    private static async Task<byte[]> WithSmb(FileStores.Profile profile, string phase,
        Func<Func<string, bool, CancellationToken, Task<byte[]>>, string, CancellationToken, Task<byte[]>> action,
        CancellationToken token)
    {
        if (!OperatingSystem.IsLinux())
            throw new RequestError("Файловые хранилища требуют Linux-сервер.", 503);
        var address = ParseSmb(profile.Address);
        var allowed = Store.Setting("DLP_FILE_STORAGE_SMB_HOSTS").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!allowed.Contains(address.Host, StringComparer.OrdinalIgnoreCase))
            throw new RequestError("SMB-сервер отсутствует в списке разрешённых узлов.", 503);
        if (profile.Username.Length == 0 || profile.Password.Length == 0 ||
            new[] { profile.Username, profile.Password, profile.Domain }.Any(value => value != value.Trim() || value.Any(char.IsControl)))
            throw new RequestError("Проверьте учётные данные SMB.", 503);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var work = Directory.CreateTempSubdirectory("dlpsimple-store-");
        try
        {
            var auth = Path.Combine(work.FullName, "auth");
            await using (var file = new FileStream(auth, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                var credentials = $"username = {profile.Username}\npassword = {profile.Password}\n";
                if (profile.Domain.Length > 0) credentials += $"domain = {profile.Domain}\n";
                await file.WriteAsync(Encoding.UTF8.GetBytes(credentials), timeout.Token);
            }
            var service = $"//{address.Host}/{address.Parts[0]}";
            return await action((command, data, ct) => SmbCommand(service, work.FullName, command, phase, data, ct),
                work.FullName, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RequestError($"Истекло время операции {phase} SMB.", 503);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new RequestError($"SMB-хранилище недоступно для {phase}.", 503);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static async Task<byte[]> SmbCommand(string service, string work, string instruction, string phase,
        bool data, CancellationToken token)
    {
        var start = new ProcessStartInfo("smbclient")
        {
            UseShellExecute = false,
            WorkingDirectory = work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var argument in new[] { service, "-p", "445", "-t", "10", "-d", "0", "-A", "auth",
                     "--use-kerberos=off", "--option=client min protocol=SMB2_02", "--option=client signing=mandatory",
                     "-c", instruction })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new RequestError("Утилита smbclient недоступна.", 503);
        process.StandardInput.Close();
        try
        {
            var stderr = DrainDiagnostics(process.StandardError.BaseStream, token);
            var stdout = data ? ReadLimited(process.StandardOutput.BaseStream, MaximumBytes, token)
                : DrainDiagnostics(process.StandardOutput.BaseStream, token);
            var output = await stdout;
            var diagnostic = await stderr;
            await process.WaitForExitAsync(token);
            if (process.ExitCode == 0)
                return output;

            var raw = Encoding.UTF8.GetString(diagnostic);
            if (!data) raw += Encoding.UTF8.GetString(output);
            var status = SmbStatus().Match(raw).Value;
            if (instruction.StartsWith("del ", StringComparison.Ordinal) &&
                status is "NT_STATUS_NO_SUCH_FILE" or "NT_STATUS_OBJECT_NAME_NOT_FOUND" or "NT_STATUS_OBJECT_PATH_NOT_FOUND")
                return Array.Empty<byte>();
            throw SmbError(status, phase);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task DeletePartial(Func<string, bool, CancellationToken, Task<byte[]>> smb, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await smb($"del {path}", false, timeout.Token); }
        catch (Exception exception) when (exception is RequestError or IOException or Win32Exception or OperationCanceledException) { }
    }

    private static async Task<byte[]> DrainDiagnostics(Stream stream, CancellationToken token)
    {
        using var first = new MemoryStream(4096);
        var bytes = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(bytes.AsMemory(0, 4096), token)) != 0)
                first.Write(bytes, 0, Math.Min(read, 4096 - checked((int)first.Length)));
            return first.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static async Task<byte[]> ReadLimited(Stream stream, int maximum, CancellationToken token)
    {
        using var value = new MemoryStream();
        var bytes = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(bytes.AsMemory(0, 8192), token)) != 0)
            {
                if (value.Length + read > maximum)
                    throw InvalidSize();
                value.Write(bytes, 0, read);
            }
            return value.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static RequestError SmbError(string status, string phase)
    {
        return status switch
        {
            "NT_STATUS_LOGON_FAILURE" or "NT_STATUS_WRONG_PASSWORD" or "NT_STATUS_ACCOUNT_LOCKED_OUT" =>
                new RequestError("SMB-сервер отклонил учётные данные.", 503),
            "NT_STATUS_OBJECT_NAME_COLLISION" => new RequestError("Файл с таким именем уже существует в SMB.", 409),
            "NT_STATUS_ACCESS_DENIED" => new RequestError($"SMB-сервер отказал в доступе для {phase}.", 503),
            "NT_STATUS_BAD_NETWORK_NAME" or "NT_STATUS_OBJECT_PATH_NOT_FOUND" =>
                new RequestError("Указанный ресурс или папка SMB недоступны.", 503),
            "NT_STATUS_DISK_FULL" or "NT_STATUS_QUOTA_EXCEEDED" => new RequestError("На SMB недостаточно места.", 503),
            _ => new RequestError($"Сбой операции {phase} на SMB. Проверьте сеть, путь и права.", 503)
        };
    }

    private static RequestError StorageError(int code) => code == Exists
        ? new RequestError("Файл с таким именем уже существует в хранилище.", 409)
        : new RequestError("Файловый каталог или объект недоступен. Проверьте путь, монтирование и права доступа.", 503);

    private static RequestError InvalidAddress() =>
        new("Введите относительный каталог или полный SMB-адрес без параметров и встроенных учётных данных.");

    private static RequestError InvalidSize() => new("Файл в хранилище имеет недопустимый размер.", 409);

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
            throw new RequestError("Файловые хранилища требуют Linux-сервер.", 503);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Snapshot
    {
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(144)] internal ulong Mount;
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern SafeFileHandle OpenAt(int directory, string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(int directory, string path, uint mode);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);
    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
    private static extern int LinkAt(int oldDirectory, string oldPath, int newDirectory, string newPath, int flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int directory, string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int directory, string path, int flags, uint mask, out Snapshot details);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Sync(int descriptor);

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hostname();
    [GeneratedRegex(@"\bNT_STATUS_[A-Z0-9_]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex SmbStatus();
}
