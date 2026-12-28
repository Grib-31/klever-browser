using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace Klever;

// External links are a separate launch mode. Never treat a link as a command,
// a script, a file or a request to change the selected search provider.
static class ExternalLinks
{
    const int MaxBytes = 32768;
    internal static string? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || c == '"') ||
            Encoding.UTF8.GetByteCount(value) > MaxBytes ||
            !Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") ||
            u.Host.Length == 0 || u.UserInfo.Length != 0 || u.Host.Equals("ui.klever.invalid", StringComparison.OrdinalIgnoreCase))
            return null;
        // The channel transports the canonical URI, which may expand percent-encoded Unicode.
        string normalized = u.AbsoluteUri;
        return Encoding.UTF8.GetByteCount(normalized) <= MaxBytes ? normalized : null;
    }

    internal static string PipeName(string instance) =>
        instance.Replace(@"Local\", "", StringComparison.Ordinal) + "_links_" + Process.GetCurrentProcess().SessionId;

    internal static async Task<bool> SendAsync(string name, string url)
    {
        if (Parse(url) is not { } valid) return false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            byte[] data = Encoding.UTF8.GetBytes(valid);
            await pipe.WriteAsync(BitConverter.GetBytes(data.Length), limit.Token).ConfigureAwait(false);
            await pipe.WriteAsync(data, limit.Token).ConfigureAwait(false);
            await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            byte[] reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, limit.Token).ConfigureAwait(false);
            return reply[0] == 1;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task ListenAsync(string name, Func<string, CancellationToken, Task<bool>> receive, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(TimeSpan.FromSeconds(4));
                byte[] size = new byte[4];
                await pipe.ReadExactlyAsync(size, limit.Token).ConfigureAwait(false);
                int length = BitConverter.ToInt32(size);
                if (length is <= 0 or > MaxBytes) continue;
                byte[] data = new byte[length];
                await pipe.ReadExactlyAsync(data, limit.Token).ConfigureAwait(false);
                var url = Parse(new UTF8Encoding(false, true).GetString(data));
                bool accepted = url != null && await receive(url, limit.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, limit.Token).ConfigureAwait(false);
                await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or DecoderFallbackException)
            {
                if (stop.IsCancellationRequested) return;
                await Task.Delay(50, stop).ConfigureAwait(false);
            }
        }
    }
}
