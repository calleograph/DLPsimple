using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DLPsimple.InstallerTool;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--self-test"])
        {
            Environment.ExitCode = SelfTest() ? 0 : 1;
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }

    private static bool SelfTest()
    {
        try
        {
            if (!TargetParser.ParseNames("PC-01, pc-02; PC-01\n192.168.1.5").SequenceEqual(["PC-01", "pc-02", "192.168.1.5"]))
                return false;
            if (!TargetParser.Expand("192.168.1.10-192.168.1.12").SequenceEqual(["192.168.1.10", "192.168.1.11", "192.168.1.12"]))
                return false;
            if (TargetParser.Expand("192.168.1.0/30").Count != 4 || !TargetParser.Expand("10.0.0.7/32").SequenceEqual(["10.0.0.7"]))
                return false;
            try { _ = TargetParser.Expand("192.168.1.5-192.168.1.4"); return false; }
            catch (ArgumentException) { }
            return true;
        }
        catch { return false; }
    }
}

internal sealed class TargetEntry : INotifyPropertyChanged
{
    private string ip = "";
    private string status = "Ожидает";
    private string auth = "";
    private string server = "";

    public TargetEntry(string name) => Name = name;

    public string Name { get; }
    public string Ip { get => ip; set => Set(ref ip, value, nameof(Ip)); }
    public string Status { get => status; set => Set(ref status, value, nameof(Status)); }
    public string Auth { get => auth; set => Set(ref auth, value, nameof(Auth)); }
    public string Server { get => server; set => Set(ref server, value, nameof(Server)); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, string property)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

internal sealed class PackageItem
{
    public required string Label { get; init; }
    public required string ReleaseName { get; init; }
    public override string ToString() => Label;
}

internal sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TextBox serverBox = new() { Width = 240, PlaceholderText = "https://dlp.example.org" };
    private readonly TextBox loginBox = new() { Width = 140, PlaceholderText = "учётная запись" };
    private readonly TextBox passwordBox = new() { Width = 140, UseSystemPasswordChar = true };
    private readonly TextBox totpBox = new() { Width = 72, MaxLength = 6, PlaceholderText = "6 цифр" };
    private readonly Button loginButton = new() { Text = "Войти", Width = 84 };
    private readonly Label connectionLabel = new() { AutoSize = true, Text = "Не подключено", Anchor = AnchorStyles.Left | AnchorStyles.Top };
    private readonly TextBox userBox = new() { Width = 220, PlaceholderText = @"DOMAIN\user или user@domain" };
    private readonly TextBox installPasswordBox = new() { Width = 150, UseSystemPasswordChar = true };
    private readonly TextBox groupBox = new() { Width = 130, MaxLength = 80 };
    private readonly TextBox minutesBox = new() { Width = 54, Text = "90", MaxLength = 3 };
    private readonly ComboBox packageCombo = new() { Width = 370, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button refreshPackagesButton = new() { Text = "Пакеты", Width = 86 };
    private readonly BindingList<TargetEntry> targets = [];
    private readonly DataGridView grid = new();
    private readonly Button installButton = new() { Text = "Установить", Width = 110, Height = 32 };
    private readonly Button uninstallButton = new() { Text = "Удалить агент", Width = 130, Height = 32 };
    private readonly Label statusLabel = new() { AutoSize = true, Text = "Добавьте компьютеры и войдите под учётной записью с правом управления заданиями.", Anchor = AnchorStyles.Left };
    private readonly TextBox logBox = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window };
    private readonly System.Windows.Forms.Timer pollTimer = new() { Interval = 3000 };

    private HttpClient? http;
    private bool loggedIn;
    private bool busy;
    private bool polling;
    private Guid? watchedOperation;
    private List<string> watchedTargets = [];
    private bool watchedUninstall;

