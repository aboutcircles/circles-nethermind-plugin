# Circles Metrics Exporter

A Prometheus metrics exporter for the Circles protocol on Gnosis Chain. Collects business KPIs and liquidity monitoring metrics from the Circles indexer database and exposes them for Prometheus scraping.

## Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│                    Circles Metrics Exporter                     │
├─────────────────────────────────────────────────────────────────┤
│  ┌─────────────────────┐    ┌─────────────────────────────────┐ │
│  │  KpiCollectorService │    │  LiquidityCollectorService      │ │
│  │  (60s interval)      │    │  (300s interval)                │ │
│  └──────────┬──────────┘    └──────────────┬──────────────────┘ │
│             │                              │                     │
│  ┌──────────▼──────────┐    ┌──────────────▼──────────────────┐ │
│  │    KpiRepository     │    │     LiquidityRepository         │ │
│  │  (Business metrics)  │    │  (Group treasuries)             │ │
│  └──────────┬──────────┘    └──────────────┬──────────────────┘ │
│             │                              │                     │
│             └──────────────┬───────────────┘                     │
│                            ▼                                     │
│                   ┌─────────────────┐                            │
│                   │  PostgreSQL DB  │                            │
│                   │  (Circles Indexer)                           │
│                   └─────────────────┘                            │
├─────────────────────────────────────────────────────────────────┤
│  Endpoints:                                                      │
│  • /metrics  - Prometheus metrics (prometheus-net)               │
│  • /health   - Health check                                      │
│  • /ready    - Readiness check                                   │
│  • /         - Service info                                      │
└─────────────────────────────────────────────────────────────────┘
```

## Features

1. **Business KPIs** - User registrations, trusts, minting, transfers
2. **Liquidity Monitoring** - Group treasury balances and aggregate treasury TVL
3. **Drain Detection** - Z-score based anomaly detection for unusual treasury outflows

Balancer shut down (pools withdrawal-only since 2026-10-30, V3 Vault paused 2026-11-30), so the
Balancer vault, TVL, drain, sybil and whale metrics and the Balancer price fallback were removed.

## What Gets Tracked

### Group Treasuries

Tracks **ALL groups with non-zero treasury balance** (filter: `SUM(balance) > 0`).

Data sources:
- `V_CrcV2_Groups` - Group metadata (address, name, symbol, memberCount)
- `CrcV2_CreateVault` - Vault creation events
- `V_CrcV2_GroupVaultBalancesByToken` - Collateral balances per vault

### Drain Detection

Uses **z-score based statistical anomaly detection** comparing the current hourly change against a 30-day historical baseline:

```
z-score = (current_change - mean_change) / std_dev_change
```

Thresholds (`Metrics:DrainDetection`):
- `z < -3.0` → Warning
- `z < -4.0` plus a minimum share of the balance, a minimum CRC amount and a rate spike → Critical

## Configuration

### Environment Variables

| Variable | Description | Required |
|----------|-------------|----------|
| `ConnectionStrings__CirclesDb` | PostgreSQL connection string for Circles indexer | Yes |
| `CoinGecko__ApiKey` | CoinGecko API key for CRC price data | No |
| `Pricing__FallbackCrcPriceUsd` | Fallback CRC price when CoinGecko unavailable (default: `0.01`) | No |
| `Pricing__CacheExpiryMinutes` | Price cache TTL in minutes (default: `5`) | No |

In `docker-compose.gnosis.yml`, the metrics exporter supports a separate database connection via `METRICS_DB_HOST`, `METRICS_DB_USER`, and `METRICS_DB_PASSWORD` variables (falls back to the main `POSTGRES_*` vars if unset).

### Docker Compose Profile

The metrics exporter is **opt-in** via the `metrics` compose profile:

```bash
# Start with metrics exporter enabled
docker compose -f docker/docker-compose.gnosis.yml --profile metrics up -d

