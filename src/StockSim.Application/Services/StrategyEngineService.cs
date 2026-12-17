using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StockSim.Application.Services.Alerts;
using StockSim.Domain.Entities;
using StockSim.Domain.Enums;
using StockSim.Domain.MarketData;
using StockSim.Domain.Strategies;
using StockSim.Domain.Trading;

namespace StockSim.Application.Services;

/// <summary>
/// Worker：开市连续竞价下的自适应做T（状态机 + VWAP锚点 + 盘中 Overrides + 决策日志）；
/// 另含趋势股按预测低位建仓（不做日内做T）。
/// </summary>
public class StrategyEngineService
{
    /// <summary>趋势股单标的建仓成本上限。</summary>
    public const decimal TrendMaxPositionCash = 200_000m;

    /// <summary>现价相对预测低位的软带宽（上方允许触及即买）。</summary>
    public const decimal TrendLowSoftBandPct = 1.5m;

    private readonly IStockSimDataStore _db;
    private readonly IMarketDataProvider _marketData;
    private readonly IStrategyEvaluator _evaluator;
    private readonly IMatchingEngine _matchingEngine;
    private readonly IRiskChecker _riskChecker;
    private readonly IntradaySessionTracker _sessionTracker;
    private readonly AdaptiveOverrideService _adaptive;
    private readonly ITradeAlertNotifier _alerts;
    private readonly ILogger<StrategyEngineService> _logger;
    private readonly ConcurrentDictionary<string, SymbolRuntimeState> _runtime = new(StringComparer.OrdinalIgnoreCase);

    public StrategyEngineService(
        IStockSimDataStore db,
        IMarketDataProvider marketData,
        IStrategyEvaluator evaluator,
        IMatchingEngine matchingEngine,
        IRiskChecker riskChecker,
        IntradaySessionTracker sessionTracker,
        AdaptiveOverrideService adaptive,
        ITradeAlertNotifier alerts,
        ILogger<StrategyEngineService> logger)
    {
        _db = db;
        _marketData = marketData;
        _evaluator = evaluator;
        _matchingEngine = matchingEngine;
        _riskChecker = riskChecker;
        _sessionTracker = sessionTracker;
        _adaptive = adaptive;
        _alerts = alerts;
        _logger = logger;
    }

    /// <summary>创业板指，用于路径过滤器。</summary>
    public const string PathFilterIndexSymbol = "399006";

