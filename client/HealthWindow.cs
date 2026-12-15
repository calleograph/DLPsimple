using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace DLPsimple.Client;

internal sealed class HealthWindow : Form
{
    private static readonly Color Accent = Color.FromArgb(0x22, 0x55, 0xC5);
    private static readonly Color Ink = Color.FromArgb(0x12, 0x27, 0x46);
    private static readonly Color Muted = Color.FromArgb(0x44, 0x5E, 0x80);
    private static readonly Color HealthyColor = Color.FromArgb(0x08, 0x79, 0x5B);
    private static readonly Color WarningColor = Color.FromArgb(0x8B, 0x45, 0x13);

    private readonly TextBox address = new()
    {
        Dock = DockStyle.Fill, MaxLength = 512, AccessibleName = "Адрес консоли"
    };
    private readonly Button run = new() { Text = "Проверить", AutoSize = true, MinimumSize = new Size(120, 32) };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Top, Height = 4, Style = ProgressBarStyle.Marquee, Visible = false };
    private readonly Label headline = new()
    {
        Text = "Ожидает проверки", Font = new Font("Segoe UI", 12F, FontStyle.Bold), AutoSize = true,
        AccessibleName = "Результат проверки"
    };
    private readonly Label message = new()
    {
        Text = "Результат покажет состояние веб-сервиса на момент запроса.", AutoSize = true,
        ForeColor = Muted, Margin = new Padding(3, 4, 3, 10)
    };
    private readonly TableLayoutPanel details = new()
    {
        ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Visible = false
    };
    private readonly Button save = new() { Text = "Сохранить HTML", AutoSize = true, Enabled = false, MinimumSize = new Size(140, 32) };
    private readonly CheckBox includeAddress = new()
    {
        Text = "Включить адрес в отчёт", AutoSize = true, Margin = new Padding(12, 0, 0, 0)
    };
    private readonly Label feedback = new() { AutoSize = true, ForeColor = Muted, Margin = new Padding(3, 8, 3, 0) };

    private CancellationTokenSource? active;
    private HealthResult? result;

    public HealthWindow(string initialAddress)
    {
        Text = "DLPsimple — доступность консоли";
        Font = new Font("Segoe UI", 9.75F);
        BackColor = Color.FromArgb(0xEF, 0xF4, 0xFC);
        ForeColor = Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        StartPosition = FormStartPosition.CenterScreen;
        Width = 700;
        Height = 660;
        MinimumSize = new Size(480, 380);

        address.Text = initialAddress;
        address.TextChanged += AddressChanged;
        run.Click += RunClick;
        save.Click += SaveClick;

        details.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175F));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var addressRow = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1
        };
        addressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        addressRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var addressLabel = new Label
        {
            Text = "Адрес консоли", AutoSize = true, Font = new Font("Segoe UI", 9.75F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 5)
        };
        addressRow.Controls.Add(address, 0, 0);
        addressRow.Controls.Add(run, 1, 0);
        run.Margin = new Padding(8, 0, 0, 0);

        var addressCard = Card(new Control[]
        {
            addressLabel,
            addressRow,
            progress,
            new Label
            {
                Text = "Только HTTPS. Проверка начнётся после нажатия кнопки.", AutoSize = true, ForeColor = Muted,
                Margin = new Padding(0, 7, 0, 0)
            }
        });

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(save);
        actions.Controls.Add(includeAddress);
        includeAddress.Anchor = AnchorStyles.Left;
        includeAddress.Margin = new Padding(14, 6, 0, 0);

        var resultCard = Card(new Control[] { headline, message, details, actions, feedback });

        var content = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, Padding = new Padding(18, 12, 18, 14), BackColor = BackColor
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        content.Controls.Add(new Label
        {
            Text = "DLPsimple", AutoSize = true, ForeColor = Accent, Font = new Font("Segoe UI", 9.75F, FontStyle.Bold)
        }, 0, 0);
        content.Controls.Add(new Label
        {
            Text = "Доступность консоли", AutoSize = true, Font = new Font("Segoe UI", 18F, FontStyle.Bold),
            Margin = new Padding(0, 4, 0, 2)
        }, 0, 1);
        content.Controls.Add(new Label
        {
            Text = "Один запрос к /healthz. Без входа в систему и регистрации устройства.", AutoSize = true, ForeColor = Muted,
            Margin = new Padding(0, 0, 0, 14)
        }, 0, 2);
        content.Controls.Add(addressCard, 0, 3);
        content.Controls.Add(resultCard, 0, 4);
        content.Controls.Add(new Label
        {
            Text = "Результат хранится в памяти окна. В отчёт не включаются имя компьютера, учётная запись и тело ответа.",
            AutoSize = true, ForeColor = Muted, Margin = new Padding(2, 12, 0, 0)
        }, 0, 5);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(content);
        scroll.Resize += (_, _) => content.Width = Math.Max(1, scroll.ClientSize.Width - (content.VerticalScroll.Visible ? 0 : 0));
        Controls.Add(scroll);
        Shown += (_, _) => { address.Focus(); address.SelectAll(); };
    }

    private static Panel Card(Control[] children)
    {
        var stack = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, Dock = DockStyle.Top, BackColor = Color.White,
            Padding = new Padding(14, 12, 14, 12)
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        foreach (var child in children)
        {
            child.Dock = child is Label or ProgressBar ? DockStyle.Top : child.Dock;
            stack.Controls.Add(child);
        }
        return new Panel { AutoSize = true, Dock = DockStyle.Top, BackColor = Color.White, Padding = new Padding(0, 0, 0, 0), Controls = { stack } };
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        Width = Math.Min(Width, Math.Max(320, area.Width - 16));
        Height = Math.Min(Height, Math.Max(280, area.Height - 16));
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        if (Right > area.Right) Left = area.Right - Width;
        if (Bottom > area.Bottom) Top = area.Bottom - Height;
        if (Left < area.Left) Left = area.Left;
        if (Top < area.Top) Top = area.Top;
    }

    private void AddressChanged(object? sender, EventArgs e)
    {
        if (result is null) return;
        result = null;
        headline.Text = "Адрес изменён";
        headline.ForeColor = ForeColor;
        message.Text = "Проверьте новый адрес.";
        feedback.Text = "";
        details.Controls.Clear();
        details.RowStyles.Clear();
        details.RowCount = 0;
        details.Visible = false;
        save.Enabled = false;
        includeAddress.Checked = false;
    }

    private async void RunClick(object? sender, EventArgs e)
    {
        if (active != null) { active.Cancel(); return; }
        using var cts = new CancellationTokenSource();
        active = cts;
        var input = address.Text;
        result = null;
        address.ReadOnly = true;
        save.Enabled = false;
        run.Text = "Отменить";
        progress.Visible = true;
        headline.ForeColor = ForeColor;
        headline.Text = "Проверка HTTPS…";
        message.Text = "Ожидание ответа до 15 секунд.";
        feedback.Text = "";
        details.Controls.Clear();
        details.RowStyles.Clear();
        details.RowCount = 0;
        details.Visible = false;
        try
        {
            var checkedResult = await Task.Run(() => ConnectionHealth.CheckAsync(input, cts.Token));
            result = checkedResult;
            headline.Text = checkedResult.Summary;
            headline.ForeColor = checkedResult.Outcome == HealthOutcome.Healthy ? HealthyColor : WarningColor;
            message.Text = checkedResult.Note;
            if (checkedResult.Outcome == HealthOutcome.InvalidAddress) { address.Focus(); return; }
            var row = 0;
            foreach (var (label, text) in HealthReport.Rows(checkedResult, true).Skip(1))
            {
                details.RowCount = row + 1;
                details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                details.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Color.DarkSlateGray, Margin = new Padding(0, 3, 6, 3) }, 0, row);
                details.Controls.Add(new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI", 9.75F, FontStyle.Bold), Margin = new Padding(0, 3, 0, 3) }, 1, row);
                row++;
            }
            details.Visible = true;
            save.Enabled = true;
        }
        catch (Exception)
        {
            headline.Text = "Не удалось выполнить проверку";
            message.Text = "Проверьте доступность системных сетевых служб Windows.";
        }
        finally
        {
            active = null;
            address.ReadOnly = false;
            run.Text = "Проверить";
            progress.Visible = false;
        }
    }

    private void SaveClick(object? sender, EventArgs e)
    {
        if (result is null) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "Отчёт HTML|*.html",
            FileName = $"DLPsimple-Health-{result.Started:yyyyMMdd-HHmmss}.html"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dialog.FileName, HealthReport.Html(result, includeAddress.Checked), new UTF8Encoding(false));
            feedback.Text = "Отчёт сохранён.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            feedback.Text = "Не удалось записать файл. Выберите другую папку.";
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        active?.Cancel();
        base.OnFormClosed(e);
    }
}
