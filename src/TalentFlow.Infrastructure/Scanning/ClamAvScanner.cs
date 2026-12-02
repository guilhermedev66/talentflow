using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Scanning;

/// <summary>
/// ClamAV INSTREAM client over TCP. Host and port come ONLY from configuration (constructor), never from user input.
/// Transport availability and protocol verdict failures are distinguished; neither is treated as clean.
/// </summary>
public sealed class ClamAvScanner : IMalwareScanner
{
    public const int MaxContentBytes = 5 * 1024 * 1024 + 64 * 1024;
    private const int ChunkSize = 64 * 1024;
    private const int MaxResponseBytes = 1024;
    private readonly string _host;
    private readonly int _port;
    private readonly TimeSpan _timeout;

    public ClamAvScanner(string host, int port, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _host = host; _port = port; _timeout = timeout ?? TimeSpan.FromSeconds(10);
    }

    public ScannerMode Mode => ScannerMode.ClamAv;

    public async Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (content.Length == 0 || content.Length > MaxContentBytes) return ScanOutcome.Error;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(_host, _port, cts.Token);
            var stream = client.GetStream();
            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), cts.Token);
            var length = new byte[4];
            for (var offset = 0; offset < content.Length; offset += ChunkSize)
            {
                var chunk = content.Slice(offset, Math.Min(ChunkSize, content.Length - offset));
                BinaryPrimitives.WriteUInt32BigEndian(length, (uint)chunk.Length);
                await stream.WriteAsync(length, cts.Token);
                await stream.WriteAsync(chunk, cts.Token);
            }
            await stream.WriteAsync(new byte[4], cts.Token);   // zero-length terminator
            await stream.FlushAsync(cts.Token);

            // The reply to zINSTREAM is NUL terminated. Read until the terminator within a hard byte limit; no terminator
            // (truncated, oversized, empty, timeout) is never a verdict.
            var buffer = new byte[MaxResponseBytes];
            var read = 0;
            var terminator = -1;
            while (read < buffer.Length && terminator < 0)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token);
                if (n == 0) break;
                read += n;
                terminator = Array.IndexOf(buffer, (byte)0, 0, read);
            }
            if (terminator < 0) return ScanOutcome.Error;
            var text = Encoding.ASCII.GetString(buffer, 0, terminator);
            if (text == "stream: OK") return ScanOutcome.Clean;                       // ONLY the exact clean reply
            if (text.StartsWith("stream: ", StringComparison.Ordinal) && text.EndsWith(" FOUND", StringComparison.Ordinal)) return ScanOutcome.Infected;
            return ScanOutcome.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ScanOutcome.Unavailable; // scanner timeout; do not count as a file verdict
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException)
        {
            return ScanOutcome.Unavailable; // daemon/network unavailable; never surface details
        }
    }
}
