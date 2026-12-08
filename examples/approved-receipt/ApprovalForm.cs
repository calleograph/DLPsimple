using System.Drawing.Imaging;
using System.Text.Json;

namespace DLPsimple.ApprovedReceipt;

internal sealed class ApprovalForm : Form
{
    private readonly RequestStore store;
    private readonly AuditClient transport;
    private readonly ComboBox item = new() { Name = "catalog", DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Button approve = new() { Name = "approve", Text = "Согласовать заявку", AutoSize = true };
    private readonly Button resend = new() { Name = "resend", Text = "Повторить отправку события", AutoSize = true };
    private readonly Button next = new() { Name = "next", Text = "Новая заявка", AutoSize = true };
    private readonly TextBox eventId = new() { Name = "eventId", ReadOnly = true, Width = 328 };
    private readonly CheckBox consent = new() { Name = "consent", AutoSize = true, Text = "Разрешаю снимок показанной квитанции для дела" };
    private readonly TextBox ticket = new() { Name = "ticket", Width = 250, MaxLength = 64, UseSystemPasswordChar = true };
    private readonly Button sendImage = new() { Name = "sendImage", Text = "Снять и отправить квитанцию", AutoSize = true };
    private readonly Label status = new() { Name = "deliveryStatus", AutoSize = true, MaximumSize = new Size(596, 0) };

    private readonly Panel receipt = new() { Name = "approvedReceipt", Size = new Size(596, 179), BackColor = Color.White };
    private readonly Label requestNumber = new() { AutoSize = true, Font = new Font("Segoe UI", 17, FontStyle.Bold) };
    private readonly Label requestItem = new() { AutoSize = true };
    private readonly Label result = new() { AutoSize = true };
    private readonly Label approvedAt = new() { AutoSize = true };
    private ApprovedRequest? current;
    private bool sent;
    private bool busy;

    internal ApprovalForm(RequestStore store, AuditClient transport)
    {
        this.store = store;
        this.transport = transport;
        Text = "Согласование заявок · учебное приложение";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(686, 575);
        MinimumSize = new Size(680, 500);
        BackColor = Color.FromArgb(238, 243, 249);
        item.Items.AddRange(RequestItem.Catalog);
        item.SelectedIndex = 0;
        item.AccessibleName = "Тип оборудования";
        eventId.AccessibleName = "Идентификатор записи DLPsimple";
        ticket.AccessibleName = "Одноразовый код участника дела";
        receipt.AccessibleName = "Область квитанции, которая попадёт на снимок";
        status.AccessibleName = "Состояние передачи";

        var heading = new Label { Text = "Заявки на оборудование", AutoSize = true, Font = new Font("Segoe UI", 18, FontStyle.Bold) };
        var scope = new Label
        {
            Text = "Согласование сохраняет заявку и передаёт запись операции в DLPsimple.\n" +
                "Снимок отправляется отдельно по вашему разрешению и одноразовому коду.",
            AutoSize = true
        };
        var receiptCaption = new Label
        {
            Text = "Квитанция учебного приложения", Dock = DockStyle.Top, Height = 36,
            Padding = new Padding(12, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.White, BackColor = Color.FromArgb(24, 55, 105)
        };
        var details = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12, 14, 8, 8) };
        details.Controls.AddRange([requestNumber, requestItem, result, approvedAt]);
        receipt.Controls.Add(details);
        receipt.Controls.Add(receiptCaption);

        var content = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, Padding = new Padding(22, 16, 16, 16)
        };
        content.Controls.AddRange([heading, scope, Row(LabelFor("Оборудование"), item, approve, next), receipt,
            Row(LabelFor("Запись DLPsimple"), eventId), resend, consent, Row(LabelFor("Одноразовый код"), ticket),
            sendImage, status]);
        Controls.Add(content);

        approve.Click += async (_, _) => await Run(async () =>
        {
            current = store.Approve((RequestItem)item.SelectedItem!);
            Display(current);
            await Report();
        });
        resend.Click += async (_, _) => await Run(Report);
        consent.CheckedChanged += (_, _) => UpdateActions();
        ticket.TextChanged += (_, _) => UpdateActions();
        sendImage.Click += async (_, _) => await Run(UploadImage);
        next.Click += (_, _) => Display(null);
        FormClosing += (_, args) => args.Cancel = busy;

        Display(store.Latest);
    }

    private void Display(ApprovedRequest? request)
    {
        current = request;
        sent = false;
        consent.Checked = false;
        ticket.Clear();
        if (request is not null) item.SelectedItem = request.Item;
        eventId.Text = request?.Id.ToString("D") ?? "";
        requestNumber.Text = request?.Number ?? "Заявка на согласовании";
        requestItem.Text = request?.Item.Label ?? "Выберите оборудование для заявки.";
        result.Text = request is not null ? "Результат: согласовано" : "";
        approvedAt.Text = request is not null ? $"Время UTC: {request.ApprovedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}" : "";
        status.Text = request is null ? "Готово к согласованию." : "Заявка сохранена. Проверьте доставку события перед снимком.";
        UpdateActions();
    }

    private async Task Report()
    {
        if (current is null) return;
        status.Text = "Заявка сохранена. Передаём событие…";
        await transport.SendEvent(current);
        sent = true;
        status.Text = "Событие принято. Участник дела может разрешить снимок этой операции.";
    }

    private async Task UploadImage()
    {
        var code = ticket.Text;
        if (!CanUpload || current is null) return;

        consent.Checked = false;
        ticket.Clear();
        status.Text = "Передаём снимок показанной квитанции…";
        using var bitmap = new Bitmap(receipt.Width, receipt.Height);
        receipt.DrawToBitmap(bitmap, new Rectangle(Point.Empty, receipt.Size));
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        var id = await transport.SendReceipt(current.Id, code, output.ToArray());
        status.Text = $"Квитанция сохранена в деле. Материал {id:D}.";
    }

    private bool CanUpload => sent && consent.Checked && AuditClient.ValidCode(ticket.Text) && receipt.Visible &&
        WindowState != FormWindowState.Minimized;

    private void UpdateActions()
    {
        item.Enabled = !busy && current is null;
        approve.Enabled = item.Enabled;
        resend.Enabled = !busy && current is not null && !sent;
        next.Enabled = !busy && sent;
        consent.Enabled = !busy && sent;
        ticket.Enabled = !busy && sent;
        sendImage.Enabled = !busy && CanUpload;
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        UpdateActions();
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "Сервер не ответил вовремя. Повторите действие."; }
        catch (HttpRequestException) { status.Text = "Обмен с DLPsimple прерван. Проверьте доступность и ключ источника."; }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = error.Message;
        }
        finally
        {
            busy = false;
            UpdateActions();
        }
    }

    private static Label LabelFor(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 3, 0) };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        line.Controls.AddRange(controls);
        return line;
    }
}
