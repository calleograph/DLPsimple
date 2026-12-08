namespace DLPsimple.ApprovedReceipt;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            var settings = ReadSettings(args);
            using var store = new RequestStore(settings.StateDirectory);
            using var transport = new AuditClient(settings.Origin, settings.SourceKey);
            using var form = new ApprovalForm(store, transport);
            Application.Run(form);
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or System.Text.Json.JsonException)
        {
            MessageBox.Show(error.Message, "Согласование заявок", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static Settings ReadSettings(string[] args)
    {
        var usage = "Укажите --server https://dlp.example.test --source-key-file <файл> [--state-dir <каталог>].";
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length || args[index] is not ("--server" or "--source-key-file" or "--state-dir") ||
                !options.TryAdd(args[index], args[index + 1]))
                throw new ArgumentException(usage);
        }
        if (!Uri.TryCreate(options.GetValueOrDefault("--server"), UriKind.Absolute, out var origin) ||
            !options.TryGetValue("--source-key-file", out var keyFile))
            throw new ArgumentException(usage);

        if (new FileInfo(keyFile).Length > 256)
            throw new ArgumentException("Файл ключа источника должен содержать один ключ DLPsimple.");
        var state = options.GetValueOrDefault("--state-dir") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DLPsimple", "ApprovedReceipt");
        return new Settings(origin, File.ReadAllText(keyFile).Trim(), state);
    }

    private sealed record Settings(Uri Origin, string SourceKey, string StateDirectory);
}
