using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using CRA.FileService.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace CRA.FileService.Infrastructure.Scanning;

public sealed class ClamAvOptions
{
    public const string SectionName = "ClamAv";
    public string Endpoint { get; set; } = "tcp://localhost:3310";
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>Clamd INSTREAM adapter with cancellable connect and a bounded response.</summary>
public sealed class ClamAvVirusScanner(IOptions<ClamAvOptions> options) : IVirusScanner
{
    private readonly ClamAvOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public async Task<VirusScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            var endpoint = new Uri(_options.Endpoint);
            using var socket = endpoint.Scheme == "unix"
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            if (endpoint.Scheme == "unix")
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint.LocalPath), timeout.Token).ConfigureAwait(false);
            else if (endpoint.Scheme == "tcp")
                await socket.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            else
                throw new InvalidOperationException("Unsupported scanner transport.");

            // One command per connection needs no IDSESSION/END or synchronous close handshake.
            // ClamAV.Net 0.1.166 ignores cancellation during connect and blocks in Dispose; see ADR 0003.
            var network = new NetworkStream(socket, ownsSocket: false);
            await using var networkScope = network.ConfigureAwait(false);
            await network.WriteAsync("zINSTREAM\0"u8.ToArray(), timeout.Token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            var length = new byte[4];
            long total = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
            {
                total += read;
                if (total > 50L * 1024 * 1024) return VirusScanResult.Unavailable;
                BinaryPrimitives.WriteInt32BigEndian(length, read);
                await network.WriteAsync(length, timeout.Token).ConfigureAwait(false);
                await network.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }
            BinaryPrimitives.WriteInt32BigEndian(length, 0);
            await network.WriteAsync(length, timeout.Token).ConfigureAwait(false);
            var response = new byte[4096];
            var size = 0;
            while (size < response.Length)
            {
                read = await network.ReadAsync(response.AsMemory(size), timeout.Token).ConfigureAwait(false);
                if (read == 0) return VirusScanResult.Unavailable;
                var end = response.AsSpan(size, read).IndexOf((byte)0);
                if (end >= 0)
                {
                    if (end != read - 1) return VirusScanResult.Unavailable;
                    var message = Encoding.ASCII.GetString(response, 0, size + end);
                    if (message == "stream: OK") return VirusScanResult.Clean;
                    return message.StartsWith("stream: ", StringComparison.Ordinal) && message.EndsWith(" FOUND", StringComparison.Ordinal)
                        ? VirusScanResult.Infected : VirusScanResult.Unavailable;
                }
                size += read;
            }
            return VirusScanResult.Unavailable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return VirusScanResult.Unavailable;
        }
        catch (Exception exception) when (exception is SocketException or IOException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return VirusScanResult.Unavailable;
        }
    }
}
