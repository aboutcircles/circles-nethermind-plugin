using System.Net;
using Circles.Metrics.Exporter.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Circles.Metrics.Exporter.Tests;

/// <summary>
/// The CRC price chain is CoinGecko, then the in-memory cache, then the configured
/// fallback price. The demurrage factor moved here from the removed Balancer service
/// because the /pricing endpoint still reports it.
/// </summary>
[TestFixture]
public class PriceServiceTests
{
    [Test]
    public async Task CrcPriceUsesConfiguredFallbackWhenCoinGeckoFails()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CoinGecko:ApiKey"] = "CG-test",
                ["Pricing:FallbackCrcPriceUsd"] = "0.02"
            })
            .Build();
        var service = new PriceService(
            new HttpClient(new StatusHandler(HttpStatusCode.InternalServerError)),
            NullLogger<PriceService>.Instance,
            config);

        var (crcPriceUsd, crcPriceGno, source) = await service.GetCrcPriceAsync(10_000);

        Assert.That(source, Is.EqualTo(PriceService.PriceSource.FallbackManual));
        Assert.That(crcPriceUsd, Is.EqualTo(0.02));
        Assert.That(crcPriceGno, Is.EqualTo(0.0001).Within(1e-12));
    }

    [Test]
    public async Task CrcPriceComesFromCoinGeckoWhenItAnswers()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CoinGecko:ApiKey"] = "CG-test" })
            .Build();
        var service = new PriceService(
            new HttpClient(new StatusHandler(HttpStatusCode.OK, """{"gnosis":{"usd":200.0}}""")),
            NullLogger<PriceService>.Instance,
            config);

        var (crcPriceUsd, _, source) = await service.GetCrcPriceAsync(10_000);

        Assert.That(source, Is.EqualTo(PriceService.PriceSource.CoinGeckoLive));
        Assert.That(crcPriceUsd, Is.EqualTo(0.02).Within(1e-12));
    }

    [Test]
    public void ConvFactorIsOneOnDayZeroAndShrinksAfter()
    {
        var dayZero = new DateTimeOffset(2020, 10, 15, 12, 0, 0, TimeSpan.Zero);
        var later = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        Assert.That(PriceService.GetConvFactor(dayZero), Is.EqualTo(1.0).Within(1e-12));
        Assert.That(PriceService.GetConvFactor(later), Is.GreaterThan(0.0).And.LessThan(1.0));
    }

    private sealed class StatusHandler(HttpStatusCode status, string body = "") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
