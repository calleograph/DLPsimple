using System.Diagnostics;

internal static class LocalTools
{
    internal static async Task<byte[]> Run(string executable, string[] arguments, byte[] input, int outputLimit,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        using var child = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
            child.StartInfo.ArgumentList.Add(argument);
        try
        {
            if (!child.Start())
                throw new LocalToolError();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new LocalToolError();
        }
        try
        {
            // Kill on timeout or output overflow, even if the child has blocked on another pipe.
            var output = ReadLimited(child.StandardOutput.BaseStream, outputLimit, limit);
            var errors = ReadLimited(child.StandardError.BaseStream, 64 * 1024, limit);
            var write = WriteInput(child, input, limit.Token);
            var exit = child.WaitForExitAsync(limit.Token);
            await Task.WhenAll(output, errors, write, exit);
            if (child.ExitCode != 0)
                throw new LocalToolError();
            return await output;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new LocalToolError();
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<byte[]> ReadLimited(Stream stream, int maximum, CancellationTokenSource limit)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (await stream.ReadAsync(buffer, limit.Token) is var length && length > 0)
        {
            if (output.Length + length > maximum)
            {
                await limit.CancelAsync();
                throw new LocalToolError();
            }
            output.Write(buffer, 0, length);
        }
        return output.ToArray();
    }

    private static async Task WriteInput(Process child, byte[] buffer, CancellationToken token)
    {
        try { await child.StandardInput.BaseStream.WriteAsync(buffer, token); }
        finally { child.StandardInput.Close(); }
    }
}

internal sealed class LocalToolError : Exception;