    public MainForm()
    {
        Text = "DLPsimple · удалённая установка";
        MinimumSize = new Size(1040, 720);
        Size = new Size(1180, 800);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;

        serverBox.Text = "https://";
        loginButton.Click += async (_, _) => await Guard(LoginAsync);
        passwordBox.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Guard(LoginAsync); } };
        totpBox.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Guard(LoginAsync); } };
        refreshPackagesButton.Click += async (_, _) => await Guard(LoadPackagesAsync);
        userBox.TextChanged += (_, _) => RefreshAuthColumn();
        installButton.Click += async (_, _) => await Guard(() => SubmitAsync(install: true));
        uninstallButton.Click += async (_, _) => await Guard(() => SubmitAsync(install: false));
        pollTimer.Tick += async (_, _) => await PollSafelyAsync();
        FormClosing += (_, _) => { pollTimer.Stop(); http?.Dispose(); };

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10), RowCount = 7 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));

        root.Controls.Add(BuildConnection(), 0, 0);
        root.Controls.Add(BuildAccount(), 0, 1);
        root.Controls.Add(BuildPackages(), 0, 2);
        root.Controls.Add(BuildTargetTools(), 0, 3);
        root.Controls.Add(BuildGrid(), 0, 4);
        root.Controls.Add(BuildActions(), 0, 5);
        root.Controls.Add(BuildLog(), 0, 6);
        Controls.Add(root);
        RefreshAuthColumn();
    }

    private static GroupBox Group(string title, Control content, int height)
    {
        var box = new GroupBox { Text = title, AutoSize = false, Height = height, Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4) };
        content.Dock = DockStyle.Fill;
        box.Controls.Add(content);
        return box;
    }

    private static FlowLayoutPanel Flow() => new()
    {
        FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoScroll = true,
        Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(0),
    };

    private static void AddPair(FlowLayoutPanel flow, string label, Control control)
    {
        flow.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(4, 7, 2, 2) });
        control.Margin = new Padding(2, 3, 10, 3);
        flow.Controls.Add(control);
    }

    private Control BuildConnection()
    {
        var flow = Flow();
        AddPair(flow, "Сервер", serverBox);
        AddPair(flow, "Логин", loginBox);
        AddPair(flow, "Пароль", passwordBox);
        AddPair(flow, "Код TOTP", totpBox);
        loginButton.Margin = new Padding(2, 3, 10, 3);
        flow.Controls.Add(loginButton);
        flow.Controls.Add(connectionLabel);
        return Group("Подключение к серверу (данные входа не сохраняются)", flow, 74);
    }

    private Control BuildAccount()
    {
        var flow = Flow();
        AddPair(flow, "Учётная запись установки", userBox);
        AddPair(flow, "Пароль", installPasswordBox);
        AddPair(flow, "Группа", groupBox);
        AddPair(flow, "Срок кодов, мин", minutesBox);
        flow.Controls.Add(new Label { Text = "Пароль вводится перед каждым заданием", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(4, 7, 2, 2) });
        return Group("Учётная запись для SMB и планировщика Windows", flow, 62);
    }

    private Control BuildPackages()
    {
        var flow = Flow();
        AddPair(flow, "Пакет Windows", packageCombo);
        refreshPackagesButton.Margin = new Padding(2, 3, 10, 3);
        flow.Controls.Add(refreshPackagesButton);
        return Group("Пакет", flow, 58);
    }

    private Control BuildTargetTools()
    {
        var flow = Flow();
        var addPc = new Button { Text = "Добавить ПК", Width = 104, Height = 30 };
        var addRange = new Button { Text = "Диапазон IPv4", Width = 118, Height = 30 };
        var addAd = new Button { Text = "Из AD", Width = 78, Height = 30 };
        var check = new Button { Text = "Проверить", Width = 92, Height = 30 };
        var remove = new Button { Text = "Удалить выбранные", Width = 142, Height = 30 };
        var clear = new Button { Text = "Очистить", Width = 86, Height = 30 };
        addPc.Click += (_, _) => AddSingleTargets();
        addRange.Click += (_, _) => AddRangeTargets();
        addAd.Click += async (_, _) => await Guard(AddFromAdAsync);
        check.Click += async (_, _) => await Guard(CheckTargetsAsync);
        remove.Click += (_, _) => RemoveSelected();
        clear.Click += (_, _) => { if (!busy && targets.Count > 0 && MessageBox.Show(this, "Удалить все компьютеры из списка?", "Очистка", MessageBoxButtons.OKCancel) == DialogResult.OK) targets.Clear(); };
        foreach (var button in new[] { addPc, addRange, addAd, check, remove, clear })
        {
            button.Margin = new Padding(2, 3, 6, 3);
            flow.Controls.Add(button);
        }
        return Group("Компьютеры назначения", flow, 56);
    }

    private Control BuildGrid()
    {
        grid.Dock = DockStyle.Fill;
        grid.AutoGenerateColumns = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.ReadOnly = true;
        grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = true;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        grid.DataSource = targets;
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Статус", DataPropertyName = nameof(TargetEntry.Status), FillWeight = 26 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "IP", DataPropertyName = nameof(TargetEntry.Ip), FillWeight = 15 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Имя", DataPropertyName = nameof(TargetEntry.Name), FillWeight = 24 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Аутентификация", DataPropertyName = nameof(TargetEntry.Auth), FillWeight = 23 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Сервер", DataPropertyName = nameof(TargetEntry.Server), FillWeight = 24 });
        foreach (DataGridViewColumn column in grid.Columns) column.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        return Group("Компьютеры", grid, 280);
    }

    private Control BuildActions()
    {
        var flow = Flow();
        installButton.Margin = new Padding(2, 3, 8, 3);
        uninstallButton.Margin = new Padding(2, 3, 12, 3);
        flow.Controls.Add(installButton);
        flow.Controls.Add(uninstallButton);
        flow.Controls.Add(statusLabel);
        return Group("Операция", flow, 58);
    }

    private Control BuildLog()
    {
        return Group("Журнал задания", logBox, 150);
    }

    private void SetBusy(bool value)
    {
        busy = value;
        installButton.Enabled = uninstallButton.Enabled = !value;
        refreshPackagesButton.Enabled = !value;
        loginButton.Enabled = !value;
    }

    private async Task Guard(Func<Task> action)
    {
        if (busy) return;
        try { await action(); }
        catch (Exception error)
        {
            statusLabel.Text = "Ошибка";
            AppendLog("Ошибка: " + Friendly(error));
        }
    }

    private static string Friendly(Exception error) => error is HttpRequestException
        ? "сервер недоступен или сертификат не доверен"
        : error.Message;

    private void AppendLog(string text)
    {
        logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }

    private void RefreshAuthColumn()
    {
        var account = TargetParser.AccountDisplay(userBox.Text);
        foreach (var target in targets) target.Auth = account;
    }

    private async Task LoginAsync()
    {
        var origin = serverBox.Text.Trim().TrimEnd('/');
        if (!Uri.TryCreate(origin + "/", UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Укажите HTTPS-адрес сервера.");
        if (loginBox.Text.Trim().Length == 0 || passwordBox.Text.Length == 0)
            throw new InvalidOperationException("Введите логин и пароль администратора.");
        if (totpBox.Text.Trim().Length != 6 || !totpBox.Text.Trim().All(char.IsAsciiDigit))
            throw new InvalidOperationException("Введите шестизначный код аутентификатора.");
        SetBusy(true);
        try
        {
            loggedIn = false;
            watchedOperation = null;
            pollTimer.Stop();
            connectionLabel.Text = "Подключение…";
            connectionLabel.ForeColor = SystemColors.ControlText;
            http?.Dispose();
            var cookies = new CookieContainer();
            var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false };
            http = new HttpClient(handler) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(40) };
            using var response = await PostAsync("login", new { username = loginBox.Text.Trim(), password = passwordBox.Text, code = totpBox.Text.Trim() });
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException(ErrorMessage(response, body));
            var session = JsonSerializer.Deserialize<JsonElement>(body, Json);
            var role = session.TryGetProperty("role", out var roleValue) ? roleValue.GetString() : "";
            if (role is not ("admin" or "owner"))
                throw new InvalidOperationException("Для удалённой установки нужна роль администратора или владельца.");
            loggedIn = true;
            passwordBox.Clear();
            totpBox.Clear();
            connectionLabel.Text = $"Подключено · {loginBox.Text.Trim()} ({role})";
            connectionLabel.ForeColor = Color.DarkGreen;
            AppendLog($"Вход выполнен: {loginBox.Text.Trim()}.");
            await LoadPackagesCoreAsync();
            await PollCoreAsync();
        }
        finally { SetBusy(false); }
    }

    private async Task<HttpResponseMessage> PostAsync(string path, object body)
    {
        if (http is null) throw new InvalidOperationException("Сначала выполните вход.");
        var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/" + path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-DLP-Request", "1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await http.SendAsync(request);
    }

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        if (http is null || !loggedIn) throw new InvalidOperationException("Сначала выполните вход.");
        using var response = await http.GetAsync("api/v1/" + path);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(ErrorMessage(response, body));
        return JsonSerializer.Deserialize<JsonElement>(body, Json);
    }

    private static string ErrorMessage(HttpResponseMessage response, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String && detail.GetString() is { Length: > 0 } text)
                return text;
            if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && title.GetString() is { Length: > 0 } titleText)
                return titleText;
        }
        catch (JsonException) { }
        return response.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized => "Неверный логин, пароль или код аутентификатора.",
            System.Net.HttpStatusCode.Forbidden => "Недостаточно прав или требуется заголовок запроса.",
            System.Net.HttpStatusCode.Conflict => "Уже есть ожидающее или выполняющееся задание обслуживания.",
            System.Net.HttpStatusCode.TooManyRequests => "Слишком много попыток входа. Подождите минуту.",
            _ => $"Сервер вернул ошибку {(int)response.StatusCode}.",
        };
    }

    private async Task LoadPackagesAsync()
    {
        if (!loggedIn) throw new InvalidOperationException("Сначала выполните вход.");
        SetBusy(true);
        try { await LoadPackagesCoreAsync(); }
        finally { SetBusy(false); }
    }

    private async Task LoadPackagesCoreAsync()
    {
        var root = await GetJsonAsync("client-releases");
        var items = new List<PackageItem>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var release in root.EnumerateArray())
            {
                var version = release.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                var name = release.TryGetProperty("name", out var n) ? n.GetString() : null;
                var msiName = release.TryGetProperty("msiName", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                if (!string.IsNullOrEmpty(name)) items.Add(new PackageItem { Label = $"{version} · EXE · {name}", ReleaseName = name });
                if (!string.IsNullOrEmpty(msiName)) items.Add(new PackageItem { Label = $"{version} · MSI · {msiName}", ReleaseName = msiName });
            }
        }
        packageCombo.DataSource = items;
        if (items.Count > 0) packageCombo.SelectedIndex = 0;
        AppendLog(items.Count == 0 ? "На сервере нет подготовленных пакетов Windows." : $"Доступно пакетов: {items.Count}.");
    }

    private void AddTargets(IEnumerable<string> names)
    {
        var added = 0;
        var seen = new HashSet<string>(targets.Select(item => item.Name), StringComparer.OrdinalIgnoreCase);
        var server = serverBox.Text.Trim();
        var auth = TargetParser.AccountDisplay(userBox.Text);
        foreach (var name in names)
        {
            if (!seen.Add(name)) continue;
            targets.Add(new TargetEntry(name) { Auth = auth, Server = server });
            added++;
        }
        statusLabel.Text = $"Компьютеров в списке: {targets.Count}" + (added == 0 ? " (дубликаты пропущены)" : "");
    }

    private void AddSingleTargets()
    {
        using var dialog = new InputDialog("Добавить компьютеры", "Имя или IPv4-адрес (можно несколько через запятую или с новой строки)", multiLine: true);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var names = TargetParser.ParseNames(dialog.Value);
        if (names.Count == 0) return;
        AddTargets(names);
    }

    private void AddRangeTargets()
    {
        using var dialog = new InputDialog("Диапазон IPv4", "Пример: 192.168.1.10-192.168.1.20 или 192.168.1.0/28", false);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var names = TargetParser.Expand(dialog.Value);
        AddTargets(names);
    }

    private Task AddFromAdAsync()
    {
        using var dialog = new AdDialog();
        if (dialog.ShowDialog(this) == DialogResult.OK) AddTargets(dialog.SelectedNames);
        return Task.CompletedTask;
    }

    private async Task CheckTargetsAsync()
    {
        if (busy) return;
        var selected = grid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.DataBoundItem).OfType<TargetEntry>().ToList();
        var batch = selected.Count > 0 ? selected : targets.ToList();
        if (batch.Count == 0) { statusLabel.Text = "Нет компьютеров для проверки."; return; }
        SetBusy(true);
        statusLabel.Text = "Проверка доступности SMB…";
        try
        {
            using var semaphore = new SemaphoreSlim(8);
            await Task.WhenAll(batch.Select(async entry =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var (ip, status) = await Task.Run(() => CheckHost(entry.Name));
                    entry.Ip = ip;
                    entry.Status = status;
                }
                finally { semaphore.Release(); }
            }));
            statusLabel.Text = $"Проверка завершена: {batch.Count(entry => entry.Status.StartsWith("Доступен", StringComparison.Ordinal))} из {batch.Count} доступны по SMB.";
        }
        finally { SetBusy(false); }
    }

    private static (string Ip, string Status) CheckHost(string host)
    {
        string address;
        if (TargetParser.TryIpv4(host, out _))
            address = host;
        else
        {
            try
            {
                var resolved = Dns.GetHostAddresses(host);
                address = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString()
                    ?? resolved.FirstOrDefault()?.ToString() ?? "";
                if (address.Length == 0) return ("", "Не найден в DNS");
            }
            catch (Exception) { return ("", "Не найден в DNS"); }
        }
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(address, 445);
            if (connect.Wait(TimeSpan.FromSeconds(2.5)) && client.Connected)
                return (address, "Доступен · SMB 445");
            return (address, "Недоступен · порт 445");
        }
        catch (Exception) { return (address, "Недоступен · порт 445"); }
    }

    private void RemoveSelected()
    {
        if (busy) return;
        var selected = grid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.DataBoundItem).OfType<TargetEntry>().ToHashSet();
        foreach (var item in selected) targets.Remove(item);
        statusLabel.Text = $"Компьютеров в списке: {targets.Count}";
    }

    private async Task SubmitAsync(bool install)
    {
        if (!loggedIn || http is null) throw new InvalidOperationException("Сначала выполните вход.");
        if (targets.Count == 0) throw new InvalidOperationException("Добавьте хотя бы один компьютер.");
        if (targets.Count > TargetParser.MaxTargets) throw new InvalidOperationException($"В одном задании допускается до {TargetParser.MaxTargets} компьютеров.");
        if (userBox.Text.Trim().Length == 0 || installPasswordBox.Text.Length == 0)
            throw new InvalidOperationException("Введите учётную запись и пароль администратора для удалённой установки.");
        var selectedPackage = packageCombo.SelectedItem as PackageItem;
        if (install && selectedPackage is null) throw new InvalidOperationException("Выберите пакет Windows (EXE или MSI).");
        var minutes = 90;
        if (install && (!int.TryParse(minutesBox.Text.Trim(), out minutes) || minutes is < 15 or > 120))
            throw new InvalidOperationException("Срок кодов регистрации должен быть от 15 до 120 минут.");
        var group = groupBox.Text.Trim();
        if (group.Length > 80) throw new InvalidOperationException("Название группы длиннее 80 символов.");
        var names = targets.Select(item => item.Name).ToArray();
        var account = TargetParser.AccountDisplay(userBox.Text);
        RefreshAuthColumn();
        var payload = install
            ? (object)new
            {
                operation = "install_windows", releaseId = selectedPackage!.ReleaseName, targets = names,
                username = userBox.Text.Trim(), password = installPasswordBox.Text, group, tokenMinutes = minutes,
            }
            : new
            {
                operation = "uninstall_windows", targets = names,
                username = userBox.Text.Trim(), password = installPasswordBox.Text,
            };
        SetBusy(true);
        try
        {
            using var response = await PostAsync("operations", payload);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException(ErrorMessage(response, body));
            var accepted = JsonSerializer.Deserialize<JsonElement>(body, Json);
            watchedOperation = accepted.TryGetProperty("id", out var idValue) && Guid.TryParse(idValue.GetString(), out var id) ? id : null;
            watchedTargets = names.ToList();
            watchedUninstall = !install;
            foreach (var entry in targets)
            {
                entry.Status = "Задание поставлено в очередь";
                entry.Server = serverBox.Text.Trim();
                entry.Auth = account;
            }
            installPasswordBox.Clear();
            AppendLog(install
                ? $"Задание установки поставлено в очередь: {string.Join(", ", names)} · {selectedPackage!.ReleaseName}."
                : $"Задание удаления поставлено в очередь: {string.Join(", ", names)}.");
            pollTimer.Start();
            await PollCoreAsync();
        }
        finally { SetBusy(false); }
    }

    private async Task PollSafelyAsync()
    {
        if (polling || !loggedIn) return;
        try { await PollCoreAsync(); }
        catch (Exception error) { AppendLog("Опрос заданий: " + Friendly(error)); }
    }

    private async Task PollCoreAsync()
    {
        if (http is null || !loggedIn || polling) return;
        polling = true;
        try
        {
            var root = await GetJsonAsync("operations");
            if (root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            {
                statusLabel.Text = "Обработчик обслуживания на сервере не настроен.";
                pollTimer.Stop();
                return;
            }
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
            JsonElement? current = null;
            if (watchedOperation is { } watched)
                foreach (var item in items.EnumerateArray())
                    if (item.TryGetProperty("id", out var idValue) && Guid.TryParse(idValue.GetString(), out var id) && id == watched) current = item;
            if (current is null)
            {
                watchedOperation = null;
                pollTimer.Stop();
                return;
            }
            var item0 = current.Value;
            var status = Field(item0, "status");
            var stage = Field(item0, "stage");
            var message = Field(item0, "message");
            var error = Field(item0, "error");
            var states = new Dictionary<string, string>
            {
                ["scheduled"] = "Запланировано", ["queued"] = "В очереди", ["running"] = "Выполняется",
                ["succeeded"] = "Готово", ["completed"] = "Готово", ["failed"] = "Ошибка", ["cancelled"] = "Отменено",
                ["cancellationRequested"] = "Запрошена отмена",
            };
            var stateLabel = states.GetValueOrDefault(status, status);
            statusLabel.Text = $"{stateLabel} · {stage}" + (message.Length > 0 ? $" · {message}" : "");
            var lines = new List<string>
            {
                $"Задание {watchedOperation} · {stateLabel} · {stage}" + (message.Length > 0 ? $": {message}" : ""),
            };
            if (error.Length > 0) lines.Add("Ошибка: " + error);
            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var summaryLine = "";
            if (item0.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in log.EnumerateArray())
                {
                    var line = Field(entry, "message");
                    if (line.Length == 0) continue;
                    lines.Add($"{Field(entry, "at")} · {Field(entry, "stage")} · {line}");
                    if (line.StartsWith("TARGET ", StringComparison.Ordinal))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 7)
                        {
                            var host = line[7..colon].Trim();
                            var result = line[(colon + 1)..].Trim();
                            resolved[host] = result;
                        }
                    }
                    else if (line.StartsWith("Компьютеров обработано:", StringComparison.Ordinal))
                        summaryLine = line;
                }
            }
            foreach (var entry in targets.Where(item => watchedTargets.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
            {
                if (resolved.TryGetValue(entry.Name, out var result))
                {
                    var success = watchedUninstall ? result.Contains("удалён", StringComparison.OrdinalIgnoreCase)
                        : result.Contains("установлен", StringComparison.OrdinalIgnoreCase);
                    entry.Status = (success ? "Готово: " : "Ошибка: ") + result;
                }
                else if (status is "queued" or "scheduled")
                    entry.Status = states.GetValueOrDefault(status, status);
                else if (status == "running")
                    entry.Status = "Выполняется…";
                else if (status is "failed" && error.Length > 0)
                    entry.Status = "Ошибка: " + error;
                else if (status is "succeeded" or "completed")
                    entry.Status = summaryLine.Length > 0 ? summaryLine : "Готово";
            }
            logBox.Text = string.Join(Environment.NewLine, lines.TakeLast(120));
            logBox.SelectionStart = logBox.TextLength;
            logBox.ScrollToCaret();
            if (status is not ("scheduled" or "queued" or "running")) pollTimer.Stop();
        }
        finally { polling = false; }
    }

    private static string Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

