using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalentFlow.Application.Candidates;
using TalentFlow.Infrastructure.Scanning;

namespace TalentFlow.IntegrationTests.Scanning.Real;

/// <summary>
/// Explicitly skips real-daemon ClamAV tests when CLAMAV_HOST is not set, so they never pass silently.
/// Run with: docker compose --profile scan up -d clamav
///           CLAMAV_HOST=127.0.0.1 CLAMAV_PORT=3310 dotnet test tests/TalentFlow.IntegrationTests/TalentFlow.IntegrationTests.csproj --filter "Category=ClamAvReal"
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class ClamAvRealFactAttribute : FactAttribute
{
    public ClamAvRealFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAMAV_HOST")))
        {
            Skip = "CLAMAV_HOST is not set. Start the real ClamAV container (docker compose --profile scan up -d clamav) and set CLAMAV_HOST=127.0.0.1 CLAMAV_PORT=3310.";
        }
    }
}

/// <summary>
/// Integration tests for <see cref="ClamAvScanner"/> against a real ClamAV daemon (docker compose --profile scan).
/// Uses a fake TCP server ONLY for protocol-violation cases (truncated/invalid/oversized replies) that a healthy daemon does not emit.
/// </summary>
[Trait("Category", "ClamAvReal")]
public sealed class ClamAvRealDaemonTests
{
    private static (string Host, int Port) ResolveDaemonEndpoint()
    {
        var host = Environment.GetEnvironmentVariable("CLAMAV_HOST")?.Trim();
        Assert.False(string.IsNullOrWhiteSpace(host),
            "CLAMAV_HOST must be set (e.g. CLAMAV_HOST=127.0.0.1 CLAMAV_PORT=3310) to run real ClamAV daemon tests.");

        var rawPort = Environment.GetEnvironmentVariable("CLAMAV_PORT")?.Trim();
        if (string.IsNullOrEmpty(rawPort)) return (host!, 3310);

        Assert.True(int.TryParse(rawPort, out var port) && port is >= 1 and <= 65535,
            $"CLAMAV_PORT '{rawPort}' is invalid; expected an integer between 1 and 65535.");
        return (host!, port);
    }

    private static byte[] MakeCleanPdf(int paddingBytes = 0)
    {
        var body = "%PDF-1.4\n% TalentFlow real ClamAV clean test\n1 0 obj\n<< /Type /Catalog >>\nendobj\n";
        var pad = paddingBytes > 0 ? "% " + new string('A', paddingBytes) + "\n" : string.Empty;
        var trailer = "trailer\n<< /Root 1 0 R >>\n%%EOF\n";
        return Encoding.ASCII.GetBytes(body + pad + trailer);
    }

    /// <summary>
    /// Builds the standard 68-byte EICAR antivirus test string at runtime from parts so the literal signature is never stored on disk in the repository.
    /// </summary>
    private static byte[] BuildEicarBytes()
    {
        var eicar = string.Concat(
            "X5O!P%@AP",
            "[4\\PZX54",
            "(P^)7CC)",
            "7}$EICAR",
            "-STANDARD-",
            "ANTIVIRUS-",
            "TEST-FILE!",
            "$H+H*");
        var bytes = Encoding.ASCII.GetBytes(eicar);
        Assert.Equal(68, bytes.Length);
        return bytes;
    }

    [ClamAvRealFact]
    public async Task Real_daemon_scans_clean_PDF_as_Clean()
    {
        var (host, port) = ResolveDaemonEndpoint();
        var scanner = new ClamAvScanner(host, port, TimeSpan.FromSeconds(15));

        var outcome = await scanner.ScanAsync(MakeCleanPdf(), CancellationToken.None);

        Assert.Equal(ScanOutcome.Clean, outcome);
    }

