using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using SmartApp.Telemetry.Client;
using Xunit;

namespace SmartApp.Telemetry.Client.Tests;

public sealed class DebugBuildGuardTests
{
    [Theory]
    [InlineData("https://telemetry.smartappdz.org")]
    [InlineData("http://192.168.1.10:5000")]
    public async Task Debug_build_never_sends_to_a_remote_endpoint(string endpoint)
    {
        var (requests, queueWritten) = await RunAsync(endpoint, debugBuild: true, HttpStatusCode.Accepted, client => client.SetEnabled(true));

        Assert.Equal(0, requests);
        Assert.False(queueWritten);
    }

    [Theory]
    [InlineData("http://localhost:5000")]
    [InlineData("http://127.0.0.1:5000")]
    [InlineData("http://[::1]:5000")]
    public async Task Debug_build_sends_to_a_local_endpoint(string endpoint)
    {
        var (requests, _) = await RunAsync(endpoint, debugBuild: true, HttpStatusCode.Accepted);

        Assert.True(requests > 0);
    }

    [Fact]
    public async Task Release_build_sends_to_a_remote_endpoint()
    {
        var (requests, _) = await RunAsync("https://telemetry.smartappdz.org", debugBuild: false, HttpStatusCode.Accepted);

        Assert.True(requests > 0);
    }

    [Fact]
    public async Task Debug_build_does_not_persist_failed_batches()
    {
        var (requests, queueWritten) = await RunAsync("http://localhost:5000", debugBuild: true, HttpStatusCode.ServiceUnavailable);

        Assert.True(requests > 0);
        Assert.False(queueWritten);
    }

    private static async Task<(int Requests, bool QueueWritten)> RunAsync(
        string endpoint, bool debugBuild, HttpStatusCode status, Action<TelemetryClient>? configure = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "smartapp-telemetry-tests", Guid.NewGuid().ToString("N"));
        var options = new TelemetryOptions
        {
            Endpoint = endpoint,
            Application = "debug-guard",
            StoragePath = directory,
            DebugBuildOverride = debugBuild
        };
        var handler = new CountingHandler(status);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri(endpoint.TrimEnd('/') + "/") };
        using var client = new TelemetryClient(httpClient, options, NullLogger<TelemetryClient>.Instance);

        configure?.Invoke(client);
        client.TrackAppStarted();
        client.TrackException(new InvalidOperationException("boom"));
        await client.FlushAsync();

        var queueWritten = File.Exists(Path.Combine(directory, "telemetry-queue.jsonl"));
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        return (handler.Count, queueWritten);
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int count;
        public int Count => count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