internal sealed class InputDialog : Form
{
    private readonly TextBox input;

    public InputDialog(string title, string prompt, bool multiLine)
    {
        Text = title;
        Width = 500;
        Height = multiLine ? 240 : 170;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        input = new TextBox { Dock = DockStyle.Fill, Multiline = multiLine, ScrollBars = multiLine ? ScrollBars.Vertical : ScrollBars.None };
        if (!multiLine) input.Text = "";
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Width = 86 };
        var ok = new Button { Text = "Добавить", DialogResult = DialogResult.OK, Width = 96 };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        root.Controls.Add(new Label { Text = prompt, AutoSize = true, Margin = new Padding(0, 0, 0, 8) }, 0, 0);
        root.Controls.Add(input, 0, 1);
        root.Controls.Add(buttons, 0, 2);
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.Add(root);
        Shown += (_, _) => input.Focus();
    }

    public string Value => input.Text.Trim();
}

internal sealed class AdDialog : Form
{
    private readonly TextBox domainBox = new() { Width = 170, Text = Environment.UserDomainName };
    private readonly TextBox filterBox = new() { Width = 150 };
    private readonly ListBox listBox = new() { Dock = DockStyle.Fill, SelectionMode = SelectionMode.MultiExtended };
    private readonly Label info = new() { AutoSize = true, Text = "Нажмите «Найти», чтобы получить компьютеры домена." };

