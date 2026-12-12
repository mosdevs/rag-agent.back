using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace CRA.ApiGateway.Tests;

/// <summary>Runs the actual gateway entry point because TestServer has no raw HTTP upgrade feature.</summary>
internal sealed class KestrelGateway(Process process, Uri address) : IAsyncDisposable
{
    public Uri Address { get; } = address;

    public static async Task<KestrelGateway> StartAsync(GatewayFixture fixture, CancellationToken cancellationToken)
    {
        var gatewayRoot = GatewayApiFactory.FindGatewayRoot();
        var localHost = Path.GetFullPath(Path.Combine(gatewayRoot, "..", "..", ".dotnet", "dotnet"));
        var start = new ProcessStartInfo(File.Exists(localHost) ? localHost : "dotnet")
        {
            WorkingDirectory = gatewayRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        var settings = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Gateway__Jwt__Issuer"] = GatewayFixture.Issuer,
            ["Gateway__Jwt__Audience"] = GatewayFixture.Audience,
            ["Gateway__Jwt__KeyId"] = "gateway-test-key",
            ["Gateway__Jwt__PublicKeyPem"] = fixture.PublicKeyPem,
            ["Gateway__AllowedOrigins__0"] = "https://frontend.test",
            ["AllowedHosts"] = "127.0.0.1",
            // Emulate an explicitly trusted TLS-terminating ingress on loopback.
            ["Api__TrustedProxies__0"] = "127.0.0.1",
            ["Logging__LogLevel__Default"] = "Warning",
            ["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information"
        };
        foreach (var (service, destination) in fixture.Addresses)
            settings[$"ReverseProxy__Clusters__{service}__Destinations__d1__Address"] = destination;
        foreach (var (key, value) in settings) start.Environment[key] = value;

        var listening = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new ConcurrentQueue<string>();
        var gateway = new Process { StartInfo = start, EnableRaisingEvents = true };
        gateway.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not { } line) return;
            messages.Enqueue(line);
            var message = line;
            if (line.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("Message", out var rendered)) message = rendered.GetString() ?? line;
            }
            const string marker = "Now listening on: ";
            var markerIndex = message.IndexOf(marker, StringComparison.Ordinal);
            if (markerIndex >= 0 && Uri.TryCreate(message[(markerIndex + marker.Length)..].Trim(), UriKind.Absolute, out var uri))
                listening.TrySetResult(uri);
        };
        gateway.ErrorDataReceived += (_, args) => { if (args.Data is { } line) messages.Enqueue(line); };
        gateway.Exited += (_, _) => listening.TrySetException(new InvalidOperationException(
            "Gateway exited before listening: " + string.Join(Environment.NewLine, messages)));
        var started = false;
        try
        {
            started = gateway.Start();
            gateway.BeginOutputReadLine();
            gateway.BeginErrorReadLine();
            return new KestrelGateway(gateway, await listening.Task.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException exception)
        {
            if (started && !gateway.HasExited)
            {
                gateway.Kill(entireProcessTree: true);
                await gateway.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            gateway.Dispose();
            throw new InvalidOperationException("Gateway did not announce its listening endpoint: " +
                string.Join(Environment.NewLine, messages), exception);
        }
        catch
        {
            if (started && !gateway.HasExited)
            {
                gateway.Kill(entireProcessTree: true);
                await gateway.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            gateway.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        process.Dispose();
    }
}
