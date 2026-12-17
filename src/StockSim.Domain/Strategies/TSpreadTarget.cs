namespace StockSim.Domain.Strategies;

/// <summary>
/// 做T目标捕获价差：由 ATR%、盘中已实现波动、板块/指数涨跌合成，
/// 再映射为卖偏离/回撤下限，并约束 BoughtLow 未达目标不平仓。
/// </summary>
public static class TSpreadTarget
{
    public const decimal AtrWeight = 0.55m;
    public const decimal RvWeight = 0.30m;
    public const decimal SectorWeight = 0.15m;

    public const decimal MinTargetPct = 0.90m;
    public const decimal MaxTargetPct = 4.50m;

    /// <summary>卖偏离 / 倒T平仓至少吃到目标价差的比例。</summary>
    public const decimal CaptureFraction = 0.50m;

    /// <summary>回撤卖阈值约为目标的比例。</summary>
    public const decimal PullbackFraction = 0.35m;

    public const decimal PullbackFloorPct = 0.55m;

    /// <summary>允许卖偏离超过 ParamRange.Max 的硬顶（%）。</summary>
    public const decimal MaxSellDeviationPct = 3.50m;

    /// <summary>往返费折合%的倍数下限（约 2.5×）。</summary>
    public const decimal FeeMultipleFloor = 2.5m;

    /// <summary>
    /// targetSpreadPct ≈ clip(k1·ATR% + k2·RV% + k3·f(板块))。
    /// </summary>
    public static decimal ComputeTargetSpreadPct(
        decimal? atrPct,
        decimal realizedVolPct,
        decimal? sectorIndexRetPct)
    {
        var atr = atrPct is > 0.05m ? atrPct.Value : 1.50m;
        // 盘中 RV 与 Adaptive 的 expectedVol=0.6 同量纲；放大为日波幅代理
        var rv = realizedVolPct > 0
            ? Math.Clamp(realizedVolPct * 1.25m, 0.35m, 5.0m)
            : 0.75m;
        var sector = SectorTerm(sectorIndexRetPct);
        var raw = AtrWeight * atr + RvWeight * rv + SectorWeight * sector;
        return Math.Clamp(raw, MinTargetPct, MaxTargetPct);
    }

    /// <summary>板块大涨抬高目标（推迟卖）；大跌略降目标。</summary>
    public static decimal SectorTerm(decimal? sectorIndexRetPct)
    {
        if (sectorIndexRetPct is not { } x)
            return 0.80m;

        if (x >= 1.5m)
            return Math.Clamp(0.90m + x * 0.30m, 0.90m, 2.40m);
        if (x <= -1.5m)
            return Math.Clamp(0.55m + x * 0.08m, 0.25m, 0.80m);
        return Math.Clamp(0.70m + Math.Abs(x) * 0.12m, 0.50m, 1.20m);
    }

    public static decimal MinSellDeviationPct(decimal targetSpreadPct)
        => Math.Clamp(
            Math.Max(targetSpreadPct * CaptureFraction, EstimateFeeFloorPct()),
            0.45m,
            MaxSellDeviationPct);

    public static decimal MinPullbackSellPct(decimal targetSpreadPct)
        => Math.Max(PullbackFloorPct, targetSpreadPct * PullbackFraction);

    public static decimal ApplySellFloor(decimal sellDeviationPct, decimal targetSpreadPct)
    {
        if (targetSpreadPct <= 0) return sellDeviationPct;
        return Math.Min(
            MaxSellDeviationPct,
            Math.Max(Math.Abs(sellDeviationPct), MinSellDeviationPct(targetSpreadPct)));
    }

    public static decimal ApplyPullbackFloor(decimal pullbackSellPct, decimal targetSpreadPct)
    {
        if (targetSpreadPct <= 0) return pullbackSellPct;
        return Math.Max(pullbackSellPct, MinPullbackSellPct(targetSpreadPct));
    }

    /// <summary>
    /// 从预测底稿 ATR 或高低半幅推算 ATR%。
    /// </summary>
    public static decimal? TryResolveAtrPct(ForecastPolicy? forecast, decimal refPrice)
    {
        if (refPrice <= 0) return null;

        if (forecast?.Work?.Atr is { } atr && atr > 0)
            return atr / refPrice * 100m;

        if (forecast is { PredictedHigh: > 0, PredictedLow: > 0 }
            && forecast.PredictedHigh > forecast.PredictedLow)
        {
            var half = (forecast.PredictedHigh - forecast.PredictedLow) / 2m;
            if (half > 0)
                return half / refPrice * 100m;
        }

        return null;
    }

    /// <summary>
    /// BoughtLow 平仓：相对 LastBuy 的利润%须达到目标捕获（且 ≥ 费地板）。
    /// LastBuy 缺失时退化为「仅看偏离阈值」。
    /// </summary>
    public static bool MeetsBoughtLowCapture(
        decimal lastBuyPrice,
        decimal sellPrice,
        decimal targetSpreadPct)
    {
        if (targetSpreadPct <= 0 || lastBuyPrice <= 0 || sellPrice <= 0)
            return true;

        var pnlPct = (sellPrice - lastBuyPrice) / lastBuyPrice * 100m;
        var need = Math.Max(targetSpreadPct * CaptureFraction, EstimateFeeFloorPct());
        return pnlPct + 0.02m >= need;
    }

    /// <summary>粗估 2.5×往返费折合%（与评估器 ~11bps 口径一致）。</summary>
    public static decimal EstimateFeeFloorPct(decimal feeBpsRoundTrip = 11m)
        => feeBpsRoundTrip * FeeMultipleFloor / 100m; // 11bps × 2.5 = 27.5bps ≈ 0.275%
}
