using Npgsql;

namespace Circles.Metrics.Exporter.Services;

/// <summary>
/// Repository for liquidity-related database queries.
/// Queries the Circles indexer database for group treasury data.
/// </summary>
public class LiquidityRepository
{
    private readonly string _connectionString;
    private readonly ILogger<LiquidityRepository> _logger;

    public LiquidityRepository(
        string connectionString,
        ILogger<LiquidityRepository> logger)
    {
        _connectionString = connectionString;
        _logger = logger;
    }

    #region Group Treasury

    /// <summary>
    /// Get group treasury totals with metadata.
    /// </summary>
    public async Task<List<GroupTreasury>> GetGroupTreasuriesAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT
                g."group",
                g.name,
                g.symbol,
                g."memberCount",
                COALESCE(SUM(vb.balance), 0) as "treasuryTotal"
            FROM "V_CrcV2_Groups" g
            LEFT JOIN "CrcV2_CreateVault" cv ON cv."group" = g."group"
            LEFT JOIN "V_CrcV2_GroupVaultBalancesByToken" vb ON vb.vault = cv.vault
            GROUP BY g."group", g.name, g.symbol, g."memberCount"
            HAVING COALESCE(SUM(vb.balance), 0) > 0
            ORDER BY "treasuryTotal" DESC
            """;

        var results = new List<GroupTreasury>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            results.Add(new GroupTreasury
            {
                GroupAddress = reader.GetString(0),
                Name = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1),
                Symbol = reader.IsDBNull(2) ? "" : reader.GetString(2),
                MemberCount = reader.GetInt64(3),
                TreasuryTotal = reader.GetDecimal(4)
            });
        }

        return results;
    }

    /// <summary>
    /// Get group treasury z-scores for anomaly detection.
    /// Monitors group vault balance changes for unusual outflows.
    /// </summary>
    public async Task<List<GroupTreasuryZScore>> GetGroupTreasuryZScoresAsync(CancellationToken ct)
    {
        const string sql = """
            WITH group_vaults AS (
                -- Get all group vaults with their group info
                SELECT
                    cv.vault,
                    cv."group" as group_address,
                    g.name as group_name
                FROM "CrcV2_CreateVault" cv
                JOIN "V_CrcV2_Groups" g ON g."group" = cv."group"
            ),
            vault_balances AS (
                -- Get hourly balance snapshots for group vaults
                SELECT
                    gv.group_address,
                    gv.group_name,
                    b."timestamp",
                    SUM(b.balance) as total_balance
                FROM group_vaults gv
                JOIN "V_CrcV2_GroupVaultBalancesByToken_1h" b ON b.vault = gv.vault
                WHERE b."timestamp" > EXTRACT(EPOCH FROM NOW() - interval '30 days')
                GROUP BY gv.group_address, gv.group_name, b."timestamp"
            ),
            hourly_changes AS (
                SELECT
                    group_address,
                    group_name,
                    "timestamp",
                    total_balance,
                    total_balance - LAG(total_balance) OVER (PARTITION BY group_address ORDER BY "timestamp") as change
                FROM vault_balances
            ),
            stats AS (
                SELECT
                    group_address,
                    group_name,
                    AVG(change) as mean_change,
                    STDDEV(change) as stddev_change,
                    ABS(AVG(CASE WHEN change < 0 THEN change ELSE 0 END) * 24) as avg_daily_withdrawal
                FROM hourly_changes
                WHERE change IS NOT NULL
                GROUP BY group_address, group_name
                HAVING STDDEV(change) > 0
            ),
            latest AS (
                SELECT DISTINCT ON (group_address)
                    group_address,
                    group_name,
                    total_balance as current_balance,
                    change as latest_change
                FROM hourly_changes
                WHERE change IS NOT NULL
                ORDER BY group_address, "timestamp" DESC
            )
            SELECT
                l.group_address,
                l.group_name,
                l.latest_change,
                l.current_balance,
                s.mean_change,
                s.stddev_change,
                s.avg_daily_withdrawal,
                CASE
                    WHEN s.stddev_change > 0
                    THEN (l.latest_change - s.mean_change) / s.stddev_change
                    ELSE 0
                END as z_score,
                CASE
                    WHEN l.current_balance > 0
                    THEN ABS(l.latest_change / l.current_balance) * 100
                    ELSE 0
                END as balance_percentage,
                CASE
                    WHEN s.avg_daily_withdrawal > 0 AND l.latest_change < 0
                    THEN ABS(l.latest_change) / s.avg_daily_withdrawal
                    ELSE 0
                END as rate_acceleration
            FROM latest l
            JOIN stats s USING (group_address)
            ORDER BY z_score ASC
            """;

        var results = new List<GroupTreasuryZScore>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            var latestChange = SafeGetDecimal(reader, 2);
            var currentBalance = SafeGetDecimal(reader, 3);

            results.Add(new GroupTreasuryZScore
            {
                GroupAddress = reader.GetString(0),
                GroupName = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1),
                LatestChange = latestChange,
                LatestChangeCrc = latestChange / 1_000_000_000_000_000_000m,
                CurrentBalanceCrc = currentBalance / 1_000_000_000_000_000_000m,
                MeanChange = SafeGetDouble(reader, 4),
                StdDevChange = SafeGetDouble(reader, 5),
                ZScore = SafeGetDouble(reader, 7),
                BalancePercentage = SafeGetDouble(reader, 8),
                RateAcceleration = SafeGetDouble(reader, 9)
            });
        }

        return results;
    }

    #endregion

    #region Aggregate TVL

    /// <summary>
    /// Get aggregate Group Treasury TVL with hourly and 15-minute changes.
    /// Uses the hourly view for 1h change + raw events for 15m rapid detection.
    /// </summary>
    public async Task<TvlSnapshot> GetGroupTreasuryTvlAsync(CancellationToken ct)
    {
        const string sql = """
            WITH current_tvl AS (
                SELECT
                    SUM(balance) as total_balance,
                    MAX("timestamp") as "timestamp"
                FROM "V_CrcV2_GroupVaultBalancesByToken_1h"
                WHERE "timestamp" = (SELECT MAX("timestamp") FROM "V_CrcV2_GroupVaultBalancesByToken_1h")
            ),
            previous_tvl AS (
                SELECT SUM(balance) as total_balance
                FROM "V_CrcV2_GroupVaultBalancesByToken_1h"
                WHERE "timestamp" = (
                    SELECT MAX("timestamp") - 3600  -- 1 hour in unix seconds
                    FROM "V_CrcV2_GroupVaultBalancesByToken_1h"
                )
            ),
            -- 15-minute net flow from raw collateral events
            recent_inflows AS (
                SELECT COALESCE(SUM(value), 0) as total
                FROM (
                    SELECT value FROM "CrcV2_CollateralLockedSingle"
                    WHERE "timestamp" > EXTRACT(EPOCH FROM NOW() - interval '15 minutes')
                    UNION ALL
                    SELECT value FROM "CrcV2_CollateralLockedBatch"
                    WHERE "timestamp" > EXTRACT(EPOCH FROM NOW() - interval '15 minutes')
                ) inflows
            ),
            recent_outflows AS (
                SELECT COALESCE(SUM(value), 0) as total
                FROM (
                    SELECT value FROM "CrcV2_GroupRedeemCollateralReturn"
                    WHERE "timestamp" > EXTRACT(EPOCH FROM NOW() - interval '15 minutes')
                    UNION ALL
                    SELECT value FROM "CrcV2_GroupRedeemCollateralBurn"
                    WHERE "timestamp" > EXTRACT(EPOCH FROM NOW() - interval '15 minutes')
                ) outflows
            )
            SELECT
                COALESCE(c.total_balance, 0) as current_total,
                COALESCE(p.total_balance, 0) as previous_total,
                c."timestamp",
                (SELECT total FROM recent_inflows) - (SELECT total FROM recent_outflows) as net_flow_15m
            FROM current_tvl c
            CROSS JOIN previous_tvl p
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        if (await reader.ReadAsync(ct))
        {
            var currentTotal = reader.GetDecimal(0);
            var previousTotal = reader.GetDecimal(1);
            var timestamp = reader.IsDBNull(2)
                ? DateTimeOffset.UtcNow
                : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2));
            var netFlow15m = reader.GetDecimal(3);

            // Convert to CRC (divide by 1e18)
            var currentCrc = currentTotal / 1_000_000_000_000_000_000m;
            var previousCrc = previousTotal / 1_000_000_000_000_000_000m;
            var change1hCrc = currentCrc - previousCrc;
            var change1hPct = previousCrc > 0 ? (double)(change1hCrc / previousCrc * 100) : 0;

            var change15mCrc = netFlow15m / 1_000_000_000_000_000_000m;
            var change15mPct = currentCrc > 0 ? (double)(change15mCrc / currentCrc * 100) : 0;

            return new TvlSnapshot
            {
                CurrentTotalCrc = currentCrc,
                PreviousTotalCrc = previousCrc,
                Change1hCrc = change1hCrc,
                Change1hPct = change1hPct,
                Change15mCrc = change15mCrc,
                Change15mPct = change15mPct,
                Timestamp = timestamp
            };
        }

        return new TvlSnapshot();
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Safely read a double from the reader, returning NaN on overflow.
    /// PostgreSQL can return values that exceed Double.MaxValue in statistical calculations.
    /// </summary>
    private static double SafeGetDouble(NpgsqlDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetDouble(ordinal);
        }
        catch (OverflowException)
        {
            return double.NaN;
        }
    }

    /// <summary>
    /// Safely read a decimal from the reader, returning 0 on overflow.
    /// PostgreSQL numeric can exceed decimal.MaxValue (~79 octillion) with large wei values.
    /// </summary>
    private static decimal SafeGetDecimal(NpgsqlDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetDecimal(ordinal);
        }
        catch (OverflowException)
        {
            return 0m;
        }
    }

    #endregion
}

#region DTOs

public record TvlSnapshot
{
    public decimal CurrentTotalCrc { get; init; }
    public decimal PreviousTotalCrc { get; init; }
    public decimal Change1hCrc { get; init; }
    public double Change1hPct { get; init; }
    public decimal Change15mCrc { get; init; }
    public double Change15mPct { get; init; }
    public DateTimeOffset Timestamp { get; init; }
}

public record GroupTreasury
{
    public required string GroupAddress { get; init; }
    public required string Name { get; init; }
    public required string Symbol { get; init; }
    public long MemberCount { get; init; }
    public decimal TreasuryTotal { get; init; }
}

public record GroupTreasuryZScore
{
    public required string GroupAddress { get; init; }
    public required string GroupName { get; init; }
    public decimal LatestChange { get; init; }
    public decimal LatestChangeCrc { get; init; }
    public decimal CurrentBalanceCrc { get; init; }
    public double MeanChange { get; init; }
    public double StdDevChange { get; init; }
    public double ZScore { get; init; }
    public double BalancePercentage { get; init; }
    public double RateAcceleration { get; init; }
}

#endregion
