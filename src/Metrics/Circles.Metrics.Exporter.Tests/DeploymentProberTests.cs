using System.Net;
using System.Text;
using System.Text.Json;
using Circles.Metrics.Exporter.Services;
using Microsoft.Extensions.Logging;

namespace Circles.Metrics.Exporter.Tests;

/// <summary>
/// A host that no longer serves RPC on the probed URL answers with a plain-text 404 page.
/// The prober must report that status, not try to parse the page as JSON.
/// </summary>
[TestFixture]
public class DeploymentProberTests
{
    [Test]
    public async Task NonSuccessStatusIsReportedWithoutParsingTheBody()
    {
        var handler = new FixedHandler(HttpStatusCode.NotFound,
            "Not Found - the Circles API is served at https://rpc.staging.aboutcircles.com", "text/plain");
        var logger = new ListLogger<DeploymentProber>();
        var prober = new DeploymentProber(new HttpClient(handler), logger);

        var result = await prober.ProbeEnvironmentAsync("https://catch-all.example", "staging", CancellationToken.None);

        Assert.That(result, Is.Null);
        Assert.That(logger.Entries.Select(e => e.Exception), Has.All.Null);
        Assert.That(logger.Entries.Select(e => e.Message),
            Has.Some.EqualTo("circles_tables at https://catch-all.example returned HTTP 404"));
    }

    /// <summary>
    /// A proxy can answer 200 with an HTML page. The prober must return null and log the parse error.
    /// </summary>
    [Test]
    public async Task SuccessStatusWithANonJsonBodyReturnsNullAndLogsTheParseError()
    {
        var handler = new FixedHandler(HttpStatusCode.OK,
            "<html><body>Welcome to nginx!</body></html>", "text/html");
        var logger = new ListLogger<DeploymentProber>();
        var prober = new DeploymentProber(new HttpClient(handler), logger);

        var result = await prober.ProbeEnvironmentAsync("https://html.example", "staging", CancellationToken.None);

        Assert.That(result, Is.Null);
        Assert.That(logger.Entries, Has.Some.Matches<(LogLevel Level, string Message, Exception? Exception)>(e =>
            e.Level == LogLevel.Warning && e.Exception is JsonException));
    }

    /// <summary>
    /// A node without the Circles plugin answers 200 with a JSON-RPC error. The prober must return null
    /// from the missing "result" check, not from a caught exception.
    /// </summary>
    [Test]
    public async Task SuccessStatusWithAJsonRpcErrorReturnsNull()
    {
        var handler = new FixedHandler(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","error":{"code":-32601,"message":"Method not found"},"id":1}""",
            "application/json");
        var logger = new ListLogger<DeploymentProber>();
        var prober = new DeploymentProber(new HttpClient(handler), logger);

        var result = await prober.ProbeEnvironmentAsync("https://rpc.example", "staging", CancellationToken.None);

        Assert.That(result, Is.Null);
        Assert.That(logger.Entries.Select(e => e.Exception), Has.All.Null);
    }

    [Test]
    public async Task SchemaAndRowsAreReadFromASuccessfulRpc()
    {
        var handler = new FixedHandler(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","result":[{"namespace":"CrcV2","tables":[{"table":"RegisterHuman"}]}],"id":1}""",
            "application/json",
            circlesQueryBody: """{"jsonrpc":"2.0","result":{"columns":["blockNumber"],"rows":[[1]]},"id":1}""");
        var prober = new DeploymentProber(new HttpClient(handler), new ListLogger<DeploymentProber>());

        var result = await prober.ProbeEnvironmentAsync("https://rpc.example", "staging", CancellationToken.None);

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Value.SchemaCount, Is.EqualTo(1));
        Assert.That(result.Value.Statuses, Has.Some.Matches<DeploymentProber.TableStatus>(s => s.Exists));
    }

    private sealed class FixedHandler(HttpStatusCode status, string body, string mediaType, string? circlesQueryBody = null)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var requestBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var answer = circlesQueryBody is not null && requestBody.Contains("\"circles_query\"") ? circlesQueryBody : body;
            return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, mediaType) };
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
