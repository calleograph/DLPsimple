using System.ComponentModel;
using System.IO.Compression;
using System.Net;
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
        var temp = Path.Combine(Path.GetTempPath(), $"dlp-tool-selftest-{Guid.NewGuid():N}");
        try
        {
            if (!TargetParser.ParseNames("PC-01, pc-02; PC-01\n192.168.1.5").SequenceEqual(["PC-01", "pc-02", "192.168.1.5"]))
                return false;
            if (!TargetParser.Expand("192.168.1.10-192.168.1.12").SequenceEqual(["192.168.1.10", "192.168.1.11", "192.168.1.12"]))
                return false;
            if (TargetParser.Expand("192.168.1.0/30").Count != 4 || !TargetParser.Expand("10.0.0.7/32").SequenceEqual(["10.0.0.7"]))
                return false;
            if (RemoteInstaller.SplitUser("PC-01", @".\admin") != ("admin", "PC-01") ||
                RemoteInstaller.SplitUser("PC-01", @"CORP\admin") != ("admin", "CORP") ||
                RemoteInstaller.SplitUser("PC-01", "admin@corp.test") != ("admin@corp.test", null) ||
                RemoteInstaller.SplitUser("PC-01", "admin") != ("admin", "PC-01"))
                return false;
            try { _ = TargetParser.Expand("192.168.1.5-192.168.1.4"); return false; }
            catch (ArgumentException) { }
            Directory.CreateDirectory(temp);
            var zip = Path.Combine(temp, "package.zip");
            var key = new string('a', 64);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("client.json").Open(), new UTF8Encoding(false)))
                    writer.Write("{\"serverUrl\":\"https://dlp.example.test/\",\"managedUi\":true,\"hidden\":false,\"enrollmentKey\":\"" + key + "\"}");
                archive.CreateEntry("DLPsimple-Setup-v0.37.0-win-x64.exe").Open().Dispose();
            }
            using var package = PackageLoader.Load(zip);
            return package.ServerOrigin == "https://dlp.example.test/" && package.Version == "0.37.0" &&
                   Path.GetFileName(package.InstallerPath) == "DLPsimple-Setup-v0.37.0-win-x64.exe";
        }
        catch { return false; }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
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

