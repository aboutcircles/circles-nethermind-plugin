using System.Diagnostics;

namespace Circles.Metrics.Exporter.Services;

/// <summary>
/// Background service that periodically collects liquidity metrics and updates Prometheus gauges.
/// Tracks group treasury balances, aggregate treasury TVL and treasury drain detection
/// (multi-factor anomalies).
/// </summary>
public class LiquidityCollectorService : BackgroundService
{
    private readonly LiquidityRepository _repository;
    private readonly ILogger<LiquidityCollectorService> _logger;
    private readonly TimeSpan _collectionInterval;

    // Multi-factor drain detection thresholds (configurable)
    private readonly double _zScoreWarningThreshold;
    private readonly double _zScoreCriticalThreshold;
    private readonly double _minBalancePercentage;
    private readonly decimal _minAbsoluteAmountCrc;
    private readonly double _rateAccelerationFactor;

    // Default thresholds
    private const double DefaultZScoreWarningThreshold = -3.0;
    private const double DefaultZScoreCriticalThreshold = -4.0;
    private const double DefaultMinBalancePercentage = 10.0; // 10% of balance
    private const decimal DefaultMinAbsoluteAmountCrc = 100m; // 100 CRC minimum
    private const double DefaultRateAccelerationFactor = 3.0; // 3x average daily withdrawal

    public LiquidityCollectorService(
        LiquidityRepository repository,
        ILogger<LiquidityCollectorService> logger,
        IConfiguration configuration)
    {
        _repository = repository;
        _logger = logger;

        // Liquidity metrics collection interval (default: 5 minutes)
        var intervalSeconds = configuration.GetValue<int>("Metrics:LiquidityCollectionIntervalSeconds", 300);
        _collectionInterval = TimeSpan.FromSeconds(intervalSeconds);

        // Multi-factor drain detection thresholds (configurable via appsettings)
        _zScoreWarningThreshold = configuration.GetValue<double>("Metrics:DrainDetection:ZScoreWarningThreshold", DefaultZScoreWarningThreshold);
        _zScoreCriticalThreshold = configuration.GetValue<double>("Metrics:DrainDetection:ZScoreCriticalThreshold", DefaultZScoreCriticalThreshold);
        _minBalancePercentage = configuration.GetValue<double>("Metrics:DrainDetection:MinBalancePercentage", DefaultMinBalancePercentage);
        _minAbsoluteAmountCrc = configuration.GetValue<decimal>("Metrics:DrainDetection:MinAbsoluteAmountCrc", DefaultMinAbsoluteAmountCrc);
        _rateAccelerationFactor = configuration.GetValue<double>("Metrics:DrainDetection:RateAccelerationFactor", DefaultRateAccelerationFactor);

        _logger.LogInformation(
            "Drain detection configured: ZScoreCritical={Critical}, ZScoreWarning={Warning}, MinBalance%={MinPct}, MinAmount={MinAmt}CRC, RateAccel={Rate}x",
            _zScoreCriticalThreshold, _zScoreWarningThreshold, _minBalancePercentage, _minAbsoluteAmountCrc, _rateAccelerationFactor);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Liquidity Collector starting with {Interval}s interval",
            _collectionInterval.TotalSeconds);

        // Wait for app startup
        // Offset from KPI (5s) and Trust (30s) to prevent query pileup
        await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();

            try
            {
                await CollectAllLiquidityMetricsAsync(stoppingToken);

                sw.Stop();
                LiquidityMetrics.LiquidityCollectionDuration.Inc(sw.Elapsed.TotalSeconds);
                LiquidityMetrics.LiquidityLastCollectionTimestamp.Set(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                _logger.LogDebug("Liquidity collection completed in {Duration}ms", sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error during liquidity collection");
            }

            await Task.Delay(_collectionInterval, stoppingToken);
        }
    }

    private async Task CollectAllLiquidityMetricsAsync(CancellationToken ct)
    {
        // Run collections sequentially to cap concurrent DB load. These are aggregates
        // over the group vault views that postgres parallelizes with worker backends;
        // firing them all at once via Task.WhenAll spiked the metrics-exporter's active
        // backends on postgres-gnosis and tripped MetricsExporterQueryPileup.
        // Each sub-collection catches its own exceptions, so a failure does not block
        // the others.
        await CollectGroupTreasuryMetricsAsync(ct);
        await CollectGroupTreasuryTvlMetricsAsync(ct);
        await CollectGroupTreasuryDrainDetectionAsync(ct);
    }