    public AdDialog()
    {
        Text = "Компьютеры Active Directory";
        Width = 620;
        Height = 440;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var search = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        search.Controls.Add(new Label { Text = "Домен", AutoSize = true, Margin = new Padding(2, 7, 4, 2) });
        search.Controls.Add(domainBox);
        search.Controls.Add(new Label { Text = "Начало имени", AutoSize = true, Margin = new Padding(10, 7, 4, 2) });
        search.Controls.Add(filterBox);
        var find = new Button { Text = "Найти", Width = 82, Height = 28 };
        var add = new Button { Text = "Добавить выбранные", Width = 170, Height = 30 };
        var cancel = new Button { Text = "Отмена", Width = 86, Height = 30, DialogResult = DialogResult.Cancel };
        find.Click += async (_, _) => await SearchAsync(find);
        add.Click += (_, _) =>
        {
            if (listBox.SelectedItems.Count == 0) { info.Text = "Выберите компьютеры в списке."; return; }
            DialogResult = DialogResult.OK;
            Close();
        };
        filterBox.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAsync(find); } };
        search.Controls.Add(find);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        bottom.Controls.Add(cancel);
        bottom.Controls.Add(add);
        root.Controls.Add(search, 0, 0);
        root.Controls.Add(info, 0, 1);
        root.Controls.Add(listBox, 0, 2);
        root.Controls.Add(bottom, 0, 3);
        AcceptButton = find;
        CancelButton = cancel;
        Controls.Add(root);
    }

    public IReadOnlyList<string> SelectedNames => listBox.SelectedItems.Cast<string>().ToArray();

    private async Task SearchAsync(Button find)
    {
        find.Enabled = false;
        info.Text = "Поиск компьютеров в домене…";
        try
        {
            var domain = domainBox.Text.Trim();
            var prefix = filterBox.Text.Trim();
            var names = await Task.Run(() => AdClient.ListComputers(domain, prefix));
            listBox.Items.Clear();
            foreach (var name in names) listBox.Items.Add(name);
            info.Text = names.Count == 0 ? "Компьютеры не найдены. Проверьте домен и начало имени."
                : $"Найдено компьютеров: {names.Count}. Выделите нужные (Ctrl/Shift) и нажмите «Добавить выбранные».";
        }
        catch (Exception error)
        {
            listBox.Items.Clear();
            info.Text = "Не удалось получить список: " + error.Message;
        }
        finally { find.Enabled = true; }
    }
}

