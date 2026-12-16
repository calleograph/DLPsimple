using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DLPsimple.InstallerTool;

internal sealed class AgentPackage : IDisposable
{
    private readonly string? temporaryDirectory;

    public AgentPackage(string installerPath, string configPath, string serverOrigin, string version, string sourceName,
        string? temporaryDirectory = null)
    {
        InstallerPath = installerPath;
        ConfigPath = configPath;
        ServerOrigin = serverOrigin;
        Version = version;
        SourceName = sourceName;
        this.temporaryDirectory = temporaryDirectory;
    }

    public string InstallerPath { get; }
    public string ConfigPath { get; }
    public string ServerOrigin { get; }
    public string Version { get; }
    public string SourceName { get; }

    public void Dispose()
    {
        if (temporaryDirectory is null) return;
        try { Directory.Delete(temporaryDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static partial class PackageLoader
{
    private const long MaxPackageBytes = 300L * 1024 * 1024;

    [GeneratedRegex(@"\Av?(\d+\.\d+\.\d+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionInName();

    internal static AgentPackage Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Выберите сформированный пакет агента (.zip, папку или установщик с client.json рядом).");
        var full = Path.GetFullPath(path.Trim().Trim('"'));
        if (Directory.Exists(full)) return LoadDirectory(full);
        if (!File.Exists(full)) throw new FileNotFoundException("Файл пакета не найден.", full);
        if (full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return LoadZip(full);
        if (full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return LoadDirectory(Path.GetDirectoryName(full)! , full);
        throw new InvalidOperationException("Выберите сформированный пакет агента в формате .zip или установщик с файлом client.json рядом.");
    }

    internal static AgentPackage LoadZip(string zipPath)
    {
        var info = new FileInfo(zipPath);
        if (info.Length is <= 0 or > MaxPackageBytes) throw new InvalidOperationException("Размер пакета недопустим.");
        var temp = Path.Combine(Path.GetTempPath(), $"dlpsimple-package-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entries = new List<(ZipArchiveEntry Entry, string Name)>();
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                if (entries.Count >= 64) throw new InvalidOperationException("В пакете слишком много файлов.");
                entries.Add((entry, entry.FullName.Replace('\\', '/')));
            }
            if (entries.Count == 0) throw new InvalidOperationException("Пакет пуст.");
            var prefix = CommonFolder(entries.Select(item => item.Name));
            foreach (var (entry, fullName) in entries)
            {
                var name = prefix.Length > 0 ? fullName[prefix.Length..] : fullName;
                if (name.Length == 0 || name.Contains('/') || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidOperationException("Пакет содержит недопустимые пути файлов.");
                if (entry.Length > MaxPackageBytes || entries.Sum(item => item.Entry.Length) > MaxPackageBytes)
                    throw new InvalidOperationException("Размер пакета недопустим.");
                using var input = entry.Open();
                using var output = new FileStream(Path.Combine(temp, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
            return LoadDirectory(temp, null, zipPath, deleteTemporaryOnError: temp);
        }
        catch
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static AgentPackage LoadDirectory(string directory, string? explicitInstaller = null,
        string? sourceName = null, string? deleteTemporaryOnError = null)
    {
        directory = Path.GetFullPath(directory);
        var config = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(file => Path.GetFileName(file).Equals("client.json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("В пакете нет файла client.json. Скачайте «Пакет агента» в разделе «Пакеты Windows».");
        var origin = ReadOrigin(config, out var enrollmentKey);
        if (enrollmentKey is null)
            throw new InvalidOperationException("Пакет не подготовлен для автоматического подключения. Скачайте «Пакет агента» в разделе «Пакеты Windows».");
        string installer;
        if (explicitInstaller is not null)
            installer = explicitInstaller;
        else
        {
            var executables = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(file => !Path.GetFileName(file).Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                    !Path.GetFileName(file).Contains("InstallerTool", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => Path.GetFileName(file).Contains("Setup", StringComparison.OrdinalIgnoreCase))
                .ThenBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (executables.Length == 0)
                throw new InvalidOperationException("В пакете нет установщика .exe.");
            installer = executables[0];
        }
        var fileName = Path.GetFileName(installer);
        if (fileName.Length is 0 or > 128 || fileName.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')))
            throw new InvalidOperationException("Имя установщика в пакете содержит недопустимые символы.");
        var temporary = Path.GetDirectoryName(config) == Path.GetFullPath(directory) && deleteTemporaryOnError is not null
            ? deleteTemporaryOnError : null;
        try
        {
            var version = DetectVersion(fileName);
            return new AgentPackage(installer, config, origin, version, sourceName ?? Path.GetFileName(directory), temporary);
        }
        catch
        {
            if (temporary is not null)
                try { Directory.Delete(temporary, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static string ReadOrigin(string configPath, out string? enrollmentKey)
    {
        using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 64 * 1024) throw new InvalidOperationException("Некорректный файл client.json в пакете.");
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Некорректный файл client.json в пакете.");
        if (!document.RootElement.TryGetProperty("serverUrl", out var urlValue) || urlValue.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(urlValue.GetString(), UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || origin.Query.Length != 0 ||
            origin.Fragment.Length != 0 || origin.AbsolutePath != "/" ||
            !Uri.TryCreate(origin.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute, out origin))
            throw new InvalidOperationException("В пакете указан некорректный адрес сервера.");
        enrollmentKey = null;
        if (document.RootElement.TryGetProperty("enrollmentKey", out var keyValue) && keyValue.ValueKind == JsonValueKind.String)
        {
            var key = keyValue.GetString()!;
            if (key.Length == 64 && key.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                enrollmentKey = key;
            else
                throw new InvalidOperationException("Пакет содержит некорректный ключ автоматической регистрации.");
        }
        return origin.GetLeftPart(UriPartial.Authority) + "/";
    }

    private static string CommonFolder(IEnumerable<string> names)
    {
        var list = names.ToArray();
        var first = list[0];
        var slash = first.IndexOf('/');
        if (slash <= 0) return "";
        var prefix = first[..(slash + 1)];
        return list.All(name => name.StartsWith(prefix, StringComparison.Ordinal)) ? prefix : "";
    }

    private static string DetectVersion(string fileName)
    {
        var match = Regex.Match(fileName, @"v(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : "—";
    }
}
