using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class AssetGroupsApi
{
    private static readonly Regex VersionPattern =
        new(@"^\d{1,6}\.\d{1,6}\.\d{1,6}$", RegexOptions.CultureInvariant);
    private static readonly Regex OriginPattern =
        new(@"^https://[A-Za-z0-9][A-Za-z0-9.:\[\]-]*$", RegexOptions.CultureInvariant);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/client-releases/ad-bundle", AdBundle).RequireAuthorization("manage");
    }

    internal static bool HasUsableMsi(Administration.ClientRelease? item)
    {
        if (item?.MsiName is not { Length: > 0 and <= 128 } name ||
            item.MsiSha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit) ||
            item.MsiSize is not (> 0 and <= 256 * 1024 * 1024) ||
            !name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
            !name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
            return false;
        try
        {
            return new FileInfo(Path.Combine(Administration.ReleaseDir(), name)) is { Exists: true, LinkTarget: null } info &&
                info.Length == item.MsiSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task<IResult> AdBundle(string? group, bool? hidden, HttpContext http, Store store)
    {
        var groupName = Store.Require(group, "Группа", 80, 0);
        var isHidden = hidden ?? false;
        var latest = await Administration.LatestWindowsRelease();
        if (latest is null || string.IsNullOrEmpty(latest.MsiName))
            throw new RequestError("В каталоге нет MSI-пакета — сначала импортируйте полный выпуск с MSI.", 409);
        if (!HasUsableMsi(latest) || !VersionPattern.IsMatch(latest.Version))
            throw new RequestError("Файл MSI не прошёл проверку целостности.", 409);
        var msiName = latest.MsiName;
        var msiSize = latest.MsiSize!.Value;
        var msiSha = latest.MsiSha256!;
        var msiPath = Path.Combine(Administration.ReleaseDir(), msiName);
        var info = new FileInfo(msiPath);
        if (!info.Exists || info.LinkTarget is not null || info.Length != msiSize)
            throw new RequestError("Файл MSI не прошёл проверку целостности.", 409);

        string origin;
        await using (var dbRead = await store.Open(http.RequestAborted))
        {
            origin = await Store.Scalar<string>(dbRead, "SELECT public_origin FROM settings WHERE singleton") ?? "";
            if (string.IsNullOrWhiteSpace(origin)) origin = Store.Setting("DLP_PUBLIC_ORIGIN");
        }
        origin = Store.Origin(origin.Length > 0 ? origin : "https://" + http.Request.Host);
        if (!OriginPattern.IsMatch(origin))
            throw new RequestError("Основной адрес сервера должен быть HTTPS-адресом латиницей без пути и параметров.");

        var token = Secrets.NewToken();
        var expiresAt = DateTime.UtcNow.AddYears(10);
        var hash = Secrets.Digest(token);
        var temp = Path.Combine(Path.GetTempPath(), $"dlp-adbundle-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var source = new FileStream(msiPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             64 * 1024, FileOptions.SequentialScan))
            {
                if (source.Length != msiSize)
                    throw new RequestError("Файл MSI не прошёл проверку целостности.", 409);
                await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    64 * 1024, FileOptions.SequentialScan);
                // Set 0600 while the file is still empty, before writing the enrollment key.
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var msiEntry = archive.CreateEntry(msiName, CompressionLevel.Fastest);
                    await using (var target = msiEntry.Open())
                    {
                        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[64 * 1024];
                        long total = 0;
                        int read;
                        while ((read = await source.ReadAsync(buffer, http.RequestAborted)) > 0)
                        {
                            digest.AppendData(buffer, 0, read);
                            await target.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                            total += read;
                        }
                        var actual = Convert.ToHexString(digest.GetHashAndReset());
                        if (total != msiSize || !string.Equals(actual, msiSha, StringComparison.OrdinalIgnoreCase))
                            throw new RequestError("Файл MSI не прошёл проверку целостности.", 409);
                    }
                    var settings = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        serverUrl = origin + "/", managedUi = true, hidden = isHidden, enrollmentKey = token
                    }, new JsonSerializerOptions { WriteIndented = true });
                    await WriteEntry(archive, "client.json", settings, http.RequestAborted);
                    await WriteEntry(archive, "install-gpo.ps1", BuildGpoScript(latest.Version, msiName, origin),
                        http.RequestAborted);
                    await WriteEntry(archive, "install-sccm.cmd", BuildSccmScript(), http.RequestAborted);
                    await WriteEntry(archive, "README-GPO.txt",
                        BuildReadme(latest.Version, msiName, origin, groupName, isHidden), http.RequestAborted);
                }
            }

            await using var db = await store.Open(http.RequestAborted);
            await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
            if (groupName.Length > 0)
                await Store.Execute(db, """
                    INSERT INTO fleet_groups(name,parent_name) VALUES($1,NULL) ON CONFLICT (name) DO NOTHING
                    """, groupName);
            await Store.Execute(db, """
                INSERT INTO enrollment_tokens(digest,expires_at,issued_by,group_name,reusable)
                VALUES($1,$2,$3,$4,true)
                """, hash, expiresAt, Accounts.UserId(http), groupName);
            await Store.Audit(db, Accounts.Actor(http), "download_ad_bundle",
                $"{latest.Version}:{Convert.ToHexStringLower(hash)[..12]}");
            await tx.CommitAsync(http.RequestAborted);
            var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", $"DLPsimple-AD-GPO-v{latest.Version}-win-x64.zip");
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    private static async Task WriteEntry(ZipArchive archive, string name, byte[] content, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        await using var stream = entry.Open();
        await stream.WriteAsync(content, ct);
    }

    private static byte[] AsciiCrlf(string text) =>
        Encoding.ASCII.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n");

    private static byte[] BuildGpoScript(string version, string msiName, string origin)
    {
        var script = $$"""
            #Requires -Version 5.1
            $ErrorActionPreference = 'Stop'
            $version = '{{version}}'
            $dir = $PSScriptRoot
            $msi = Join-Path $dir '{{msiName}}'
            $cfgSrc = Join-Path $dir 'client.json'
            $dataDir = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'DLPsimple'
            $targetCfg = Join-Path $dataDir 'client.json'
            $log = Join-Path $dataDir 'ad-gpo.log'
            function Write-Log([string]$text) {
                try { Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o') + ' ' + $text) -Encoding UTF8 } catch { }
            }
            try {
                if (!(Test-Path -LiteralPath $dataDir -PathType Container)) {
                    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
                }
                & icacls.exe $dataDir '/inheritance:r' '/grant:r' '*S-1-5-18:(OI)(CI)F' '/grant:r' '*S-1-5-32-544:(OI)(CI)F' '/grant:r' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Log ('icacls data failed ' + $LASTEXITCODE); exit 3 }
                $exe = Join-Path $env:ProgramFiles 'DLPsimple\DLPsimple.Client.exe'
                if (Test-Path -LiteralPath $exe -PathType Leaf) {
                    $pv = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
                    if ($pv -and ($pv -eq $version -or $pv.StartsWith($version + '+'))) {
                        Write-Log ('already current ' + $version)
                        exit 0
                    }
                }
                if (!(Test-Path -LiteralPath $msi -PathType Leaf)) { Write-Log 'missing msi'; exit 2 }
                if (!(Test-Path -LiteralPath $cfgSrc -PathType Leaf)) { Write-Log 'missing client.json'; exit 2 }
                Copy-Item -LiteralPath $cfgSrc -Destination $targetCfg -Force
                & icacls.exe $targetCfg '/inheritance:r' '/grant:r' '*S-1-5-18:F' '/grant:r' '*S-1-5-32-544:F' '/grant:r' '*S-1-5-32-545:R' | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Log ('icacls config failed ' + $LASTEXITCODE); exit 3 }
                & icacls.exe $targetCfg '/setowner' '*S-1-5-32-544' | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Log ('icacls owner failed ' + $LASTEXITCODE); exit 3 }
                $msiLog = Join-Path $dataDir 'msi-ad-gpo.log'
                $argLine = '/i "' + $msi + '" /qn /norestart /L*v "' + $msiLog + '" SERVER_URL="{{origin}}"'
                $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $argLine -Wait -PassThru
                $code = $process.ExitCode
                if ($code -notin @(0, 1641, 3010)) {
                    Write-Log ('msiexec failed ' + $code)
                    exit $code
                }
                Write-Log ('installed ' + $version + ' exit ' + $code)
                exit 0
            }
            catch {
                $message = $_.Exception.Message
                if ($message) { $message = ($message -replace '[\r\n]+', ' ') }
                Write-Log ('error ' + $message)
                exit 1
            }
            """;
        return AsciiCrlf(script);
    }

    private static byte[] BuildSccmScript() => AsciiCrlf("""
        @echo off
        powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0install-gpo.ps1"
        exit /b %ERRORLEVEL%
        """);

    private static byte[] BuildReadme(string version, string msiName, string origin, string group, bool hidden)
    {
        var groupText = group.Length > 0
            ? $"Устройства регистрируются в группе «{group}». Существующие станции сохраняют свою группу."
            : "Группа регистрации не указана — используется общая политика. Существующие станции сохраняют свою группу.";
        var readme = $"""
            DLPsimple · установка агента Windows через AD GPO или средства распространения

            Адрес сервера: {origin}/
            Версия агента: {version}
            Установочный MSI: {msiName}

            Состав комплекта:
            - {msiName} — установочный пакет агента Windows {version} для архитектуры x64;
            - client.json — параметры подключения: serverUrl={origin}/, managedUi=true, hidden={hidden.ToString().ToLowerInvariant()}, enrollmentKey — общий ключ регистрации;
            - install-gpo.ps1 — идемпотентный сценарий установки для запуска от SYSTEM;
            - install-sccm.cmd — обёртка для SCCM, Intune, PDQ или ручного запуска администратором;
            - README-GPO.txt — эта инструкция.

            Вариант 1. Групповая политика Active Directory (рекомендуется)
            1. Скопируйте все файлы архива в одну папку на сетевом ресурсе, например:
               \\domain\SYSVOL\domain\Scripts\DLPsimple\
            2. Назначьте права на папку так: Domain Computers — «Чтение и выполнение»; Domain Admins и SYSTEM — «Полный доступ».
               ВАЖНО: запретите запись в эту папку обычным пользователям! Сценарий выполняется от SYSTEM на всех компьютерах группы, а в client.json хранится ключ регистрации.
            3. В GPMC откройте «Конфигурация компьютера → Политики → Параметры Windows → Сценарии (запуск и завершение) → Запуск», выберите вкладку «Сценарии PowerShell» и нажмите «Добавить». Укажите UNC-путь к install-gpo.ps1.
            4. Сценарий идемпотентен: если на станции уже установлена та же версия агента {version}, он сразу завершается и не переустанавливает пакет при каждой перезагрузке. Журнал сценария: %ProgramData%\DLPsimple\ad-gpo.log, журнал MSI: %ProgramData%\DLPsimple\msi-ad-gpo.log.

            Вариант 2. SCCM, Intune или запуск администратором
            Запустите install-sccm.cmd от имени SYSTEM или администратора — он вызовет install-gpo.ps1 из своей папки (install-gpo.ps1 сам копирует client.json локально до запуска MSI — рекомендуемый путь).
            При прямом вызове msiexec с готовым файлом client.json (путь — локальный на целевом ПК или UNC-путь, доступный компьютеру по SMB):
            msiexec /i "{msiName}" /qn /norestart CLIENT_JSON="C:\DLPsimple\client.json" STEALTH="{hidden.ToString().ToLowerInvariant()}" SERVER_URL="{origin}"
            Свойство CLIENT_JSON в этом MSI содержит ПУТЬ к файлу client.json (а не сам ключ — в командной строке и журнале msiexec ключ не фигурирует): MSI копирует конфигурацию при отсутствии существующего client.json. При UNC-пути \\server\share отложенное действие MSI читает файл под LocalSystem (учётной записи компьютера DOMAIN\PC$ нужно право чтения на шаре). Назначение чистого MSI через GPO «Установка программ» без сценария не передаёт свойства SERVER_URL и CLIENT_JSON, поэтому используйте вариант 1 или заранее подготовленный client.json.

            Сертификаты и доверие
            Установите корневой сертификат HTTPS-сервера через GPO в «Доверенные корневые центры сертификации». Для выпуска test-authenticode дополнительно импортируйте dlpsimple-test-signer.cer (из релиза на GitHub) в «Доверенные корневые центры сертификации» и «Доверенные издатели» — иначе строгая проверка Authenticode автообновления остановит установку пакета. Для промышленного контура используйте production-сертификат подписи.

            Ключ регистрации (enrollmentKey) — общий многоразовый ключ на 10 лет. На установленной станции client.json доступен для чтения локальным пользователям (его читает агент в сеансе пользователя), поэтому не публикуйте архив и папку SYSVOL шире Domain Computers. Если ключ мог утечь, сформируйте новый комплект и отзовите прежний ключ через API: список активных дайджестов — GET /api/v1/enrollment-tokens (manage), отзыв — DELETE /api/v1/enrollment-tokens/<digest> (поле digest из ответа списка). Уже зарегистрированные агенты продолжают работать со своими индивидуальными ключами устройства.

            Группа и проверка
            {groupText}
            После установки проверьте станции в разделах консоли «Группы активов» и «Устройства».
            """;
        var normalized = (readme.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n");
        var encoding = new UTF8Encoding(true);
        return encoding.GetPreamble().Concat(encoding.GetBytes(normalized)).ToArray();
    }
}