    public async Task<int> EvaluateOnceAsync(CancellationToken ct = default)
    {
        var now = DateTime.Now;
        if (!AShareMarketSession.IsContinuousAuction(now))
        {
            return 0;
        }

        decimal? indexChangePct = null;
        try
        {
            var idx = await _marketData.GetLastAsync(PathFilterIndexSymbol, ct);
            if (idx is not null)
                indexChangePct = idx.ChangePercent;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Path filter index {Symbol} unavailable", PathFilterIndexSymbol);
        }

        var account = await _db.Accounts.Include(a => a.Positions).FirstOrDefaultAsync(ct);
        if (account is null) return 0;

        var bindings = await _db.StrategyBindings
            .Where(b => b.IsEnabled)
            .OrderByDescending(b => b.Priority)
            .ToListAsync(ct);

        var strategies = await _db.Strategies
            .Include(s => s.Versions)
            .Where(s => s.IsEnabled)
            .ToListAsync(ct);

        var poolItems = await _db.StockPoolItems.ToListAsync(ct);
        var filled = 0;

        foreach (var binding in bindings)
        {
            var strategy = strategies.FirstOrDefault(s => s.Id == binding.StrategyDefinitionId);
            if (strategy is null) continue;

            var version = strategy.Versions.FirstOrDefault(v => v.Id == strategy.CurrentVersionId)
                          ?? strategy.Versions.MaxBy(v => v.VersionNumber);
            if (version is null) continue;

            var policy = StrategyParameters.FromJson(version.ParametersJson);
            var symbols = new List<string>();
            if (!string.IsNullOrWhiteSpace(binding.Symbol))
            {
                symbols.Add(binding.Symbol);
            }
            else if (binding.StockPoolId.HasValue)
            {
                symbols.AddRange(poolItems
                    .Where(i => i.StockPoolId == binding.StockPoolId
                                && i.BoundStrategyId == null
                                && !StockTradeStyleHelper.IsTrendLike(i.TradeStyle))
                    .Select(i => i.Symbol));
            }

            foreach (var symbol in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var poolItem = poolItems.FirstOrDefault(i =>
                    string.Equals(i.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
                    && (binding.StockPoolId == null || i.StockPoolId == binding.StockPoolId));

                // 趋势股/次日预选入库：不走日内做T状态机（观察/跟踪，保留仓位与资金）
                if (poolItem is not null && StockTradeStyleHelper.IsTrendLike(poolItem.TradeStyle))
                    continue;

                var quote = await _marketData.GetLastAsync(symbol, ct);
                if (quote is null) continue;

                var position = account.Positions.FirstOrDefault(p => p.Symbol == symbol);
                if (position is not null && string.IsNullOrWhiteSpace(position.Name) && poolItem is not null)
                    position.Name = poolItem.Name;

                var runtime = await GetOrLoadRuntimeAsync(symbol, now, ct);
                // 相对盘中已跟踪开盘价异常跳动（如模拟假价混入）则跳过本轮，避免错价成交
                var prevSnap = _sessionTracker.TryGet(symbol);
                if (prevSnap is { Open: > 0 } && quote.LastPrice > 0)
                {
                    var jumpPct = Math.Abs(quote.LastPrice - prevSnap.Open) / prevSnap.Open * 100m;
                    if (jumpPct > 25m)
                    {
                        _logger.LogWarning(
                            "Skip abnormal quote {Symbol}: last={Last} open={Open} jump={Jump:F1}%",
                            symbol, quote.LastPrice, prevSnap.Open, jumpPct);
                        continue;
                    }
                }

                // Bid/Ask 相对 Last 严重偏离时跳过（卖出用 Bid、买入用 Ask，脏盘口会直接打出天价成交）
                if (!QuotePriceGuard.IsBookConsistent(quote))
                {
                    _logger.LogWarning(
                        "Skip inconsistent book {Symbol}: last={Last} bid={Bid} ask={Ask}",
                        symbol, quote.LastPrice, quote.Bid, quote.Ask);
                    continue;
                }

                var snap = _sessionTracker.Update(quote, now);
                var (regime, phase, pathReason) = IntradayPathClassifier.Classify(
                    snap, now, runtime.PathRegime, runtime.PathPhase, policy.Path);
                runtime.PathRegime = regime;
                runtime.PathPhase = phase;
                runtime.PathReason = pathReason;

                var playbook = PathPlaybookResolver.Resolve(regime, policy.Path);
                var bounceFromLow = PathPlaybookResolver.BounceFromDayLowPct(snap.Last, snap.DayLow);
                var aboveVwap = snap.Vwap > 0 && snap.Last >= snap.Vwap;
                playbook = PathPlaybookResolver.ApplyIndexFilter(
                    playbook, regime, indexChangePct, bounceFromLow, aboveVwap);

                var atrRef = snap.PrevClose > 0 ? snap.PrevClose
                    : snap.Open > 0 ? snap.Open
                    : snap.Last;
                var atrPct = TSpreadTarget.TryResolveAtrPct(policy.Forecast, atrRef);
                var overrides = _adaptive.Adjust(
                    policy, runtime, snap, now, playbook, atrPct, indexChangePct);
                var effective = policy.ToEffective(overrides);
                var anchor = _sessionTracker.ResolveAnchor(effective.Anchor, snap);
                if (anchor <= 0) anchor = quote.LastPrice;
                var deviation = (quote.LastPrice - anchor) / anchor * 100m;
                var roundTripsToday = await TodayCompletedRoundTripsAsync(account.Id, symbol, ct);

                // 日亏停机用 T 配对净利（毛利−费），与复盘 CyclePnl 口径一致，避免成本法假停机
                runtime.DayRealizedPnL = await ApproxDayCycleNetAsync(account.Id, symbol, ct);

                // 做T：「有钱低吸、有仓高抛」，无持仓也可先买；不再强制建底仓
                var needsBaseBuild = false;
                var canDoT = IsAllowTDay(poolItem, now);

                var ctx = new EvaluateContext
                {
                    Policy = policy,
                    Effective = effective,
                    Quote = quote,
                    Position = position,
                    Runtime = runtime,
                    AnchorPrice = anchor,
                    DeviationPct = deviation,
                    VolumeRatio = snap.VolumeRatio,
                    RealizedVolPct = snap.RealizedVolPct,
                    Now = now,
                    StrategyDefinitionId = strategy.Id,
                    StockPoolId = binding.StockPoolId ?? poolItem?.StockPoolId,
                    TradesToday = roundTripsToday,
                    AvailableCash = poolItem?.AvailableCash ?? account.Cash,
                    CanDoT = canDoT,
                    NeedsBaseBuild = needsBaseBuild,
                    PullbackFromHighPct = snap.PullbackFromHighPct,
                    ReferencePrice = snap.PrevClose > 0 ? snap.PrevClose : snap.Open
                };

                var stateBefore = runtime.State;
                var signal = _evaluator.Evaluate(ctx);
                var stateChanged = stateBefore != runtime.State;

                if (signal.Action == SignalAction.None)
                {
                    if (stateChanged)
                        await PersistRuntimeAsync(runtime, ct);

                    // 抽样记录未触发（避免刷屏：仅在接近阈值时记）
                    if (Math.Abs(deviation) >= Math.Min(Math.Abs(effective.BuyDeviationPct), effective.SellDeviationPct) * 0.8m)
                    {
                        await AddDecisionLogAsync(symbol, runtime, signal, quote, anchor, deviation, effective, strategy.Id, signal.Reason, ct);
                        await _db.SaveChangesAsync(ct);
                    }

                    continue;
                }

                decimal? cashBudget = poolItem?.AvailableCash;
                // 关 OpenT / ForceFlat 超配减仓 / 建底仓：不占往返上限
                var bypassMaxTrades = signal.IsBaseBuild
                    || !signal.CountsTowardOpenT
                    || (signal.Action == SignalAction.Buy && runtime.OpenTQty >= 100);
                var tradesForLimit = bypassMaxTrades ? 0 : roundTripsToday;
                int? maxTrades = bypassMaxTrades ? null : effective.MaxTradesPerDay;

                var risk = _riskChecker.Validate(
                    signal, account, position, quote, tradesForLimit, cashBudget);
                if (!risk.IsAllowed)
                {
                    _db.Orders.Add(new Order
                    {
                        SimAccountId = account.Id,
                        StrategyDefinitionId = strategy.Id,
                        StockPoolId = binding.StockPoolId ?? poolItem?.StockPoolId,
                        Symbol = symbol,
                        Side = signal.Action == SignalAction.Buy ? OrderSide.Buy : OrderSide.Sell,
                        Quantity = signal.Quantity,
                        Price = signal.Price,
                        Status = OrderStatus.Rejected,
                        RejectReason = risk.Reason,
                        TradeDate = DateTime.Today,
                        IsManual = false
                    });
                    await AddDecisionLogAsync(symbol, runtime, signal, quote, anchor, deviation, effective, strategy.Id, risk.Reason, ct);
                    await _db.SaveChangesAsync(ct);
                    continue;
                }

                var result = _matchingEngine.PlaceAndFill(
                    account,
                    position,
                    signal,
                    DateTime.Today,
                    isManual: false,
                    maxTrades,
                    tradesForLimit,
                    cashBudget,
                    onCashBudgetChanged: poolItem is null
                        ? null
                        : newCash => { poolItem.AvailableCash = newCash; });

                var pos = account.Positions.FirstOrDefault(p => p.Symbol == symbol);
                if (pos is not null && poolItem is not null && string.IsNullOrWhiteSpace(pos.Name))
                    pos.Name = poolItem.Name;

                _db.Orders.Add(result.Order);
                if (result.Trade is not null)
                {
                    _db.Trades.Add(result.Trade);
                    filled++;
                    UpdateRuntimeAfterFill(runtime, signal, result.Trade);

                    // 仅显式建底仓才抬 BaseQuantity；倒T/低吸加仓不写入底仓，否则高抛会被「保留底仓」卡死
                    if (signal.Action == SignalAction.Buy && signal.IsBaseBuild)
                    {
                        var posAfter = account.Positions.FirstOrDefault(p =>
                            string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
                        if (posAfter is not null && posAfter.Quantity >= 100)
                        {
                            posAfter.BaseQuantity = Math.Max(posAfter.BaseQuantity, posAfter.Quantity);
                            posAfter.SellableQuantity = Math.Max(posAfter.SellableQuantity, posAfter.Quantity);
                        }
                    }
                }

                await AddDecisionLogAsync(symbol, runtime, signal, quote, anchor, deviation, effective, strategy.Id,
                    result.Trade is null ? result.Order.RejectReason : null, ct);
                await PersistRuntimeAsync(runtime, ct);
                await _db.SaveChangesAsync(ct);

                if (result.Trade is not null && poolItem?.NotifyOnTrade == true)
                {
                    await TryNotifyTradeAsync(
                        poolItem,
                        result.Trade,
                        strategy.Name,
                        ct);
                }
            }
        }

        filled += await EvaluateTrendSwingEntriesAsync(account, poolItems, now, ct);
        return filled;
    }

    /// <summary>
    /// 趋势股：下一交易日起，现价贴近当日预测低位时建仓；成本上限 20 万；建完不做 T。
    /// </summary>
    private async Task<int> EvaluateTrendSwingEntriesAsync(
        SimAccount account,
        List<StockPoolItem> poolItems,
        DateTime now,
        CancellationToken ct)
    {
        var trendItems = poolItems
            .Where(i => StockTradeStyleHelper.IsTrendLike(i.TradeStyle))
            .ToList();
        if (trendItems.Count == 0) return 0;

        var symbols = trendItems.Select(i => i.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var forecasts = await _db.PriceRangeForecasts
            .Where(f => f.ForecastForDate == now.Date && symbols.Contains(f.Symbol))
            .ToListAsync(ct);
        var forecastBySymbol = forecasts
            .GroupBy(f => f.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.Source switch
                    {
                        ForecastSource.CalibratedAi => 0,
                        ForecastSource.Ai => 1,
                        ForecastSource.AtrBaseline => 2,
                        _ => 3
                    })
                    .ThenByDescending(x => x.CreationTime)
                    .First(),
                StringComparer.OrdinalIgnoreCase);

        var filled = 0;
        foreach (var item in trendItems)
        {
            // 与做T一致：入池当日观察，AllowTFromDate（下一交易日）起才可自动建仓
            if (!IsAllowTDay(item, now))
                continue;

            var position = account.Positions.FirstOrDefault(p =>
                string.Equals(p.Symbol, item.Symbol, StringComparison.OrdinalIgnoreCase));
            var heldCost = position is null ? 0m : position.AvgCost * position.Quantity;
            if (heldCost >= TrendMaxPositionCash - 1m)
                continue;
            if (position is { Quantity: >= 100 } && heldCost >= TrendMaxPositionCash * 0.95m)
                continue;

            if (!forecastBySymbol.TryGetValue(item.Symbol, out var fc) || fc.PredictedLow <= 0)
            {
                _logger.LogDebug("Trend skip {Symbol}: no PredictedLow for {Date:yyyy-MM-dd}", item.Symbol, now.Date);
                continue;
            }

            var quote = await _marketData.GetLastAsync(item.Symbol, ct);
            if (quote is null || quote.IsSuspended || quote.IsLimitUp)
                continue;

            if (!QuotePriceGuard.IsBookConsistent(quote))
            {
                _logger.LogWarning(
                    "Trend skip inconsistent book {Symbol}: last={Last} bid={Bid} ask={Ask}",
                    item.Symbol, quote.LastPrice, quote.Bid, quote.Ask);
                continue;
            }

            var price = QuotePriceGuard.SafeAsk(quote);
            if (price <= 0) continue;

            var low = fc.PredictedLow;
            var upper = low * (1m + TrendLowSoftBandPct / 100m);
            var lower = low * (1m - TrendLowSoftBandPct / 100m);
            if (price > upper || price < lower)
                continue;

            var remainBudget = Math.Min(item.AvailableCash, TrendMaxPositionCash - heldCost);
            if (remainBudget < price * 100)
                continue;

            var qty = AlignLot((int)Math.Floor(remainBudget / price));
            if (qty < 100) continue;

            var signal = new TradeSignal
            {
                Symbol = item.Symbol,
                Action = SignalAction.Buy,
                Quantity = qty,
                Price = price,
                Reason = $"趋势低位建仓 预测低{low:F2} 现价{price:F2} 预算{remainBudget:F0}",
                StrategyDefinitionId = item.BoundStrategyId,
                StockPoolId = item.StockPoolId,
                IsBaseBuild = true
            };

            var cashBudget = item.AvailableCash;
            var risk = _riskChecker.Validate(signal, account, position, quote, tradesToday: 0, cashBudget);
            if (!risk.IsAllowed)
            {
                _db.Orders.Add(new Order
                {
                    SimAccountId = account.Id,
                    StrategyDefinitionId = item.BoundStrategyId,
                    StockPoolId = item.StockPoolId,
                    Symbol = item.Symbol,
                    Side = OrderSide.Buy,
                    Quantity = qty,
                    Price = price,
                    Status = OrderStatus.Rejected,
                    RejectReason = risk.Reason,
                    TradeDate = DateTime.Today,
                    IsManual = false
                });
                await _db.SaveChangesAsync(ct);
                continue;
            }

            var result = _matchingEngine.PlaceAndFill(
                account,
                position,
                signal,
                DateTime.Today,
                isManual: false,
                maxTradesPerDay: null,
                tradesToday: 0,
                cashBudget,
                onCashBudgetChanged: newCash => { item.AvailableCash = newCash; });

            var pos = account.Positions.FirstOrDefault(p =>
                string.Equals(p.Symbol, item.Symbol, StringComparison.OrdinalIgnoreCase));
            if (pos is not null && string.IsNullOrWhiteSpace(pos.Name))
                pos.Name = item.Name;

            _db.Orders.Add(result.Order);
            if (result.Trade is not null)
            {
                _db.Trades.Add(result.Trade);
                filled++;
                if (pos is not null && pos.BaseQuantity < 100 && pos.Quantity >= 100)
                {
                    pos.BaseQuantity = pos.Quantity;
                    pos.SellableQuantity = Math.Max(pos.SellableQuantity, pos.Quantity);
                }

                _logger.LogInformation(
                    "Trend entry filled {Symbol} qty={Qty} px={Px} low={Low}",
                    item.Symbol, result.Trade.Quantity, result.Trade.Price, low);

                if (item.NotifyOnTrade)
                    await TryNotifyTradeAsync(item, result.Trade, "趋势低位建仓", ct);
            }

            await _db.SaveChangesAsync(ct);
        }

        return filled;
    }

    private static int AlignLot(int qty) => qty / 100 * 100;

    private async Task TryNotifyTradeAsync(
        StockPoolItem poolItem,
        Trade trade,
        string? strategyName,
        CancellationToken ct)
    {
        try
        {
            var side = trade.Side == OrderSide.Buy ? "买入" : "卖出";
            await _alerts.NotifyAsync(new TradeAlertMessage(
                poolItem.Symbol,
                poolItem.Name,
                side,
                trade.Quantity,
                trade.Price,
                DateTime.Now,
                strategyName,
                trade.Id), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Trade alert failed for {Symbol}", poolItem.Symbol);
        }
    }

    private static void UpdateRuntimeAfterFill(SymbolRuntimeState runtime, TradeSignal signal, Trade trade)
    {
        // 粗略连亏：卖出价低于上次买 / 买入高于上次卖
        if (signal.Action == SignalAction.Sell)
        {
            runtime.LastSellPrice = trade.Price;
            // ForceFlat 超配减仓不计入 OpenT，避免尾盘卖完立刻买回空转
            if (!signal.IsBaseBuild && signal.CountsTowardOpenT)
                runtime.OpenTQty += trade.Quantity;
            if (runtime.LastBuyPrice.HasValue && trade.Price < runtime.LastBuyPrice.Value)
                runtime.ConsecutiveLosses++;
            else
                runtime.ConsecutiveLosses = 0;
        }
        else if (signal.Action == SignalAction.Buy)
        {
            runtime.LastBuyPrice = trade.Price;
            if (!signal.IsBaseBuild && runtime.OpenTQty > 0)
            {
                runtime.OpenTQty = Math.Max(0, runtime.OpenTQty - trade.Quantity);
                if (runtime.OpenTQty <= 0)
                {
                    runtime.OpenTQty = 0;
                    runtime.LastSellPrice = null;
                }
            }

            if (runtime.LastSellPrice.HasValue && trade.Price > runtime.LastSellPrice.Value)
                runtime.ConsecutiveLosses++;
            else if (runtime.LastSellPrice.HasValue && trade.Price <= runtime.LastSellPrice.Value)
                runtime.ConsecutiveLosses = 0;
        }

        runtime.UpdatedAt = DateTime.UtcNow;
    }

    private async Task<SymbolRuntimeState> GetOrLoadRuntimeAsync(string symbol, DateTime now, CancellationToken ct)
    {
        if (_runtime.TryGetValue(symbol, out var mem))
        {
            mem.ResetIfNewDay(now.Date);
            return mem;
        }

        var row = await _db.StrategyRuntimeStates
            .FirstOrDefaultAsync(r => r.Symbol == symbol && r.TradeDate == now.Date, ct);

        var state = new SymbolRuntimeState
        {
            Symbol = symbol,
            TradeDate = now.Date
        };

        if (row is not null)
        {
            state.State = Enum.TryParse<TState>(row.State, true, out var st) ? st : TState.Idle;
            state.ConsecutiveLosses = row.ConsecutiveLosses;
            state.DayRealizedPnL = row.DayRealizedPnL;
            state.LastSellPrice = row.LastSellPrice;
            state.LastBuyPrice = row.LastBuyPrice;
            state.OpenTQty = row.OpenTQty;
            if (Enum.TryParse<IntradayPathRegime>(row.PathRegime, true, out var pr))
                state.PathRegime = pr;
            if (Enum.TryParse<PathPhase>(row.PathPhase, true, out var pp))
                state.PathPhase = pp;
            if (!string.IsNullOrWhiteSpace(row.OverridesJson))
            {
                try
                {
                    state.Overrides = JsonSerializer.Deserialize<RuntimeOverrides>(row.OverridesJson) ?? new();
                }
                catch
                {
                    state.Overrides = new();
                }
            }
        }

        _runtime[symbol] = state;
        return state;
    }

    private async Task PersistRuntimeAsync(SymbolRuntimeState runtime, CancellationToken ct)
    {
        var row = await _db.StrategyRuntimeStates
            .FirstOrDefaultAsync(r => r.Symbol == runtime.Symbol && r.TradeDate == runtime.TradeDate, ct);
        if (row is null)
        {
            row = new StrategyRuntimeStateRow
            {
                Symbol = runtime.Symbol,
                TradeDate = runtime.TradeDate
            };
            _db.StrategyRuntimeStates.Add(row);
        }

        row.State = runtime.State.ToString();
        row.ConsecutiveLosses = runtime.ConsecutiveLosses;
        row.DayRealizedPnL = runtime.DayRealizedPnL;
        row.LastSellPrice = runtime.LastSellPrice;
        row.LastBuyPrice = runtime.LastBuyPrice;
        row.OpenTQty = runtime.OpenTQty;
        row.PathRegime = runtime.PathRegime.ToString();
        row.PathPhase = runtime.PathPhase.ToString();
        row.OverridesJson = JsonSerializer.Serialize(runtime.Overrides);
        row.LastModificationTime = DateTime.UtcNow;
        // SaveChanges 由调用方统一提交（或此处立即提交以确保崩溃恢复）
        await _db.SaveChangesAsync(ct);
    }

    private async Task AddDecisionLogAsync(
        string symbol,
        SymbolRuntimeState runtime,
        TradeSignal signal,
        QuoteTick quote,
        decimal anchor,
        decimal deviation,
        EffectiveStrategyParams effective,
        Guid strategyId,
        string? blockedBy,
        CancellationToken ct)
    {
        _db.StrategyDecisionLogs.Add(new StrategyDecisionLog
        {
            Symbol = symbol,
            TradeDate = DateTime.Today,
            DecidedAt = DateTime.UtcNow,
            State = runtime.State.ToString(),
            Action = signal.Action.ToString(),
            Reason = signal.Reason,
            LastPrice = quote.LastPrice,
            AnchorPrice = anchor,
            DeviationPct = deviation,
            EffectiveParamsJson = JsonSerializer.Serialize(new
            {
                effective.BuyDeviationPct,
                effective.SellDeviationPct,
                effective.PositionPctPerTrade,
                effective.Anchor,
                effective.Paused
            }),
            StrategyDefinitionId = strategyId,
            BlockedBy = blockedBy
        });
        await Task.CompletedTask;
    }

    private async Task<List<TCyclePnlEstimator.Leg>> LoadTodayLegsAsync(
        Guid accountId, string symbol, CancellationToken ct)
    {
        var trades = await _db.Trades
            .Where(t => t.SimAccountId == accountId && t.Symbol == symbol && t.TradeDate == DateTime.Today)
            .OrderBy(t => t.TradedAt)
            .ThenBy(t => t.Id)
            .Select(t => new { t.Side, t.Price, t.Quantity, t.TotalFee })
            .ToListAsync(ct);

        return trades
            .Select(t => new TCyclePnlEstimator.Leg(t.Side, t.Price, t.Quantity, t.TotalFee))
            .ToList();
    }

    private async Task<decimal> ApproxDayCycleNetAsync(Guid accountId, string symbol, CancellationToken ct)
    {
        var legs = await LoadTodayLegsAsync(accountId, symbol, ct);
        return TCyclePnlEstimator.CycleNet(legs);
    }

    private async Task<int> TodayCompletedRoundTripsAsync(Guid accountId, string symbol, CancellationToken ct)
    {
        var legs = await LoadTodayLegsAsync(accountId, symbol, ct);
        return TCyclePnlEstimator.CompletedRoundTrips(legs);
    }

    /// <summary>null AllowTFromDate = 旧数据，有底仓即可做 T；否则需到起始日。</summary>
    private static bool IsAllowTDay(StockPoolItem? item, DateTime now)
    {
        if (item?.AllowTFromDate is null) return true;
        return now.Date >= item.AllowTFromDate.Value.Date;
    }
}
