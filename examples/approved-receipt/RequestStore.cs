using System.Text.Json;

namespace DLPsimple.ApprovedReceipt;

internal sealed record RequestItem(string Code, string Label)
{
    internal static readonly RequestItem[] Catalog =
        [new("meeting-kit", "Комплект переговорной"), new("training-station", "Учебная рабочая станция")];

    public override string ToString() => Label;
}

internal sealed record ApprovedRequest(Guid Id, string ItemCode, DateTimeOffset ApprovedAt)
{
    internal string Number => "REQ-" + Id.ToString("N")[..8].ToUpperInvariant();
    internal RequestItem Item => RequestItem.Catalog.Single(item => item.Code == ItemCode);
}

internal sealed class RequestStore : IDisposable
{
    private readonly string path;
    private readonly FileStream lease;
    private readonly List<ApprovedRequest> approved;

    internal RequestStore(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "approvals.json");
        lease = new FileStream(Path.Combine(directory, "approvals.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            approved = File.Exists(path) ? JsonSerializer.Deserialize<List<ApprovedRequest>>(File.ReadAllText(path)) ?? [] : [];
            if (approved.Any(item => item.Id == Guid.Empty || item.ApprovedAt == default ||
                !RequestItem.Catalog.Any(choice => choice.Code == item.ItemCode)))
                throw new InvalidDataException("Журнал согласований содержит неизвестную заявку.");
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal ApprovedRequest? Latest => approved.Count == 0 ? null : approved[^1];

    internal ApprovedRequest Approve(RequestItem item)
    {
        var request = new ApprovedRequest(Guid.NewGuid(), item.Code, DateTimeOffset.UtcNow);
        var pending = path + ".tmp";
        try
        {
            using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, approved.Append(request));
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
            approved.Add(request);
            return request;
        }
        finally
        {
            File.Delete(pending);
        }
    }

    public void Dispose() => lease.Dispose();
}
