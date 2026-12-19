using System.Drawing;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace DLPsimple.Client;

internal sealed record CapturedMedia(
    string Category, string Source, string Action, string FileName, string MediaType, string Format,
    byte[] Data, int DurationMs, int Width, int Height, int Frames, string? Application, int PolicyVersion,
    DateTime OccurredAt);

internal sealed class MediaCaptureCoordinator : IDisposable
{
    private sealed class Worker
    {
        public required CancellationTokenSource Cancellation { get; init; }
        public required string Signature { get; init; }
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Worker> workers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> statuses = new(StringComparer.Ordinal)
    {
        ["video"] = "disabled", ["camera"] = "disabled", ["microphone"] = "disabled"
    };
    private readonly Action<CapturedMedia> publish;
    private readonly Action<string[]> indicator;
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;

    public MediaCaptureCoordinator(Action<CapturedMedia> publish, Action<string[]> indicator)
    {
        this.publish = publish;
        this.indicator = indicator;
    }

    public string Status(string channel)
    {
        lock (gate)
            return statuses.GetValueOrDefault(channel, "disabled");
    }

    public void Observe(ClientPolicy? policy)
    {
        lock (gate)
        {
            if (disposed)
                return;
            foreach (var channel in new[] { "video", "camera", "microphone" })
            {
                var allowed = policy is { Enabled: true } && policy.Allows(channel);
                if (!allowed)
                {
                    StopLocked(channel);
                    statuses[channel] = "disabled";
                    continue;
                }
                var signature = Signature(policy!, channel);
                if (workers.TryGetValue(channel, out var existing) && existing.Signature == signature)
                    continue;
                StopLocked(channel);
                var worker = new Worker
                {
                    Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token),
                    Signature = signature
                };
                workers[channel] = worker;
                statuses[channel] = "ready";
                var current = worker;
                var activePolicy = policy!;
                current.Task = Task.Run(() => RunAsync(activePolicy, channel, current, current.Cancellation.Token));
            }
        }
        NotifyIndicator();
    }