    /// <summary>
    /// Collects group treasury balance and membership metrics.
    /// </summary>
    private async Task CollectGroupTreasuryMetricsAsync(CancellationToken ct)
    {
        try
        {
            var treasuries = await _repository.GetGroupTreasuriesAsync(ct);

            foreach (var treasury in treasuries)
            {
                // Set per-group total treasury balance
                LiquidityMetrics.GroupTreasuryTotal
                    .WithLabels(treasury.GroupAddress, treasury.Name)
                    .Set((double)treasury.TreasuryTotal);

                // Set member count
                LiquidityMetrics.GroupMemberCount
                    .WithLabels(treasury.GroupAddress, treasury.Name)
                    .Set(treasury.MemberCount);
            }

            _logger.LogDebug("Collected group treasury metrics for {GroupCount} groups", treasuries.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to collect group treasury metrics");
            LiquidityMetrics.LiquidityCollectionErrors.WithLabels("group_treasury").Inc();
        }
    }

    /// <summary>
    /// Collects aggregate group treasury TVL metrics (1h and 15m changes).
    /// These are the primary treasury metrics used for alerting (less noisy than per-group).
    /// </summary>
    private async Task CollectGroupTreasuryTvlMetricsAsync(CancellationToken ct)
    {
        try
        {
            var treasuryTvl = await _repository.GetGroupTreasuryTvlAsync(ct);
            LiquidityMetrics.GroupTreasuryTvlTotal.Set((double)treasuryTvl.CurrentTotalCrc);
            LiquidityMetrics.GroupTreasuryTvlChange1h.Set((double)treasuryTvl.Change1hCrc);
            LiquidityMetrics.GroupTreasuryTvlChangePct1h.Set(treasuryTvl.Change1hPct);
            LiquidityMetrics.GroupTreasuryTvlChange15m.Set((double)treasuryTvl.Change15mCrc);
            LiquidityMetrics.GroupTreasuryTvlChangePct15m.Set(treasuryTvl.Change15mPct);

            _logger.LogDebug("Group Treasury TVL: {Total:F2} CRC, 1h: {Change1h:F2}% ({Abs1h:F2} CRC), 15m: {Change15m:F2}% ({Abs15m:F2} CRC)",
                treasuryTvl.CurrentTotalCrc, treasuryTvl.Change1hPct, treasuryTvl.Change1hCrc,
                treasuryTvl.Change15mPct, treasuryTvl.Change15mCrc);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to collect group treasury TVL metrics");
            LiquidityMetrics.LiquidityCollectionErrors.WithLabels("group_treasury_tvl").Inc();
        }
    }

    private enum DrainSeverity
    {
        None,
        Warning,
        Critical
    }

    /// <summary>
    /// Collects group treasury drain detection metrics using the same multi-factor approach.
    /// </summary>
    private async Task CollectGroupTreasuryDrainDetectionAsync(CancellationToken ct)
    {
        try
        {
            var zScores = await _repository.GetGroupTreasuryZScoresAsync(ct);

            foreach (var score in zScores)
            {
                // Set z-score metric
                LiquidityMetrics.GroupTreasuryZScore
                    .WithLabels(score.GroupAddress, score.GroupName)
                    .Set(score.ZScore);

                // Multi-factor drain detection (reuse same logic)
                var severity = EvaluateGroupTreasurySeverity(score);

                switch (severity)
                {
                    case DrainSeverity.Critical:
                        SetGroupAnomalyMetrics(score, "critical");
                        _logger.LogWarning(
                            "CRITICAL group treasury drain for {GroupName} ({Group}): z-score={ZScore:F2}, " +
                            "withdrawal={Change:F2}CRC ({Pct:F1}% of treasury), rate={Rate:F1}x avg",
                            score.GroupName, score.GroupAddress, score.ZScore,
                            Math.Abs(score.LatestChangeCrc), score.BalancePercentage, score.RateAcceleration);
                        break;

                    case DrainSeverity.Warning:
                        SetGroupAnomalyMetrics(score, "warning");
                        _logger.LogWarning(
                            "Unusual group treasury outflow for {GroupName} ({Group}): z-score={ZScore:F2}, " +
                            "withdrawal={Change:F2}CRC ({Pct:F1}% of treasury)",
                            score.GroupName, score.GroupAddress, score.ZScore,
                            Math.Abs(score.LatestChangeCrc), score.BalancePercentage);
                        break;

                    default:
                        ClearGroupAnomalyMetrics(score);
                        break;
                }
            }

            _logger.LogDebug("Collected group treasury drain detection for {GroupCount} groups", zScores.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to collect group treasury drain detection metrics");
            LiquidityMetrics.LiquidityCollectionErrors.WithLabels("group_treasury_drain").Inc();
        }
    }

    private DrainSeverity EvaluateGroupTreasurySeverity(GroupTreasuryZScore score)
    {
        if (score.LatestChange >= 0)
            return DrainSeverity.None;

        var absChangeCrc = Math.Abs(score.LatestChangeCrc);

        if (score.ZScore < _zScoreCriticalThreshold &&
            score.BalancePercentage >= _minBalancePercentage &&
            absChangeCrc >= _minAbsoluteAmountCrc)
        {
            if (score.RateAcceleration >= _rateAccelerationFactor ||
                score.ZScore < _zScoreCriticalThreshold * 1.5)
            {
                return DrainSeverity.Critical;
            }
        }

        if (score.ZScore < _zScoreWarningThreshold)
            return DrainSeverity.Warning;

        return DrainSeverity.None;
    }

    private void SetGroupAnomalyMetrics(GroupTreasuryZScore score, string severity)
    {
        var isCritical = severity == "critical";
        LiquidityMetrics.GroupTreasuryAnomaly
            .WithLabels(score.GroupAddress, score.GroupName, "critical")
            .Set(isCritical ? 1 : 0);
        LiquidityMetrics.GroupTreasuryAnomaly
            .WithLabels(score.GroupAddress, score.GroupName, "warning")
            .Set(isCritical ? 0 : 1);
        LiquidityMetrics.GroupTreasuryDrainEvents
            .WithLabels(score.GroupAddress, score.GroupName, severity)
            .Inc();
    }

    private void ClearGroupAnomalyMetrics(GroupTreasuryZScore score)
    {
        LiquidityMetrics.GroupTreasuryAnomaly
            .WithLabels(score.GroupAddress, score.GroupName, "warning")
            .Set(0);
        LiquidityMetrics.GroupTreasuryAnomaly
            .WithLabels(score.GroupAddress, score.GroupName, "critical")
            .Set(0);
    }
}
