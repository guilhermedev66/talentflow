using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalentFlow.Application.Candidates;
using TalentFlow.Infrastructure.Scanning;

namespace TalentFlow.UnitTests.Scanning;

/// <summary>
/// TDD regression tests for M4-CR-I4 (ClamAvScanner zINSTREAM response validation).
/// Only an exact NUL-terminated "stream: OK\0" reply may produce ScanOutcome.Clean.
/// </summary>
public sealed class ClamAvScannerProtocolRegressionTests
{
    private static async Task<(int Port, Task Server, TcpListener Listener)> StartFakeServerAsync(
        byte[]? rawReply,
        bool respond = true)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();

                // Read zINSTREAM\0 command
                var one = new byte[1];
                while (true)
                {
                    if (await stream.ReadAsync(one) == 0) return;
                    if (one[0] == 0) break;
                }

                // Drain INSTREAM chunks until 0-length terminator
                var header = new byte[4];
                while (true)
                {
                    if (!await ReadExactAsync(stream, header)) return;
                    var size = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
                    if (size == 0) break;
                    var payload = new byte[size];
                    if (!await ReadExactAsync(stream, payload)) return;
                }

                if (!respond)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    return;
                }

                if (rawReply is { Length: > 0 })
                {
                    await stream.WriteAsync(rawReply);
                    await stream.FlushAsync();
                }
            }
            catch (Exception)
            {
                // Expected when client times out or disconnects early.
            }
        });

        return (port, server, listener);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_stream_ok_without_nul_terminator_must_return_error_not_clean()
    {
        var (port, server, listener) = await StartFakeServerAsync(Encoding.ASCII.GetBytes("stream: OK"));
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Error, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [Trait("finding", "M4-CR-I4")]
    [InlineData("+OK\n")]
    [InlineData("OK\0")]
    [InlineData("200 OK\0")]
    [InlineData("HTTP/1.1 200 OK\n")]
    public async Task I4_non_protocol_ok_replies_must_return_error_not_clean(string reply)
    {
        var (port, server, listener) = await StartFakeServerAsync(Encoding.ASCII.GetBytes(reply));
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Error, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_giant_unterminated_reply_ending_in_ok_at_1024_byte_boundary_must_return_error_not_clean()
    {
        // Craft a 3024-byte non-NUL response whose 1024-byte prefix ends with "OK" (bytes 1022..1023).
        var giant = Encoding.ASCII.GetBytes(new string('A', 1022) + "OK" + new string('B', 2000));
        var (port, server, listener) = await StartFakeServerAsync(giant);
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Error, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [Trait("finding", "M4-CR-I4")]
    [InlineData("OKAY\0")]
    [InlineData("stream: OKAY\0")]
    [InlineData("")]
    [InlineData("stream: O")]
    [InlineData("stream: Eicar FOUND")]
    public async Task I4_okay_empty_truncated_and_unterminated_found_must_never_be_clean(string reply)
    {
        var (port, server, listener) = await StartFakeServerAsync(Encoding.ASCII.GetBytes(reply));
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.NotEqual(ScanOutcome.Clean, outcome);
            if (reply == "stream: Eicar FOUND")
            {
                // Missing NUL terminator should fail closed as Error (not silently accepted as valid framing).
                Assert.Equal(ScanOutcome.Error, outcome);
            }
            else
            {
                Assert.Equal(ScanOutcome.Error, outcome);
            }
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_giant_garbage_reply_returns_error_never_clean_control()
    {
        var giant = Encoding.ASCII.GetBytes(new string('X', 8192));
        var (port, server, listener) = await StartFakeServerAsync(giant);
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Error, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_timeout_returns_unavailable_never_clean_control()
    {
        var (port, _, listener) = await StartFakeServerAsync(null, respond: false);
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromMilliseconds(500))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Unavailable, outcome);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_valid_nul_terminated_stream_ok_is_clean_positive_control()
    {
        var (port, server, listener) = await StartFakeServerAsync(Encoding.ASCII.GetBytes("stream: OK\0"));
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Clean, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I4")]
    public async Task I4_valid_nul_terminated_stream_eicar_found_is_infected_positive_control()
    {
        var (port, server, listener) = await StartFakeServerAsync(Encoding.ASCII.GetBytes("stream: Eicar FOUND\0"));
        try
        {
            var outcome = await new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(2))
                .ScanAsync(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF"), CancellationToken.None);
            Assert.Equal(ScanOutcome.Infected, outcome);
            await server;
        }
        finally { listener.Stop(); }
    }
}
