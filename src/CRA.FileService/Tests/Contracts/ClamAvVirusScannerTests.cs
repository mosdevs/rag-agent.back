using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Scanning;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRA.FileService.Tests.Contracts;

public sealed class ClamAvVirusScannerTests
{
    [Theory]
    [InlineData("clean")]
    [InlineData("infected")]
    [InlineData("scanner-error")]
    [InlineData("truncated-response")]
    [InlineData("oversized-response")]
    public async Task InStream_protocol_maps_clean_infected_and_error_responses(string scenario)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var expected = scenario == "infected" ? "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*" : "safe document";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeAsync(listener, expected, scenario switch
        {
            "clean" => "stream: OK\0",
            "infected" => "stream: Eicar-Test-Signature FOUND\0",
            "truncated-response" => "stream: OK",
            "oversized-response" => new string('x', 4097) + "\0",
            _ => "INSTREAM size limit exceeded. ERROR\0"
        }, timeout.Token);
        var scanner = Scanner(port);
        using var content = new MemoryStream(Encoding.ASCII.GetBytes(expected));
        var result = await scanner.ScanAsync(content, timeout.Token).ConfigureAwait(true);
        Assert.Equal(scenario switch { "clean" => VirusScanResult.Clean, "infected" => VirusScanResult.Infected, _ => VirusScanResult.Unavailable }, result);
        await server.ConfigureAwait(true);
    }

    [Fact]
    public async Task Silent_daemon_times_out_and_closes_connection_without_releasing_content()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeAsync(listener, "safe document", null, timeout.Token);
        using var content = new MemoryStream("safe document"u8.ToArray());
        Assert.Equal(VirusScanResult.Unavailable,
            await Scanner(port, timeoutSeconds: 1).ScanAsync(content, timeout.Token).ConfigureAwait(true));
        await server.ConfigureAwait(true);
    }

    [Fact]
    public async Task Connection_failure_fails_closed_and_caller_cancellation_propagates()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var content = new MemoryStream("safe"u8.ToArray());
        Assert.Equal(VirusScanResult.Unavailable, await Scanner(port).ScanAsync(content, default).ConfigureAwait(true));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Scanner(port).ScanAsync(content, cancellation.Token)).ConfigureAwait(true);
    }

    private static ClamAvVirusScanner Scanner(int port, int timeoutSeconds = 5) => new(Options.Create(new ClamAvOptions
    {
        Endpoint = "tcp://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TimeoutSeconds = timeoutSeconds
    }));

    private static async Task ServeAsync(TcpListener listener, string expected, string? response, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(true);
        var stream = client.GetStream();
        await using var streamScope = stream.ConfigureAwait(true);
        var command = new List<byte>();
        var next = new byte[1];
        do
        {
            await stream.ReadExactlyAsync(next, cancellationToken).ConfigureAwait(true);
            command.Add(next[0]);
        } while (next[0] is not 0 and not 10 && command.Count < 30);
        Assert.Equal("zINSTREAM\0", Encoding.ASCII.GetString(command.ToArray()));
        using var received = new MemoryStream();
        var length = new byte[4];
        while (true)
        {
            await stream.ReadExactlyAsync(length, cancellationToken).ConfigureAwait(true);
            var count = BinaryPrimitives.ReadInt32BigEndian(length);
            if (count == 0) break;
            Assert.InRange(count, 1, 1024 * 1024);
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(true);
            await received.WriteAsync(buffer, cancellationToken).ConfigureAwait(true);
        }
        Assert.Equal(expected, Encoding.ASCII.GetString(received.ToArray()));
        if (response is null)
            Assert.Equal(0, await stream.ReadAsync(next, cancellationToken).ConfigureAwait(true));
        else
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken).ConfigureAwait(true);
    }
}
