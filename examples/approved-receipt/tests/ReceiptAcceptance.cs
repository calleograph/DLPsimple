using System.Collections.Concurrent;
using System.Drawing;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DLPsimple.ApprovedReceipt.Tests;

internal static class ReceiptAcceptance
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var state = Directory.CreateTempSubdirectory("dlpsimple-native-receipt-").FullName;
        try
        {
            using var fixture = new Fixture();
            fixture.CheckTls();
            using var transport = fixture.Client();
            ApprovedRequest saved;
            using (var store = new RequestStore(state))
            using (var form = new ApprovalForm(store, transport))
            {
                Exception? failure = null;
                form.Shown += async (_, _) =>
                {
                    try { await RunForm(form, store, fixture); }
                    catch (Exception error) { failure = error; }
                    finally { form.Close(); Application.ExitThread(); }
                };
                Application.Run(form);
                if (failure is not null) throw new InvalidOperationException("Native approval scenario failed.", failure);
                saved = store.Latest ?? throw new InvalidOperationException("Approval was not committed.");
            }
            using (var reopened = new RequestStore(state))
                Require(reopened.Latest == saved, "Reopening the app preserves the original state transition and event ID.");
            if (args.Length == 1) fixture.Export(args[0], saved);
            else if (args.Length > 1) throw new ArgumentException("Pass just the optional evidence directory.");
            Console.WriteLine("Native WinForms approval, persisted state, consent gating, restricted PNG and HTTPS passed.");
            return 0;
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    private static async Task RunForm(ApprovalForm form, RequestStore store, Fixture fixture)
    {
        var catalog = Find<ComboBox>(form, "catalog");
        var approve = Find<Button>(form, "approve");
        var resend = Find<Button>(form, "resend");
        var consent = Find<CheckBox>(form, "consent");
        var ticket = Find<TextBox>(form, "ticket");
        var send = Find<Button>(form, "sendImage");
        var receipt = Find<Panel>(form, "approvedReceipt");
        var status = Find<Label>(form, "deliveryStatus");
        ticket.BackColor = Color.Magenta;
        Require(receipt.Visible && approve.Enabled && !send.Enabled && store.Latest is null, "The draft is visible without audit image permission.");
        Require(fixture.EventCalls.IsEmpty && fixture.ImageCalls.IsEmpty, "Opening the window sends neither an event nor a snapshot.");

        catalog.SelectedIndex = 1;
        approve.PerformClick();
        try
        {
            await WaitFor(() => resend.Enabled && status.Text.Contains("не принял событие", StringComparison.Ordinal), "discarded audit response");
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException($"Form status: {status.Text}; requests: {fixture.EventCalls.Count}.", error);
        }
        var approved = store.Latest ?? throw new InvalidOperationException("Clicking approve did not persist the business state.");
        Require(approved.ItemCode == "training-station" && Find<TextBox>(form, "eventId").Text == approved.Id.ToString("D"),
            "The selected catalog item and stable operation ID are committed and visible.");
        Require(!send.Enabled, "An unaccepted event cannot be photographed.");
        resend.PerformClick();
        await WaitFor(() => consent.Enabled && status.Text.StartsWith("Событие принято.", StringComparison.Ordinal), "event accepted on explicit retry");
        var events = fixture.EventCalls.ToArray();
        Require(events.Length == 2 && events[0].GetRawText() == events[1].GetRawText(), "Retry sends exactly the committed event again.");
        Require(events[1].GetProperty("id").GetGuid() == approved.Id && events[1].GetProperty("action").GetString() == "request-approved" &&
            events[1].GetProperty("occurredAt").GetDateTimeOffset() == approved.ApprovedAt && !events[1].TryGetProperty("account", out _),
            "The audit action has the committed operation's ID and time without an inferred sign-in.");

        ticket.Text = fixture.AcceptedTicket;
        Require(!send.Enabled && fixture.ImageCalls.IsEmpty, "A ticket alone cannot take a snapshot.");
        consent.Checked = true;
        ticket.Text = "invalid";
        Require(!send.Enabled && fixture.ImageCalls.IsEmpty, "An invalid code cannot trigger an upload.");
        ticket.Text = fixture.WrongEventTicket;
        Require(send.Enabled && fixture.ImageCalls.IsEmpty, "Providing consent and a code still requires a separate click.");
        send.PerformClick();
        await WaitFor(() => consent.Enabled && status.Text.StartsWith("Разрешение недействительно", StringComparison.Ordinal), "wrong case event denied");
        Require(fixture.ImageCalls.TryPeek(out var wrong) && wrong == approved.Id && fixture.Png is null,
            "The sink checks operation identity before accepting the PNG.");

        consent.Checked = true;
        ticket.Text = fixture.AcceptedTicket;
        send.PerformClick();
        await WaitFor(() => status.Text.Contains(fixture.MaterialId.ToString("D"), StringComparison.Ordinal), "approved PNG accepted");
        Require(!consent.Checked && ticket.Text.Length == 0 && !send.Enabled, "The receipt action clears the one-time authorization from the form.");
        var png = fixture.Png ?? throw new InvalidOperationException("No PNG body received.");
        using var bitmap = new Bitmap(new MemoryStream(png));
        Require(bitmap.Size == receipt.Size && CountPixels(bitmap, color => color.ToArgb() == Color.Magenta.ToArgb()) == 0,
            "The PNG dimensions and pixels come only from the app-owned receipt control.");
        Require(CountPixels(bitmap, color => color.ToArgb() == Color.FromArgb(24, 55, 105).ToArgb()) > 100 &&
            CountPixels(bitmap, color => color.R < 100 && color.G < 100 && color.B < 100, skipTop: 40) > 80,
            "The native PNG contains the receipt header and rendered text below it.");

        consent.Checked = true;
        ticket.Text = fixture.AcceptedTicket;
        send.PerformClick();
        await WaitFor(() => consent.Enabled && status.Text.StartsWith("Разрешение недействительно", StringComparison.Ordinal), "one-time replay rejected");
        Require(fixture.ImageCalls.Count == 3 && ReferenceEquals(fixture.Png, png), "A replay cannot change the accepted image.");
    }

    private static int CountPixels(Bitmap bitmap, Func<Color, bool> matches, int skipTop = 0)
    {
        var count = 0;
        for (var y = skipTop; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            if (matches(bitmap.GetPixel(x, y))) count++;
        return count;
    }

    private static T Find<T>(Control control, string name) where T : Control => (T)control.Controls.Find(name, true).Single();

    private static async Task WaitFor(Func<bool> ready, string step)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!ready())
        {
            Require(DateTime.UtcNow < deadline, $"Timed out: {step}.");
            await Task.Delay(20);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly RSA certificateKey = RSA.Create(2048);
        private readonly X509Certificate2 certificate;
        private readonly WebApplication server;
        private readonly string key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        private int reported;
        private int consumed;
        internal ConcurrentQueue<JsonElement> EventCalls { get; } = new();
        internal ConcurrentQueue<Guid> ImageCalls { get; } = new();
        internal string AcceptedTicket { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        internal string WrongEventTicket { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        internal Guid MaterialId { get; } = Guid.NewGuid();
        internal byte[]? Png { get; private set; }

        internal Fixture()
        {
            var request = new CertificateRequest("CN=DLPsimple native visual test", certificateKey, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            // Schannel needs an imported key container for the loopback server certificate.
            var pkcs12 = ephemeral.Export(X509ContentType.Pkcs12, "");
            try { certificate = X509CertificateLoader.LoadPkcs12(pkcs12, "", X509KeyStorageFlags.DefaultKeySet); }
            finally { CryptographicOperations.ZeroMemory(pkcs12); }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            server = builder.Build();
            server.MapGet("/healthz", () => Results.NoContent());
            server.MapPost("/api/v1/device/events", (Delegate)ReadEvent);
            server.MapPost("/api/v1/device/visual-material", (Delegate)ReadImage);
            server.StartAsync().GetAwaiter().GetResult();
        }

        internal AuditClient Client() => new(new Uri(server.Urls.Single()), key, PinnedTransport());

        internal void CheckTls()
        {
            using var http = new HttpClient(PinnedTransport()) { BaseAddress = new Uri(server.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
            using var response = http.GetAsync("/healthz").GetAwaiter().GetResult();
            Require(response.StatusCode == HttpStatusCode.NoContent, "Windows loopback HTTPS preflight failed.");
        }

        private HttpClientHandler PinnedTransport() => new()
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer is not null &&
                CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), certificate.GetCertHash(HashAlgorithmName.SHA256))
        };

        private bool Authenticated(HttpContext http) => http.Request.Headers.Authorization == $"Bearer {key}";

        private async Task<IResult> ReadEvent(HttpContext http)
        {
            if (!Authenticated(http)) return Results.Unauthorized();
            using var body = await JsonDocument.ParseAsync(http.Request.Body);
            EventCalls.Enqueue(body.RootElement.GetProperty("events").EnumerateArray().Single().Clone());
            var approved = Interlocked.Increment(ref reported) == 2;
            return Results.Json(new { accepted = approved ? 1 : 0, discarded = approved ? 0 : 1, duplicates = 0 });
        }

        private async Task<IResult> ReadImage(HttpContext http)
        {
            if (!Authenticated(http)) return Results.Unauthorized();
            if (!Guid.TryParse(http.Request.Headers["X-DLP-Visual-Event"], out var eventId)) return Results.BadRequest();
            ImageCalls.Enqueue(eventId);
            var token = http.Request.Headers["X-DLP-Visual-Ticket"].ToString();
            if (token == WrongEventTicket) return Results.StatusCode(403);
            if (token != AcceptedTicket || Interlocked.Exchange(ref consumed, 1) == 1) return Results.Unauthorized();
            if (!EventCalls.TryPeek(out var recorded) || eventId != recorded.GetProperty("id").GetGuid() ||
                http.Request.ContentType != "image/png" || http.Request.ContentLength is not > 32)
                return Results.BadRequest();
            using var bytes = new MemoryStream();
            await http.Request.Body.CopyToAsync(bytes);
            Png = bytes.ToArray();
            return Results.Json(new { id = MaterialId }, statusCode: 201);
        }

        internal void Export(string directory, ApprovedRequest request)
        {
            Directory.CreateDirectory(directory);
            var png = Png ?? throw new InvalidOperationException("No verified PNG to export.");
            File.WriteAllBytes(Path.Combine(directory, "native-receipt.png"), png);
            File.WriteAllText(Path.Combine(directory, "native-event.json"), EventCalls.Last().GetRawText());
            File.WriteAllText(Path.Combine(directory, "native-provenance.json"), JsonSerializer.Serialize(new
            {
                operation = request.Id,
                request.ItemCode,
                sourceMachine = Environment.MachineName,
                os = Environment.OSVersion.VersionString,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(png)),
                capture = "Windows Forms Control.DrawToBitmap",
                transport = "Authenticated Windows loopback HTTPS fixture"
            }));
        }

        public void Dispose()
        {
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            certificate.Dispose();
            certificateKey.Dispose();
        }
    }
}