internal sealed class MainForm : Form
{
    private readonly TextBox packagePathBox = new() { Width = 430, ReadOnly = true, PlaceholderText = "Скачайте «Пакет агента» в разделе «Пакеты Windows»" };
    private readonly Button choosePackageButton = new() { Text = "Выбрать пакет…", Width = 126, Height = 30 };
    private readonly Label packageInfoLabel = new() { AutoSize = true, Text = "Пакет не выбран", ForeColor = SystemColors.GrayText, Margin = new Padding(4, 7, 2, 2) };
    private readonly TextBox userBox = new() { Width = 230, PlaceholderText = @"DOMAIN\Администратор или .\Администратор" };
    private readonly TextBox installPasswordBox = new() { Width = 160, UseSystemPasswordChar = true };
    private readonly BindingList<TargetEntry> targets = [];
    private readonly DataGridView grid = new();
    private readonly Button installButton = new() { Text = "Установить", Width = 110, Height = 32 };
    private readonly Button uninstallButton = new() { Text = "Удалить агент", Width = 130, Height = 32 };
    private readonly Label statusLabel = new() { AutoSize = true, Text = "Выберите пакет для установки или добавьте компьютеры для удаления и укажите локального администратора.", Anchor = AnchorStyles.Left };
    private readonly TextBox logBox = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window };

    private AgentPackage? package;
    private bool busy;

    public MainForm()
    {
        Text = "DLPsimple · установка и удаление агента";
        MinimumSize = new Size(1040, 720);
        Size = new Size(1180, 800);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AllowDrop = true;

        choosePackageButton.Click += async (_, _) => await Guard(ChoosePackageAsync);
        userBox.TextChanged += (_, _) => RefreshTargets();
        installButton.Click += async (_, _) => await Guard(() => RunOperationAsync(install: true));
        uninstallButton.Click += async (_, _) => await Guard(() => RunOperationAsync(install: false));
        FormClosing += (_, _) => package?.Dispose();

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10), RowCount = 6 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 3; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));

        root.Controls.Add(BuildPackage(), 0, 0);
        root.Controls.Add(BuildAccount(), 0, 1);
        root.Controls.Add(BuildTargetTools(), 0, 2);
        root.Controls.Add(BuildGrid(), 0, 3);
        root.Controls.Add(BuildActions(), 0, 4);
        root.Controls.Add(BuildLog(), 0, 5);
        Controls.Add(root);
        RefreshTargets();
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
        control.Margin = new Padding(2, 3, 8, 3);
        flow.Controls.Add(control);
    }

    private Control BuildPackage()
    {
        var flow = Flow();
        AddPair(flow, "Пакет агента", packagePathBox);
        choosePackageButton.Margin = new Padding(2, 3, 8, 3);
        flow.Controls.Add(choosePackageButton);
        flow.Controls.Add(packageInfoLabel);
        return Group("Сформированный пакет агента (ZIP из раздела «Пакеты Windows»)", flow, 62);
    }

    private Control BuildAccount()
    {
        var flow = Flow();
        AddPair(flow, "Локальный администратор", userBox);
        AddPair(flow, "Пароль", installPasswordBox);
        flow.Controls.Add(new Label
        {
            Text = "Подключение к компьютерам напрямую по SMB; пароль не сохраняется и очищается после операции",
            AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(4, 7, 2, 2)
        });
        return Group("Учётная запись администратора целевых компьютеров", flow, 62);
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
        grid.DataSource = targets;
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Статус", DataPropertyName = nameof(TargetEntry.Status), FillWeight = 26 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "IP", DataPropertyName = nameof(TargetEntry.Ip), FillWeight = 15 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Имя", DataPropertyName = nameof(TargetEntry.Name), FillWeight = 22 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Аутентификация", DataPropertyName = nameof(TargetEntry.Auth), FillWeight = 20 });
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
        return Group("Журнал", logBox, 150);
    }

    private void SetBusy(bool value)
    {
        busy = value;
        choosePackageButton.Enabled = installButton.Enabled = uninstallButton.Enabled = !value;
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

    private static string Friendly(Exception error) => error switch
    {
        FileNotFoundException => "файл пакета не найден",
        InvalidOperationException or ArgumentException => error.Message,
        IOException => "ошибка ввода-вывода: " + error.Message,
        _ => error.Message
    };

    private void AppendLog(string text)
    {
        logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }

    private void UpdateTarget(TargetEntry entry, string status)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => UpdateTarget(entry, status)));
            return;
        }
        entry.Status = status;
    }

    private void LogLine(string message)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => LogLine(message)));
            return;
        }
        AppendLog(message);
    }

    private string AccountDisplay => TargetParser.AccountDisplay(userBox.Text);

    private void RefreshTargets()
    {
        var account = AccountDisplay;
        var origin = package?.ServerOrigin ?? "";
        foreach (var target in targets)
        {
            target.Auth = account;
            target.Server = origin;
        }
    }

    private async Task ChoosePackageAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Пакет агента DLPsimple",
            Filter = "Пакет агента (*.zip)|*.zip|Установщик с client.json рядом (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SetBusy(true);
        statusLabel.Text = "Проверка пакета…";
        try
        {
            var loaded = await Task.Run(() => PackageLoader.Load(dialog.FileName));
            package?.Dispose();
            package = loaded;
            packagePathBox.Text = dialog.FileName;
            packageInfoLabel.Text = $"Версия {package.Version} · сервер {package.ServerOrigin}";
            packageInfoLabel.ForeColor = Color.DarkGreen;
            RefreshTargets();
            AppendLog($"Выбран пакет: {Path.GetFileName(dialog.FileName)} · версия {package.Version} · сервер {package.ServerOrigin}.");
            statusLabel.Text = $"Пакет готов. ПК в списке: {targets.Count}. Агент сам подключится к серверу после установки.";
        }
        finally { SetBusy(false); }
    }

    private void AddTargets(IEnumerable<string> names)
    {
        var added = 0;
        var seen = new HashSet<string>(targets.Select(item => item.Name), StringComparer.OrdinalIgnoreCase);
        var account = AccountDisplay;
        var origin = package?.ServerOrigin ?? "";
        foreach (var name in names)
        {
            if (!seen.Add(name)) continue;
            targets.Add(new TargetEntry(name) { Auth = account, Server = origin });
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
        var batch = targets.ToList();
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
            if (client.ConnectAsync(address, 445).Wait(TimeSpan.FromSeconds(2.5)) && client.Connected)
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

    private async Task RunOperationAsync(bool install)
    {
        if (targets.Count == 0) throw new InvalidOperationException("Добавьте хотя бы один компьютер.");
        if (install && package is null)
            throw new InvalidOperationException("Выберите сформированный пакет агента (.zip из раздела «Пакеты Windows»).");
        if (userBox.Text.Trim().Length == 0 || installPasswordBox.Text.Length == 0)
            throw new InvalidOperationException("Введите учётную запись и пароль администратора целевых компьютеров.");
        var account = AccountDisplay;
        var origin = package?.ServerOrigin ?? "";
        var batch = targets.ToList();
        if (!install)
        {
            var confirm = MessageBox.Show(this,
                $"Удалить агент DLPsimple на компьютерах: {batch.Count}?\n\nБудут удалены файлы агента, служба, задачи автообновления и автозапуск. Файл client.json и общая регистрация сохранятся.",
                "Удаление агента", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (confirm != DialogResult.OK) return;
        }
        var hostUser = userBox.Text.Trim();
        var password = installPasswordBox.Text;
        foreach (var entry in batch)
        {
            entry.Auth = account;
            entry.Server = origin;
            entry.Status = install ? "Установка…" : "Удаление…";
        }
        SetBusy(true);
        var ok = 0;
        try
        {
            using var semaphore = new SemaphoreSlim(4);
            var results = await Task.WhenAll(batch.Select(async entry =>
            {
                await semaphore.WaitAsync();
                try
                {
                    return await Task.Run(() =>
                    {
                        var result = RemoteInstaller.Execute(entry.Name, package, hostUser, password, uninstall: !install,
                            status => UpdateTarget(entry, status),
                            message => LogLine($"{entry.Name}: {message}"));
                        return (entry, result);
                    });
                }
                finally { semaphore.Release(); }
            }));
            foreach (var (entry, result) in results)
            {
                entry.Status = result.Ok
                    ? (install ? "Установлено: " : "Удалено: ") + result.Message
                    : "Ошибка: " + result.Message;
                if (result.Ok) ok++;
                AppendLog($"{entry.Name}: {(result.Ok ? "" : "ошибка — ")}{result.Message}.");
            }
            statusLabel.Text = $"{(install ? "Установлено" : "Удалено")}: {ok} из {batch.Count}";
            AppendLog($"Итог: {(install ? "установлено" : "удалено")} {ok} из {batch.Count}.");
            installPasswordBox.Clear();
        }
        finally { SetBusy(false); }
    }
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
                    var item = Marshal.PtrToStructure<ServerInfo101>(IntPtr.Add(buffer, (int)(i * size)));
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