    private void StopLocked(string channel)
    {
        if (!workers.Remove(channel, out var worker))
            return;
        try { worker.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        worker.Cancellation.Dispose();
    }

    private static string Signature(ClientPolicy policy, string channel) => channel switch
    {
        "video" => FormattableString.Invariant($"{policy.Version}|v|{policy.VideoDurationSeconds}|{policy.VideoIntervalSeconds}|{policy.VideoFrameIntervalMs}|{policy.VideoJpegQuality}|{policy.VideoMaxSide}|{policy.VideoMaxBytes}|{policy.VideoTarget}"),
        "camera" => FormattableString.Invariant($"{policy.Version}|c|{policy.CameraDurationSeconds}|{policy.CameraIntervalSeconds}|{policy.CameraFrameIntervalMs}|{policy.CameraJpegQuality}|{policy.CameraMaxSide}|{policy.CameraMaxBytes}"),
        _ => FormattableString.Invariant($"{policy.Version}|m|{policy.MicrophoneDurationSeconds}|{policy.MicrophoneIntervalSeconds}|{policy.MicrophoneSampleRate}|{policy.MicrophoneMaxBytes}")
    };

    private void SetStatus(string channel, Worker worker, string status)
    {
        var changed = false;
        lock (gate)
        {
            if (workers.TryGetValue(channel, out var current) && ReferenceEquals(current, worker) && statuses[channel] != status)
            {
                statuses[channel] = status;
                changed = true;
            }
        }
        if (changed)
            NotifyIndicator();
    }

    private async Task RunAsync(ClientPolicy policy, string channel, Worker worker, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var at = DateTime.UtcNow;
                switch (channel)
                {
                    case "video":
                    {
                        SetStatus(channel, worker, "recording");
                        var recorded = ScreenVideoRecorder.Record(policy.VideoDurationSeconds * 1000,
                            policy.VideoFrameIntervalMs, policy.VideoJpegQuality, policy.VideoMaxSide,
                            policy.VideoMaxBytes, policy.VideoTarget, token);
                        if (recorded is null)
                        {
                            SetStatus(channel, worker, "capture-unavailable");
                            await Task.Delay(TimeSpan.FromSeconds(10), token);
                            continue;
                        }
                        var bytes = MediaContainer.BuildVideo(recorded.Width, recorded.Height,
                            recorded.DurationMs, recorded.Frames);
                        if (!token.IsCancellationRequested)
                            publish(new CapturedMedia("video", "windows-video", "video-recorded",
                                MediaContainer.FileName("video", at), MediaContainer.VideoMediaType,
                                MediaContainer.VideoFormat, bytes, recorded.DurationMs, recorded.Width,
                                recorded.Height, recorded.Frames.Count, recorded.Application, policy.Version, at));
                        SetStatus(channel, worker, "ready");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, policy.VideoIntervalSeconds)), token);
                        break;
                    }
                    case "camera":
                    {
                        SetStatus(channel, worker, "recording");
                        var recorded = CameraRecorder.Record(policy.CameraDurationSeconds * 1000,
                            policy.CameraFrameIntervalMs, policy.CameraJpegQuality, policy.CameraMaxSide,
                            policy.CameraMaxBytes, token);
                        if (recorded is null)
                        {
                            SetStatus(channel, worker, "camera-unavailable");
                            await Task.Delay(TimeSpan.FromSeconds(10), token);
                            continue;
                        }
                        var bytes = MediaContainer.BuildVideo(recorded.Width, recorded.Height,
                            recorded.DurationMs, recorded.Frames);
                        if (!token.IsCancellationRequested)
                            publish(new CapturedMedia("camera", "windows-camera", "camera-recorded",
                                MediaContainer.FileName("camera", at), MediaContainer.VideoMediaType,
                                MediaContainer.VideoFormat, bytes, recorded.DurationMs, recorded.Width,
                                recorded.Height, recorded.Frames.Count, ScreenVideoRecorder.ForegroundApplication(),
                                policy.Version, at));
                        SetStatus(channel, worker, "ready");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, policy.CameraIntervalSeconds)), token);
                        break;
                    }
                    default:
                    {
                        SetStatus(channel, worker, "recording");
                        var recorded = MicrophoneRecorder.Record(policy.MicrophoneDurationSeconds * 1000,
                            policy.MicrophoneSampleRate, policy.MicrophoneMaxBytes, token);
                        if (recorded is null)
                        {
                            SetStatus(channel, worker, "microphone-unavailable");
                            await Task.Delay(TimeSpan.FromSeconds(10), token);
                            continue;
                        }
                        var wav = MediaContainer.BuildWav(recorded.Pcm, recorded.SampleRate);
                        if (wav.Length > policy.MicrophoneMaxBytes)
                            wav = wav[..policy.MicrophoneMaxBytes];
                        if (!token.IsCancellationRequested)
                            publish(new CapturedMedia("microphone", "windows-microphone", "microphone-recorded",
                                MediaContainer.FileName("microphone", at), MediaContainer.AudioMediaType,
                                MediaContainer.AudioFormat, wav, recorded.DurationMs, 0, 0, 0,
                                ScreenVideoRecorder.ForegroundApplication(), policy.Version, at));
                        SetStatus(channel, worker, "ready");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, policy.MicrophoneIntervalSeconds)), token);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            SetStatus(channel, worker, "capture-write-failed");
        }
    }

    private void NotifyIndicator()
    {
        string[] active;
        lock (gate)
            active = statuses.Where(pair => pair.Value == "recording").Select(pair => pair.Key).ToArray();
        try { indicator(active); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            foreach (var channel in workers.Keys.ToArray())
                StopLocked(channel);
            foreach (var key in statuses.Keys.ToArray())
                statuses[key] = "disabled";
        }
        lifetime.Cancel();
        lifetime.Dispose();
        NotifyIndicator();
    }
}

internal sealed class RecordingIndicator : Form
{
    private readonly Label label = new()
    {
        Dock = DockStyle.Fill,
        ForeColor = Color.White,
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Segoe UI", 10f, FontStyle.Bold)
    };
    private readonly Dictionary<string, string> names = new(StringComparer.Ordinal)
    {
        ["video"] = "видео экрана", ["camera"] = "камера", ["microphone"] = "микрофон"
    };

    public RecordingIndicator()
    {
        Text = "DLPsimple — запись";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(176, 24, 24);
        Size = new Size(460, 38);
        Controls.Add(label);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000 | 0x00000080;
            return parameters;
        }
    }

    public void UpdateChannels(string[] channels)
    {
        if (channels.Length == 0)
        {
            if (Visible)
                Hide();
            return;
        }
        label.Text = "● Идёт запись: " + string.Join(", ", channels.Select(channel => names.GetValueOrDefault(channel, channel)));
        var working = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(Math.Max(0, working.Right - Width - 16), working.Top + 16);
        if (!Visible)
            Show();
        TopMost = true;
    }
}