internal static class AdClient
{
    private const int NerrSuccess = 0;
    private const int SvTypeWorkstation = 0x00000001;
    private const int SvTypeServer = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServerInfo101
    {
        public uint PlatformId;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public uint VersionMajor;
        public uint VersionMinor;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetServerEnum(string? server, uint level, out IntPtr buffer, uint preferredMaximumLength,
        out uint entriesRead, out uint totalEntries, uint serverType, string? domain, out uint resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    public static List<string> ListComputers(string domain, string prefix)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Список компьютеров домена доступен только в Windows.");
        var names = new List<string>();
        var code = NetServerEnum(null, 101, out var buffer, uint.MaxValue, out var read, out _, SvTypeWorkstation | SvTypeServer,
            string.IsNullOrWhiteSpace(domain) ? null : domain.Trim(), out _);
        if (code != NerrSuccess && code != 6118) // 6118: no entries
            throw new Win32Exception(code);
        try
        {
            if (buffer != IntPtr.Zero && read > 0)
            {
                var size = Marshal.SizeOf<ServerInfo101>();
                for (var i = 0; i < read; i++)
                {
                    var item = Marshal.PtrToStructure<ServerInfo101>(IntPtr.Add(buffer, i * size));
                    if (string.IsNullOrWhiteSpace(item.Name)) continue;
                    var name = item.Name.Trim();
                    if (prefix.Length == 0 || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
