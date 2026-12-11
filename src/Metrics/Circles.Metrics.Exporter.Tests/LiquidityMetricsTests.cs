using System.Runtime.CompilerServices;
using Prometheus;

namespace Circles.Metrics.Exporter.Tests;

/// <summary>
/// Balancer is shut down, so the exporter no longer publishes the Balancer vault, TVL,
/// drain, sybil and whale series or the Balancer price gauges; the group treasury
/// series stay.
/// </summary>
[TestFixture]
public class LiquidityMetricsTests
{
    [Test]
    public async Task RegistryHoldsGroupTreasuryMetricsAndNoBalancerMetrics()
    {
        RuntimeHelpers.RunClassConstructor(typeof(LiquidityMetrics).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(BusinessKpiMetrics).TypeHandle);

        using var stream = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
        var text = System.Text.Encoding.UTF8.GetString(stream.ToArray());

        Assert.That(text, Does.Contain("circles_group_treasury_tvl_total"));
        Assert.That(text, Does.Contain("circles_liquidity_last_collection_timestamp"));
        Assert.That(text, Does.Not.Contain("circles_balancer_"));
        Assert.That(text, Does.Not.Contain("circles_sybil_"));
        Assert.That(text, Does.Not.Contain("circles_whale_"));
        Assert.That(text, Does.Not.Contain("circles_crc_price_balancer_"));
    }
}
