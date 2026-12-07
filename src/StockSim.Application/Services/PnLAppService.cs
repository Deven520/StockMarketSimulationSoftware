using Microsoft.EntityFrameworkCore;
using StockSim.Application.Dtos;
using StockSim.Domain.Entities;
using StockSim.Domain.Enums;
using StockSim.Domain.MarketData;
using StockSim.Domain.Trading;

namespace StockSim.Application.Services;

public class PnLAppService
{
    private readonly IStockSimDataStore _db;
    private readonly IStockDetailProvider _details;

    public PnLAppService(IStockSimDataStore db, IStockDetailProvider details)
    {
        _db = db;
        _details = details;
    }

    public async Task SettleAsync(DateTime tradeDate, CancellationToken ct = default)
    {
        var date = tradeDate.Date;
        var existing = await _db.DailyPnLs.Where(x => x.TradeDate == date).ToListAsync(ct);
        _db.DailyPnLs.RemoveRange(existing);

        var dayTrades = await _db.Trades.Where(t => t.TradeDate == date).ToListAsync(ct);
        if (dayTrades.Count == 0)
        {
            await _db.SaveChangesAsync(ct);
            return;
        }

        var symbols = dayTrades
            .Select(t => t.Symbol)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 用截止当日的全部成交重建日终持仓，避免用「当前仓」逆推历史日
        var history = await _db.Trades
            .Where(t => t.TradeDate <= date && symbols.Contains(t.Symbol))
            .OrderBy(t => t.TradeDate)
            .ThenBy(t => t.TradedAt)
            .ThenBy(t => t.CreationTime)
            .ToListAsync(ct);

        var eodByKey = new Dictionary<string, (int Qty, decimal AvgCost)>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in history.GroupBy(t => $"{t.SimAccountId}|{t.Symbol}", StringComparer.OrdinalIgnoreCase))
        {
            var cash = 0m;
            var qty = 0;
            var costTotal = 0m;
            foreach (var t in g)
            {
                EquityCurveMath.ApplyTrade(
                    ref cash, ref qty, ref costTotal,
                    t.Side, t.Price, t.Quantity, t.TotalFee);
            }

            eodByKey[g.Key] = (qty, EquityCurveMath.AvgCost(qty, costTotal));
        }