    [ClamAvRealFact]
    public async Task Real_daemon_scans_runtime_assembled_EICAR_as_Infected()
    {
        var (host, port) = ResolveDaemonEndpoint();
        var scanner = new ClamAvScanner(host, port, TimeSpan.FromSeconds(15));

        var outcome = await scanner.ScanAsync(BuildEicarBytes(), CancellationToken.None);

        Assert.Equal(ScanOutcome.Infected, outcome);
    }

    [ClamAvRealFact]
    public async Task Real_daemon_short_timeout_fails_closed_as_Unavailable_never_Clean()
    {
        var (host, port) = ResolveDaemonEndpoint();
        // A 1-tick timeout cancels immediately inside ClamAvScanner's internal CTS (external ct stays uncancelled).
        var scanner = new ClamAvScanner(host, port, TimeSpan.FromTicks(1));

        var outcome = await scanner.ScanAsync(MakeCleanPdf(paddingBytes: 2 * 1024 * 1024), CancellationToken.None);

        Assert.Equal(ScanOutcome.Unavailable, outcome);
    }

    [ClamAvRealFact]
    public async Task Closed_port_daemon_unavailable_returns_Unavailable()
    {
        _ = ResolveDaemonEndpoint();
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var scanner = new ClamAvScanner("127.0.0.1", closedPort, TimeSpan.FromSeconds(2));
        var outcome = await scanner.ScanAsync(MakeCleanPdf(), CancellationToken.None);

        Assert.Equal(ScanOutcome.Unavailable, outcome);
    }

    [ClamAvRealFact]
    public async Task Invalid_or_truncated_daemon_replies_via_fake_tcp_server_fail_closed_as_Error()
    {
        _ = ResolveDaemonEndpoint();

        // 1. Truncated reply (missing NUL terminator)
        Assert.Equal(ScanOutcome.Error, await RunAgainstFakeProtocolServerAsync(
            async (stream, ct) => await stream.WriteAsync("stream: OK"u8.ToArray(), ct)));

        // 2. Empty reply (daemon closes immediately after receiving zINSTREAM)
        Assert.Equal(ScanOutcome.Error, await RunAgainstFakeProtocolServerAsync(
            (_, _) => Task.CompletedTask));

        // 3. Malformed / unexpected verdict string
        Assert.Equal(ScanOutcome.Error, await RunAgainstFakeProtocolServerAsync(
            async (stream, ct) => await stream.WriteAsync("stream: UNEXPECTED VERDICT\0"u8.ToArray(), ct)));

        // 4. Oversized non-terminated reply (> 1024 bytes without NUL)
        Assert.Equal(ScanOutcome.Error, await RunAgainstFakeProtocolServerAsync(
            async (stream, ct) => await stream.WriteAsync(Encoding.ASCII.GetBytes(new string('X', 2048)), ct)));
    }

    private static async Task<ScanOutcome> RunAgainstFakeProtocolServerAsync(Func<NetworkStream, CancellationToken, Task> respond)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                using var stream = client.GetStream();
                await ReadFullInstreamRequestAsync(stream, serverCts.Token);
                await respond(stream, serverCts.Token);
                await stream.FlushAsync(serverCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
        });

        try
        {
            var scanner = new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(3));
            return await scanner.ScanAsync(MakeCleanPdf(), CancellationToken.None);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    private static async Task ReadFullInstreamRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var cmd = new byte[10]; // "zINSTREAM\0"
        await stream.ReadExactlyAsync(cmd, ct);
        var lenBuf = new byte[4];
        var discard = new byte[64 * 1024];
        while (true)
        {
            await stream.ReadExactlyAsync(lenBuf, ct);
            var chunkLen = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
            if (chunkLen == 0) break;
            var remaining = checked((int)chunkLen);
            while (remaining > 0)
            {
                var n = await stream.ReadAsync(discard.AsMemory(0, Math.Min(remaining, discard.Length)), ct);
                if (n == 0) return;
                remaining -= n;
            }
        }
    }
}
