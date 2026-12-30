using System.Net;
using ApimLocal.Configuration;
using ApimLocal.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Xunit;

namespace ApimLocal.Tests;

public sealed class RestrictedModeTests
{
    private static Dictionary<string, string?> Settings() => new()
    {
        ["Gateway:RestrictedMode"] = "true",
        ["Gateway:ManagementKey"] = "synthetic-management",
    };

    [Fact]
    public async Task Keeps_only_metadata_for_accepted_and_rejected_requests()
    {
        await using var host = new GatewayHost(settings: Settings(), captureTelemetry: false);
        var ct = TestContext.Current.CancellationToken;
        var options = host.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;
        Assert.False(options.AllowUntrustedBackendCertificates || options.EmitTraceHeader || options.WatchConfig || options.EnableEchoBackend);
        var client = host.Client;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/_local/health", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/_local/api/requests", ct)).StatusCode);
        client.DefaultRequestHeaders.Add("Authorization", "Bearer synthetic-marker");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/synthetic-marker", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/telemetry/items/synthetic-marker", ct)).StatusCode);
        client.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        var result = await client.GetAsync("/telemetry/signals?secret=synthetic-marker", ct);
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        Assert.False(result.Headers.Contains("x-apim-local-trace"));
        client.DefaultRequestHeaders.Add("X-ApimLocal-Key", "synthetic-management");
        foreach (var path in new[] { "echo", "api/config", "token", "ui", "api/toggles" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/_local/" + path, ct)).StatusCode);
        var log = host.Services.GetRequiredService<RequestLog>();
        var records = log.List(10);
        Assert.Equal(3, records.Count);
        Assert.DoesNotContain("synthetic-marker", JsonConvert.SerializeObject(records));
        Assert.All(records, r =>
        {
            Assert.Null(r.ClientRequest);
            Assert.Null(r.ClientResponse);
            Assert.Null(r.Query);
            Assert.Null(r.Subscription);
            Assert.Empty(r.Backend);
            Assert.Empty(r.Steps);
        });
        Assert.Contains("signals", await client.GetStringAsync("/_local/api/requests", ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refuses_unsupported_documents_and_skipped_policies(bool invalidSpec)
    {
        var root = GatewayHost.CopyArtifacts();
        var api = Path.Combine(root, "apis", "telemetry");
        File.WriteAllText(Path.Combine(api, invalidSpec ? "specification.yaml" : "policy.xml"),
            invalidSpec ? "openapi: 3.1.0\ninfo: { title: Test, version: '1' }\npaths: {}"
                        : "<policies><inbound><validate-content /></inbound></policies>");
        await using var host = new GatewayHost(root, Settings(), captureTelemetry: false);
        var store = host.Services.GetRequiredService<ConfigStore>();
        Assert.False(store.HasLoaded);
        Assert.Contains(store.LoadErrors, e => e.Contains(invalidSpec ? "3.0 route" : "warnings"));
    }
}