        var groups = dayTrades.GroupBy(t => new { t.SimAccountId, t.StockPoolId, t.StrategyDefinitionId, t.Symbol });
        foreach (var g in groups)
        {
            var key = $"{g.Key.SimAccountId}|{g.Key.Symbol}";
            eodByKey.TryGetValue(key, out var eod);
            var ordered = g.OrderBy(t => t.TradedAt).ThenBy(t => t.CreationTime).ToList();
            var (realized, winRate) = ComputeRealizedPnL(ordered, eod.Qty, eod.AvgCost);
            var fees = g.Sum(x => x.TotalFee);

            _db.DailyPnLs.Add(new DailyPnL
            {
                TradeDate = date,
                SimAccountId = g.Key.SimAccountId,
                StockPoolId = g.Key.StockPoolId,
                StrategyDefinitionId = g.Key.StrategyDefinitionId,
                Symbol = g.Key.Symbol,
                TradeCount = g.Count(),
                RealizedPnL = realized,
                Fees = fees,
                WinRate = winRate
            });
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <summary>按成交日重算历史 DailyPnL（含当日）。</summary>
    public async Task<int> ResettleHistoryAsync(
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        var q = _db.Trades.AsQueryable();
        if (from.HasValue) q = q.Where(t => t.TradeDate >= from.Value.Date);
        if (to.HasValue) q = q.Where(t => t.TradeDate <= to.Value.Date);

        var dates = await q
            .Select(t => t.TradeDate)
            .Distinct()
            .OrderBy(d => d)
            .ToListAsync(ct);

        foreach (var d in dates)
            await SettleAsync(d.Date, ct);

        return dates.Count;
    }

    /// <summary>
    /// 已实现盈亏：卖出按成本结算；(卖价-成本)×数量−费用；买入仅计手续费。
    /// 禁止用「卖出额−买入额」（会把建仓当成巨亏）。
    /// </summary>
    internal static (decimal Realized, decimal WinRate) ComputeRealizedPnL(
        IReadOnlyList<Trade> dayTradesChronological,
        int endOfDayQty,
        decimal endOfDayAvgCost)
    {
        // 由日终持仓逆推日初成本，再正序回放，避免用「现价均成本」误伤当日先买后卖。
        var qty = endOfDayQty;
        var costTotal = endOfDayAvgCost * endOfDayQty;

        foreach (var t in dayTradesChronological.Reverse())
        {
            if (t.Side == OrderSide.Sell)
            {
                if (qty <= 0)
                {
                    qty = t.Quantity;
                    costTotal = t.Price * t.Quantity;
                }
                else
                {
                    var avg = costTotal / qty;
                    qty += t.Quantity;
                    costTotal = avg * qty;
                }
            }
            else
            {
                if (qty <= t.Quantity)
                {
                    qty = 0;
                    costTotal = 0;
                }
                else
                {
                    costTotal -= t.Amount;
                    qty -= t.Quantity;
                    if (qty <= 0 || costTotal < 0)
                    {
                        qty = 0;
                        costTotal = 0;
                    }
                }
            }
        }

        decimal realized = 0;
        var sellCount = 0;
        var winCount = 0;

        foreach (var t in dayTradesChronological)
        {
            if (t.Side == OrderSide.Buy)
            {
                realized -= t.TotalFee;
                costTotal += t.Amount;
                qty += t.Quantity;
                continue;
            }

            sellCount++;
            var avg = qty > 0 ? costTotal / qty : t.Price;
            var tradePnl = (t.Price - avg) * t.Quantity - t.TotalFee;
            realized += tradePnl;
            if (tradePnl > 0) winCount++;

            if (qty <= t.Quantity)
            {
                qty = 0;
                costTotal = 0;
            }
            else
            {
                costTotal = avg * (qty - t.Quantity);
                qty -= t.Quantity;
            }
        }

        var winRate = sellCount == 0 ? 0m : (decimal)winCount / sellCount;
        return (Math.Round(realized, 2), Math.Round(winRate, 4));
    }

    public async Task<IReadOnlyList<DailyPnLDto>> QueryAsync(
        DateTime? from,
        DateTime? to,
        CancellationToken ct = default,
        bool poolOnly = true)
    {
        var q = _db.DailyPnLs.AsQueryable();
        if (from.HasValue) q = q.Where(x => x.TradeDate >= from.Value.Date);
        if (to.HasValue) q = q.Where(x => x.TradeDate <= to.Value.Date);

        if (poolOnly)
        {
            var pool = await GetDefaultPoolAsync(ct);
            if (pool is not null)
            {
                var symbols = await _db.StockPoolItems
                    .Where(i => i.StockPoolId == pool.Id)
                    .Select(i => i.Symbol)
                    .ToListAsync(ct);
                q = q.Where(x =>
                    (x.StockPoolId != null && x.StockPoolId == pool.Id)
                    || (x.Symbol != null && symbols.Contains(x.Symbol)));
            }
        }

        var rows = await q.OrderByDescending(x => x.TradeDate)
            .Take(500)
            .ToListAsync(ct);
        if (rows.Count == 0) return Array.Empty<DailyPnLDto>();

        var nameSymbols = rows
            .Select(x => x.Symbol)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();
        var nameBySymbol = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (nameSymbols.Count > 0)
        {
            var posNames = await _db.Positions
                .Where(p => nameSymbols.Contains(p.Symbol))
                .Select(p => new { p.Symbol, p.Name })
                .ToListAsync(ct);
            foreach (var p in posNames)
            {
                if (!string.IsNullOrWhiteSpace(p.Name))
                    nameBySymbol[p.Symbol] = p.Name;
            }

            var poolNames = await _db.StockPoolItems
                .Where(i => nameSymbols.Contains(i.Symbol))
                .Select(i => new { i.Symbol, i.Name })
                .ToListAsync(ct);
            foreach (var i in poolNames)
            {
                if (!string.IsNullOrWhiteSpace(i.Name))
                    nameBySymbol[i.Symbol] = i.Name;
            }
        }

        return rows.Select(x =>
        {
            var symbol = x.Symbol ?? "";
            nameBySymbol.TryGetValue(symbol, out var name);
            return new DailyPnLDto(
                x.Id,
                x.TradeDate,
                x.Symbol,
                string.IsNullOrWhiteSpace(name) ? (string.IsNullOrWhiteSpace(symbol) ? "-" : symbol) : name,
                x.StockPoolId,
                x.StrategyDefinitionId,
                x.TradeCount,
                x.RealizedPnL,
                x.Fees,
                x.WinRate);
        }).ToList();
    }

    public async Task<DashboardDto> GetDashboardAsync(CancellationToken ct = default)
    {
        // 当日结算；历史日结在收益曲线加载时 ResettleHistoryAsync 全量纠正
        await SettleAsync(DateTime.Today, ct);

        var account = await _db.Accounts.Include(a => a.Positions).FirstAsync(ct);
        var pool = await GetDefaultPoolAsync(ct);

        if (pool is null)
        {
            return new DashboardDto(
                0, 0, 0, 0, 0,
                account.TradingMode.ToString(),
                "模拟交易，非实盘投资建议（当前无股票池）");
        }

        var items = await _db.StockPoolItems
            .Where(i => i.StockPoolId == pool.Id)
            .ToListAsync(ct);
        var symbols = items.Select(i => i.Symbol).ToList();
        var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cash = items.Sum(i => i.AvailableCash);
        var initialCash = items.Sum(i => i.InitialCash);

        var positions = account.Positions
            .Where(p => symbolSet.Contains(p.Symbol))
            .ToList();

        // 卡片持仓改为尽量盯市：有轻量报价用最新价，否则回退成本
        var lightQuotes = symbols.Count == 0
            ? Array.Empty<LightStockQuote>()
            : await _details.GetLightQuotesAsync(symbols, ct);
        var lastBySymbol = lightQuotes
            .Where(q => q.Last > 0)
            .ToDictionary(q => q.Symbol, q => q.Last, StringComparer.OrdinalIgnoreCase);

        var mv = positions.Sum(p =>
        {
            var px = lastBySymbol.TryGetValue(p.Symbol, out var last) ? last : p.AvgCost;
            return px * p.Quantity;
        });

        var todayPnLRows = await _db.DailyPnLs
            .Where(x => x.TradeDate == DateTime.Today
                        && ((x.StockPoolId != null && x.StockPoolId == pool.Id)
                            || (x.Symbol != null && symbols.Contains(x.Symbol))))
            .Select(x => x.RealizedPnL)
            .ToListAsync(ct);
        var todayPnL = todayPnLRows.Sum();

        var todayTrades = await _db.Trades.CountAsync(
            t => t.TradeDate == DateTime.Today
                 && ((t.StockPoolId != null && t.StockPoolId == pool.Id)
                     || symbols.Contains(t.Symbol)),
            ct);

        return new DashboardDto(
            Math.Round(cash, 2),
            Math.Round(mv, 2),
            Math.Round(cash + mv, 2),
            todayPnL,
            todayTrades,
            account.TradingMode.ToString(),
            "模拟交易，非实盘投资建议（按当前股票池统计）",
            pool.Id,
            pool.Name,
            items.Count,
            Math.Round(initialCash, 2));
    }

    /// <summary>
    /// 池内个股收益序列：日终权益=现金+持股×收盘价；收益率=(权益−初始)/初始×100。
    /// </summary>
    public async Task<PoolReturnSeriesDto> GetPoolReturnSeriesAsync(
        Guid? poolId = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        var pool = poolId.HasValue
            ? await _db.StockPools.FirstOrDefaultAsync(p => p.Id == poolId.Value, ct)
            : await GetDefaultPoolAsync(ct);
        if (pool is null)
            return new PoolReturnSeriesDto(Array.Empty<string>(), Array.Empty<PoolReturnSeriesLineDto>());

        var fromDate = (from ?? DateTime.Today.AddDays(-30)).Date;
        var toDate = (to ?? DateTime.Today).Date;

        var items = await _db.StockPoolItems
            .Where(i => i.StockPoolId == pool.Id)
            .OrderBy(i => i.Symbol)
            .ToListAsync(ct);
        if (items.Count == 0)
            return new PoolReturnSeriesDto(Array.Empty<string>(), Array.Empty<PoolReturnSeriesLineDto>());

        // 曲线打开前先重算区间内（及之前）已实现日结，保证悬停「当日已实现」与表一致
        await ResettleHistoryAsync(to: toDate, ct: ct);

        var symbols = items.Select(i => i.Symbol).ToList();
        var allTrades = await _db.Trades
            .Where(t => symbols.Contains(t.Symbol)
                        && t.TradeDate <= toDate
                        && (t.StockPoolId == null || t.StockPoolId == pool.Id))
            .OrderBy(t => t.TradeDate)
            .ThenBy(t => t.TradedAt)
            .ThenBy(t => t.CreationTime)
            .ToListAsync(ct);

        var allPnls = await _db.DailyPnLs
            .Where(x => x.Symbol != null
                        && symbols.Contains(x.Symbol)
                        && x.TradeDate <= toDate
                        && ((x.StockPoolId != null && x.StockPoolId == pool.Id)
                            || symbols.Contains(x.Symbol)))
            .ToListAsync(ct);

        var closeBySymbol = new Dictionary<string, Dictionary<DateTime, decimal>>(StringComparer.OrdinalIgnoreCase);
        var lastLiveBySymbol = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            try
            {
                var detail = await _details.GetDetailAsync(item.Symbol, item.Name, ct);
                var map = new Dictionary<DateTime, decimal>();
                if (detail?.DailyBars is { Count: > 0 })
                {
                    foreach (var b in detail.DailyBars.Where(b => b.Close > 0))
                        map[b.Date.Date] = b.Close;
                }

                if (detail?.Board is { Last: > 0 })
                    lastLiveBySymbol[item.Symbol] = detail.Board.Last;

                closeBySymbol[item.Symbol] = map;
            }
            catch
            {
                closeBySymbol[item.Symbol] = new Dictionary<DateTime, decimal>();
            }
        }

        var dateSet = new SortedSet<DateTime>();
        foreach (var map in closeBySymbol.Values)
        {
            foreach (var d in map.Keys)
            {
                if (d >= fromDate && d <= toDate)
                    dateSet.Add(d);
            }
        }

        foreach (var t in allTrades)
        {
            var d = t.TradeDate.Date;
            if (d >= fromDate && d <= toDate)
                dateSet.Add(d);
        }

        if (dateSet.Count == 0 && toDate >= DateTime.Today && fromDate <= DateTime.Today)
            dateSet.Add(DateTime.Today);

        // 今日未收盘：确保有今日点，用最新价盯市
        if (toDate >= DateTime.Today && fromDate <= DateTime.Today)
            dateSet.Add(DateTime.Today);

        var dates = dateSet.ToList();
        var dateLabels = dates.Select(d => d.ToString("yyyy-MM-dd")).ToList();
        var lines = new List<PoolReturnSeriesLineDto>(items.Count);
        var posBySymbol = (await _db.Positions.AsNoTracking()
                .Where(p => symbols.Contains(p.Symbol))
                .ToListAsync(ct))
            .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var initial = item.InitialCash > 0 ? item.InitialCash : StockPoolAppService.DefaultPerStockCash;
            var symbolTrades = allTrades
                .Where(t => string.Equals(t.Symbol, item.Symbol, StringComparison.OrdinalIgnoreCase))
                .ToList();
            closeBySymbol.TryGetValue(item.Symbol, out var closes);
            closes ??= new Dictionary<DateTime, decimal>();

            var symbolPnls = allPnls
                .Where(x => string.Equals(x.Symbol, item.Symbol, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.TradeDate.Date)
                .ToDictionary(
                    g => g.Key,
                    g => new
                    {
                        Realized = g.Sum(x => x.RealizedPnL),
                        Fees = g.Sum(x => x.Fees),
                        TradeCount = g.Sum(x => x.TradeCount),
                        WinRate = g.Average(x => x.WinRate)
                    });

            var cash = initial;
            var qty = 0;
            var costTotal = 0m;
            decimal? lastClose = null;
            var tradeIdx = 0;

            // 区间前成交先回放到起点
            while (tradeIdx < symbolTrades.Count && symbolTrades[tradeIdx].TradeDate.Date < fromDate)
            {
                var t = symbolTrades[tradeIdx++];
                EquityCurveMath.ApplyTrade(
                    ref cash, ref qty, ref costTotal,
                    t.Side, t.Price, t.Quantity, t.TotalFee);
                lastClose = t.Price;
            }

            if (closes.Count > 0)
            {
                var preClose = closes
                    .Where(kv => kv.Key < fromDate)
                    .OrderByDescending(kv => kv.Key)
                    .Select(kv => (decimal?)kv.Value)
                    .FirstOrDefault();
                if (preClose is > 0)
                    lastClose = preClose;
            }

            var prevEquity = EquityCurveMath.Equity(cash, qty, lastClose ?? 0m);
            var points = new List<PoolReturnPointDto>(dates.Count);

            foreach (var day in dates)
            {
                while (tradeIdx < symbolTrades.Count && symbolTrades[tradeIdx].TradeDate.Date <= day)
                {
                    var t = symbolTrades[tradeIdx++];
                    EquityCurveMath.ApplyTrade(
                        ref cash, ref qty, ref costTotal,
                        t.Side, t.Price, t.Quantity, t.TotalFee);
                    lastClose = t.Price;
                }

                decimal mark;
                if (day == DateTime.Today
                    && lastLiveBySymbol.TryGetValue(item.Symbol, out var live)
                    && live > 0)
                {
                    mark = live;
                }
                else if (closes.TryGetValue(day, out var c) && c > 0)
                {
                    mark = c;
                }
                else
                {
                    mark = lastClose ?? 0m;
                }

                if (mark > 0)
                    lastClose = mark;

                // 末日点尽量贴齐账面可用现金/当前持仓（避免回放与调账偏差）
                var pointCash = cash;
                var pointQty = qty;
                var pointCostTotal = costTotal;
                if (day == dates[^1])
                {
                    pointCash = item.AvailableCash;
                    if (posBySymbol.TryGetValue(item.Symbol, out var pos))
                    {
                        pointQty = pos.Quantity;
                        pointCostTotal = pos.AvgCost * pos.Quantity;
                        if (mark <= 0 && pos.AvgCost > 0)
                            mark = pos.AvgCost;
                    }
                }

                var equity = EquityCurveMath.Equity(pointCash, pointQty, mark);
                var ret = EquityCurveMath.ReturnPct(equity, initial);
                var dayMtm = Math.Round(equity - prevEquity, 2);
                prevEquity = equity;

                symbolPnls.TryGetValue(day, out var pnlRow);
                var dayFees = pnlRow?.Fees ?? 0m;
                var tradeCount = pnlRow?.TradeCount ?? 0;
                var winRate = pnlRow?.WinRate ?? 0m;
                var dayPnL = (pointQty > 0 || tradeCount > 0 || Math.Abs(dayMtm) > 0.0001m)
                    ? dayMtm
                    : (pnlRow?.Realized ?? 0m);

                var mv = Math.Round(Math.Max(0, pointQty) * Math.Max(0, mark), 2);
                points.Add(new PoolReturnPointDto(
                    day.ToString("yyyy-MM-dd"),
                    ret,
                    dayPnL,
                    Math.Round(equity - initial, 2),
                    Math.Round(dayFees, 2),
                    tradeCount,
                    Math.Round(winRate, 4),
                    Math.Round(pointCash, 2),
                    Math.Round(EquityCurveMath.AvgCost(pointQty, pointCostTotal) * pointQty, 2),
                    equity,
                    mv));
            }

            lines.Add(new PoolReturnSeriesLineDto(
                item.Symbol,
                item.Name,
                item.TradeStyle,
                initial,
                points));
        }

        return new PoolReturnSeriesDto(dateLabels, lines);
    }

    public async Task<(bool Ok, string Message)> DeleteDailyPnLAsync(Guid id, CancellationToken ct = default)
    {
        var row = await _db.DailyPnLs.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return (false, "记录不存在");
        _db.DailyPnLs.Remove(row);
        await _db.SaveChangesAsync(ct);
        return (true, "已删除盈亏记录");
    }

    private async Task<StockPool?> GetDefaultPoolAsync(CancellationToken ct)
    {
        return await _db.StockPools
            .Where(p => p.IsActive)
            .OrderBy(p => p.CreationTime)
            .FirstOrDefaultAsync(ct);
    }
}
