using Prometheus;

namespace Circles.Metrics.Exporter;

/// <summary>
/// Prometheus metrics for Circles group treasury liquidity monitoring and drain detection.
/// These metrics are derived from PostgreSQL queries run periodically.
/// </summary>
public static class LiquidityMetrics
{
    // ===========================================
    // Aggregate TVL Metrics (for alerting)
    // ===========================================

    public static readonly Gauge GroupTreasuryTvlTotal = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_tvl_total",
            "Total value locked across all group treasuries (in CRC)");

    public static readonly Gauge GroupTreasuryTvlChange1h = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_tvl_change_1h",
            "Absolute change in total group treasury TVL over last hour (in CRC)");

    public static readonly Gauge GroupTreasuryTvlChangePct1h = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_tvl_change_pct_1h",
            "Percentage change in total group treasury TVL over last hour");

    // ===========================================
    // Rapid Drain Detection (15m window)
    // ===========================================

    public static readonly Gauge GroupTreasuryTvlChange15m = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_tvl_change_15m",
            "Absolute change in total group treasury TVL over last 15 minutes (in CRC)");

    public static readonly Gauge GroupTreasuryTvlChangePct15m = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_tvl_change_pct_15m",
            "Percentage change in total group treasury TVL over last 15 minutes");

    // ===========================================
    // Group Treasury Liquidity Metrics
    // ===========================================

    public static readonly Gauge GroupTreasuryBalance = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_balance",
            "Collateral balance per token in group treasury (in wei)",
            new GaugeConfiguration { LabelNames = new[] { "group_address", "group_name", "token_id" } });

    public static readonly Gauge GroupTreasuryTotal = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_total",
            "Total collateral value per group (in wei)",
            new GaugeConfiguration { LabelNames = new[] { "group_address", "group_name" } });

    public static readonly Gauge GroupMemberCount = Prometheus.Metrics
        .CreateGauge("circles_group_member_count",
            "Number of members in group",
            new GaugeConfiguration { LabelNames = new[] { "group_address", "group_name" } });

    // ===========================================
    // Draining Detection Metrics (Z-Score Based)
    // ===========================================

    public static readonly Gauge GroupTreasuryChange24h = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_change_24h",
            "Treasury change in last 24 hours (in wei)",
            new GaugeConfiguration { LabelNames = new[] { "group_address" } });

    public static readonly Gauge GroupTreasuryZScore = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_zscore",
            "Z-score of treasury change vs historical",
            new GaugeConfiguration { LabelNames = new[] { "group_address", "group_name" } });

    public static readonly Gauge GroupTreasuryAnomaly = Prometheus.Metrics
        .CreateGauge("circles_group_treasury_anomaly",
            "1 if anomaly detected in group treasury, 0 otherwise",
            new GaugeConfiguration { LabelNames = new[] { "group_address", "group_name", "severity" } });

    public static readonly Counter GroupTreasuryDrainEvents = Prometheus.Metrics
        .CreateCounter("circles_group_treasury_drain_events_total",
            "Cumulative count of group treasury drain anomalies detected",
            new CounterConfiguration { LabelNames = new[] { "group_address", "group_name", "severity" } });

    // ===========================================
    // Collection Metrics
    // ===========================================

    public static readonly Counter LiquidityCollectionDuration = Prometheus.Metrics
        .CreateCounter("circles_liquidity_collection_duration_seconds_total",
            "Total time spent collecting liquidity metrics");

    public static readonly Counter LiquidityCollectionErrors = Prometheus.Metrics
        .CreateCounter("circles_liquidity_collection_errors_total",
            "Total number of liquidity collection errors",
            new CounterConfiguration { LabelNames = new[] { "metric" } });

    public static readonly Gauge LiquidityLastCollectionTimestamp = Prometheus.Metrics
        .CreateGauge("circles_liquidity_last_collection_timestamp",
            "Unix timestamp of last successful liquidity collection");
}
