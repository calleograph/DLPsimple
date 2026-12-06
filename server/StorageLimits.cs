using Npgsql;

internal sealed class StorageLimits
{
    private readonly long maxDatabase = ReadLong("DLP_MAX_DATABASE_BYTES", 0);
    private readonly long reserve = checked(ReadLong("DLP_MIN_FREE_MIB", 512) * 1024 * 1024);
    private readonly SemaphoreSlim sampling = new(1);
    private Sample? last;

    internal async Task Check(NpgsqlConnection db, CancellationToken token)
    {
        if (Volatile.Read(ref last) is not { } sample || DateTime.UtcNow - sample.At > TimeSpan.FromSeconds(10))
        {
            await sampling.WaitAsync(token);
            try
            {
                sample = last;
                if (sample is null || DateTime.UtcNow - sample.At > TimeSpan.FromSeconds(10))
                {
                    var free = Drive().AvailableFreeSpace;
                    var size = maxDatabase > 0
                        ? await Store.Scalar<long>(db, "SELECT pg_database_size(current_database())") : 0;
                    sample = new Sample(DateTime.UtcNow, free, size);
                    Volatile.Write(ref last, sample);
                }
            }
            finally
            {
                sampling.Release();
            }
        }

        if (sample.Free < reserve || (maxDatabase > 0 && sample.Size >= maxDatabase))
            throw new RequestError("Достигнут порог хранилища. Освободите место или увеличьте допустимый объём.", 507);
    }

    internal long MaxDatabaseBytes => maxDatabase;
    internal long ReserveBytes => reserve;

    internal static DriveInfo Drive()
    {
        var path = Path.GetFullPath(Store.Setting("DLP_DATA_DIR") is { Length: > 0 } directory
            ? directory : "/var/lib/dlpsimple");
        return DriveInfo.GetDrives().Where(d =>
            path.StartsWith(d.Name, StringComparison.Ordinal) &&
            (d.Name.EndsWith(Path.DirectorySeparatorChar) || path.Length == d.Name.Length ||
             path[d.Name.Length] == Path.DirectorySeparatorChar)).OrderByDescending(d => d.Name.Length).First();
    }

    private static long ReadLong(string name, long fallback)
    {
        var raw = Store.Setting(name);
        if (raw.Length == 0) return fallback;
        return long.TryParse(raw, out var value) && value >= 0
            ? value
            : throw new InvalidOperationException($"Configure a nonnegative integer for {name}.");
    }

    private sealed record Sample(DateTime At, long Free, long Size);
}