# Without metrics exporter (default)
docker compose -f docker/docker-compose.gnosis.yml up -d
```

Resource limits: 1 CPU, 512 MB RAM.

### appsettings.json

```json
{
  "ConnectionStrings": {
    "CirclesDb": "Host=...;Port=5432;Database=...;Username=...;Password=..."
  },
  "Metrics": {
    "KpiCollectionIntervalSeconds": 60,
    "LiquidityCollectionIntervalSeconds": 300
  }
}
```

## Exposed Metrics

### Business KPIs (`BusinessKpiMetrics.cs`)

| Metric | Type | Description |
|--------|------|-------------|
| `circles_total_humans` | Gauge | Total registered users |
| `circles_active_trusts` | Gauge | Current trust relationships |
| `circles_daily_mint_volume_crc` | Gauge | CRC minted in last 24h |
| `circles_daily_transfer_volume_crc` | Gauge | CRC transferred in last 24h |
| `circles_gini_coefficient` | Gauge | Wealth distribution (0=equal, 1=unequal), excludes infrastructure |
| `circles_gini_coefficient_by_type` | Gauge | Gini per account type (human/group/org) |
| `circles_money_velocity` | Gauge | Transfer volume / total supply |
| `circles_infrastructure_holdings_crc` | Gauge | CRC held by Balancer vaults + group treasuries |
| `circles_economic_actors_holdings_crc` | Gauge | CRC held by economic actors (excluding infrastructure) |
| `circles_infrastructure_holdings_percentage` | Gauge | % of total CRC in infrastructure (0-100) |
| `circles_economic_actors_holdings_percentage` | Gauge | % of total CRC held by economic actors (0-100) |
| ... | | See `BusinessKpiMetrics.cs` for full list |

### Liquidity Metrics (`LiquidityMetrics.cs`)

| Metric | Type | Labels | Description |
|--------|------|--------|-------------|
| `circles_group_treasury_total` | Gauge | `group_address`, `group_name` | Total collateral per group |
| `circles_group_member_count` | Gauge | `group_address`, `group_name` | Members per group |
| `circles_group_treasury_tvl_total` | Gauge | - | Total collateral across all groups (CRC) |
| `circles_group_treasury_tvl_change_pct_1h` / `_15m` | Gauge | - | Aggregate treasury TVL change |
| `circles_group_treasury_zscore` | Gauge | `group_address`, `group_name` | Z-score of hourly treasury change |
| `circles_group_treasury_anomaly` | Gauge | `group_address`, `group_name`, `severity` | 1 if anomaly detected |
| `circles_liquidity_collection_duration_seconds_total` | Counter | - | Time spent collecting |
| `circles_liquidity_collection_errors_total` | Counter | `metric` | Errors by type |

## File Structure

```
Circles.Metrics.Exporter/
├── Program.cs                    # Entry point, DI setup
├── BusinessKpiMetrics.cs         # Business KPI metric definitions
├── LiquidityMetrics.cs           # Liquidity metric definitions
├── appsettings.json              # Configuration
└── Services/
    ├── KpiRepository.cs          # SQL queries for business KPIs
    ├── KpiCollectorService.cs    # Background service (60s)
    ├── LiquidityRepository.cs    # SQL queries for liquidity
    ├── LiquidityCollectorService.cs  # Background service (5min)
    └── PriceService.cs           # CoinGecko price fetching (optional)
```

## Running

### Local Development

```bash
cd src/Metrics/Circles.Metrics.Exporter
dotnet run
```

Access:
- http://localhost:9100/metrics - Prometheus metrics
- http://localhost:9100/health - Health check
- http://localhost:9100/ready - Readiness check (used by Docker healthcheck)
- http://localhost:9100/ - Service info

### Docker

The exporter is included in the observability stack:

```bash
docker compose -f docker/docker-compose.observability.yml up -d
```

Prometheus is pre-configured to scrape `metrics-exporter:9100`.

## Database Views Used

| View | Purpose |
|------|---------|
| `V_CrcV2_Groups` | Group metadata |
| `V_CrcV2_GroupVaultBalancesByToken` | Group vault collateral |
| `V_CrcV2_TrustRelations` | Active trust relationships |
| `V_CrcV2_BalancesByAccountAndToken` | Account balances |
| `CrcV2_CreateVault` | Vault creation events |
| `CrcV2_Erc20WrapperTransfer` | Token transfers |
| `CrcV1_Signup` / `CrcV2_RegisterHuman` | User registrations |
| `CrcV2_PersonalMint` | Minting events |
| `CrcV2_TransferSingle` | Transfer events |

## Alert Rules

See `docker/observability/prometheus-alerts-liquidity.yml` for Prometheus alert rules covering:

- Group treasury TVL drops
- Group treasury depletion
- Collection health
