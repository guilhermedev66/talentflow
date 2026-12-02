using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalentFlow.Application.Candidates;
using TalentFlow.Infrastructure.Scanning;

namespace TalentFlow.UnitTests.Scanning;

public sealed class ClamAvScannerTests
{
    private sealed record Captured(string Command, List<int> ChunkSizes, int TotalBytes, bool Terminated);

    /// <summary>Fake clamd: reads the INSTREAM framing and answers with the given bytes (or closes/stays silent).</summary>
    private static async Task<(int Port, Task<Captured?> Server, TcpListener Listener)> StartAsync(byte[]? reply, bool respond = true, bool closeImmediately = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run<Captured?>(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            if (closeImmediately) return null;
            var command = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(one) == 0) return null;
                command.Add(one[0]);
                if (one[0] == 0) break;
            }
            var sizes = new List<int>();
            var total = 0;
            var terminated = false;
            var header = new byte[4];
            while (true)
            {
                await ReadExactAsync(stream, header);
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
                if (size == 0) { terminated = true; break; }
                var data = new byte[size];
                await ReadExactAsync(stream, data);
                sizes.Add(size); total += size;
            }
            if (respond && reply is not null) await stream.WriteAsync(reply);
            else if (!respond) await Task.Delay(TimeSpan.FromSeconds(5));
            return new Captured(Encoding.ASCII.GetString(command.ToArray()), sizes, total, terminated);
        });
        return (port, server, listener);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }

    private static byte[] Reply(string text) => Encoding.ASCII.GetBytes(text + "\0");

    [Fact]
    public async Task Ok_reply_is_clean_and_framing_is_correct()
    {
        var (port, server, listener) = await StartAsync(Reply("stream: OK"));
        try
        {
            var content = new byte[150_000];
            var outcome = await new ClamAvScanner("127.0.0.1", port).ScanAsync(content, CancellationToken.None);
            Assert.Equal(ScanOutcome.Clean, outcome);
            var captured = (await server)!;
            Assert.Equal("zINSTREAM\0", captured.Command);
            Assert.Equal([65536, 65536, 18928], captured.ChunkSizes);
            Assert.Equal(150_000, captured.TotalBytes);
            Assert.True(captured.Terminated);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Found_reply_is_infected()
    {
        var (port, server, listener) = await StartAsync(Reply("stream: Eicar-Test-Signature FOUND"));
        try { Assert.Equal(ScanOutcome.Infected, await new ClamAvScanner("127.0.0.1", port).ScanAsync(new byte[100], CancellationToken.None)); await server; }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Error_reply_is_error()
    {
        var (port, server, listener) = await StartAsync(Reply("stream: ERROR"));
        try { Assert.Equal(ScanOutcome.Error, await new ClamAvScanner("127.0.0.1", port).ScanAsync(new byte[100], CancellationToken.None)); await server; }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Server_that_refuses_to_read_the_request_is_unavailable()
    {
        var (port, server, listener) = await StartAsync(null, closeImmediately: true);
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port).ScanAsync(new byte[100], CancellationToken.None);
            // Platform-dependent on the wire: Windows resets the write (IOException => Unavailable); Linux accepts the small write
            // and reads EOF with zero reply bytes (=> Error, same as an empty reply, see the I4 regression). The security property is
            // the same on both: a server that closes without replying never yields a verdict (never Clean or Infected).
            Assert.True(outcome is ScanOutcome.Unavailable or ScanOutcome.Error, $"unexpected outcome {outcome}");
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Refused_connection_is_unavailable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.Equal(ScanOutcome.Unavailable, await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2)).ScanAsync(new byte[100], CancellationToken.None));
    }

    [Fact]
    public async Task Silent_server_times_out_quickly_as_unavailable()
    {
        var (port, _, listener) = await StartAsync(null, respond: false);
        try
        {
            var started = DateTime.UtcNow;
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(1)).ScanAsync(new byte[100], CancellationToken.None);
            Assert.Equal(ScanOutcome.Unavailable, outcome);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_instead_of_becoming_a_scan_error()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ClamAvScanner("127.0.0.1", 3310).ScanAsync(new byte[100], cancellation.Token));
    }

    [Fact]
    public async Task Oversized_content_is_error_without_connecting()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port).ScanAsync(new byte[ClamAvScanner.MaxContentBytes + 1], CancellationToken.None);
            Assert.Equal(ScanOutcome.Error, outcome);
            Assert.False(listener.Pending());   // nothing connected
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData("", 100)]
    [InlineData("127.0.0.1", 0)]
    [InlineData("127.0.0.1", 70000)]
    public void Invalid_host_or_port_is_rejected(string host, int port) => Assert.ThrowsAny<ArgumentException>(() => new ClamAvScanner(host, port));

    [Fact]
    public async Task Skipped_and_unconfigured_scanners_never_report_clean()
    {
        Assert.Equal(ScanOutcome.Unavailable, await new SkippedScanner().ScanAsync(new byte[10], CancellationToken.None));
        Assert.Equal(ScanOutcome.Unavailable, await new UnconfiguredScanner().ScanAsync(new byte[10], CancellationToken.None));
    }
}
