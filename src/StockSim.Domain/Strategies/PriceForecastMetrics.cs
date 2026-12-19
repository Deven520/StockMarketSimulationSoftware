using StockSim.Domain.Enums;
using StockSim.Domain.MarketData;
using StockSim.Domain.Trading;

namespace StockSim.Domain.Strategies;

/// <summary>高低价预测的目标日、偏差、准确率、ATR 基线与校准。</summary>
public static class PriceForecastMetrics
{
    /// <summary>相对偏差容差（%）：平均绝对偏差≤此值时综合准确率为 100。</summary>
    public const decimal DefaultTolerancePct = 5.0m;

    /// <summary>连续竞价开盘时刻；此前视为开市前。</summary>
    public static readonly TimeSpan MarketOpenTime = new(9, 30, 0);

    /// <summary>连续竞价收盘时刻；当日日K未齐前不对账。</summary>
    public static readonly TimeSpan MarketCloseTime = new(15, 0, 0);

    /// <summary>对账回看自然日上限（含已 Evaluated 的纠错重算）。</summary>
    public const int EvaluationLookbackDays = 28;

    /// <summary>ATR 基线默认周期。</summary>
    public const int DefaultAtrPeriod = 14;

    /// <summary>ATR 倍数：预测高/低 = 参考价 ± ATR×倍数（基线不对称另见 TryBuildAtrBaseline）。</summary>
    public const decimal DefaultAtrMultiplier = 1.0m;

    /// <summary>可达上沿：相对参考价最多 +ATR×此倍数（再与涨跌停取更严）。默认档（已相对旧 1.35 放宽）。</summary>
    public const decimal ReachableHighAtrMultiple = 1.8m;

    /// <summary>可达下沿：相对参考价最多 −ATR×此倍数。</summary>
    public const decimal ReachableLowAtrMultiple = 1.55m;

    /// <summary>提示词 capHigh 默认：ref+ATR×此倍数（再与涨跌停取更严）。</summary>
    public const decimal ConstraintCapHighAtrMultiple = 1.6m;

    /// <summary>深度预测可达上沿倍数。</summary>
    public const decimal DeepReachableHighAtrMultiple = 3.0m;

    /// <summary>深度预测可达下沿倍数。</summary>
    public const decimal DeepReachableLowAtrMultiple = 2.4m;

    /// <summary>深度预测提示词 capHigh：ref+ATR×此倍数。</summary>
    public const decimal DeepConstraintCapHighAtrMultiple = 2.5m;

    /// <summary>默认条件检索次数上限。</summary>
    public const int DefaultSearchBudget = 1;

    /// <summary>深度预测检索软上限。</summary>
    public const int DeepSearchBudget = 6;

    /// <summary>做 T 软边界：卖出须进入预测区间上沿比例，买入须进入下沿比例。</summary>
    public const decimal ForecastSoftBandRatio = 0.35m;

    /// <summary>近史综合准确率低于此值时，夜更对策略做降权（更保守）。</summary>
    public const decimal LowAccuracyDeweightThreshold = 40m;

    /// <summary>对账偏差绝对值超过此值视为异常样本，不计入准确率。</summary>
    public const decimal OutlierAbsDeviationPct = 30m;

    /// <summary>完整偏差校准最少有效样本数。</summary>
    public const int MinCalibrationSamples = 4;

    /// <summary>仅纠高估上沿的最少样本。</summary>
    public const int SoftHighTightenMinSamples = 3;

    /// <summary>单次校准允许的最大均值偏差幅度（%）。</summary>
    public const decimal MaxCalibrationAdjustPct = 6m;

    /// <summary>预测区间相对 ATR 的最小/最大带宽倍数（默认档，已相对旧 0.55/1.55 放宽）。</summary>
    public const decimal MinAtrBandMultiple = 0.50m;
    public const decimal MaxAtrBandMultiple = 2.20m;

    /// <summary>深度预测带宽倍数。</summary>
    public const decimal DeepMinAtrBandMultiple = 0.45m;
    public const decimal DeepMaxAtrBandMultiple = 3.50m;

    /// <summary>预测视野：开盘前次日 vs 盘中当日（校准须分桶）。</summary>
    public enum ForecastHorizon
    {
        NextDay = 0,
        SameDay = 1,
        Other = 2
    }

    /// <summary>默认相对昨收的涨跌幅硬钳制（%）；创业板/科创可更高。</summary>
    public const decimal DefaultLimitCapPct = 12m;

    /// <summary>
    /// 是否允许用目标日日K落库对账：不可对未来日；当日须已收盘（≥15:00）。
    /// </summary>
    public static bool CanFinalizeForecast(DateTime forecastForDate, DateTime localNow)
    {
        var target = forecastForDate.Date;
        var today = localNow.Date;
        if (target > today) return false;
        if (target == today && localNow.TimeOfDay < MarketCloseTime) return false;
        return true;
    }

    /// <summary>仅从日K取目标日高低；不使用 Board（昨收盘高低会污染未开盘的「今日」）。</summary>
    public static (decimal High, decimal Low)? ResolveActualHighLowFromDailyBars(
        IEnumerable<DailyBar>? dailyBars,
        DateTime forecastForDate)
    {
        if (dailyBars is null) return null;
        var bar = dailyBars.FirstOrDefault(d => d.Date.Date == forecastForDate.Date);
        if (bar is null || bar.High <= 0 || bar.Low <= 0) return null;
        return (bar.High, bar.Low);
    }

    public static DateTime NextTradingDay(DateTime from)
    {
        var d = from.Date.AddDays(1);
        while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            d = d.AddDays(1);
        return d;
    }

    /// <summary>
    /// 交易日且本地时间 &lt; 15:00 → 预测/展示当日高低；
    /// 否则（已收盘后/非交易日）→ 预测下一交易日高低。
    /// </summary>
    public static DateTime ResolveForecastTargetDate(DateTime localNow)
    {
        if (AShareMarketSession.IsTradingDay(localNow) && localNow.TimeOfDay < MarketCloseTime)
            return localNow.Date;
        return NextTradingDay(localNow.Date);
    }

    /// <summary>当日收盘前（含盘中）仍以当日为预测目标日。</summary>
    public static bool IsSameDayForecastWindow(DateTime localNow)
        => AShareMarketSession.IsTradingDay(localNow) && localNow.TimeOfDay < MarketCloseTime;

    /// <summary>
    /// 池列表「预测高低涨跌幅%」的展示基准价。
    /// 开市：用昨收 PreClose（相对今日开盘基准）。
    /// 盘前/休市：东财常把 Last 留在上一交易日收盘，而 PreClose 仍是再前一日；
    /// 此时若用 PreClose 会把涨跌幅算成相对 T-2，看起来「不准」。休市优先用 Last。
    /// </summary>
    public static decimal? ResolveForecastDisplayRefClose(
        decimal? last,
        decimal? preClose,
        bool marketOpen)
    {
        if (marketOpen)
        {
            if (preClose is > 0) return preClose;
            if (last is > 0) return last;
            return null;
        }

        if (last is > 0) return last;
        if (preClose is > 0) return preClose;
        return null;
    }

    /// <summary>预测价相对基准的涨跌幅%。</summary>
    public static decimal? ForecastPriceChgPct(decimal predictedPrice, decimal? refClose)
    {
        if (predictedPrice <= 0 || refClose is not > 0) return null;
        return Math.Round((predictedPrice - refClose.Value) / refClose.Value * 100m, 2);
    }

    /// <summary>兼容旧名：等同 <see cref="IsSameDayForecastWindow"/>。</summary>
    public static bool IsPreOpenForecast(DateTime localNow) => IsSameDayForecastWindow(localNow);

    public static decimal DeviationPct(decimal predicted, decimal actual)
    {
        if (actual == 0) return 0;
        return Math.Round((predicted - actual) / actual * 100m, 4);
    }

    /// <summary>绝对误差（元）：|预测−实际|。</summary>
    public static decimal AbsoluteError(decimal predicted, decimal actual)
        => Math.Round(Math.Abs(predicted - actual), 4);

    /// <summary>相对误差%：高/低绝对偏差%的平均。</summary>
    public static decimal MeanAbsDeviationPct(decimal highDeviationPct, decimal lowDeviationPct)
        => Math.Round((Math.Abs(highDeviationPct) + Math.Abs(lowDeviationPct)) / 2m, 4);

    public static decimal AccuracyPct(decimal deviationPct, decimal tolerancePct = DefaultTolerancePct)
    {
        if (tolerancePct <= 0) return 0;
        var score = 100m * (1m - Math.Abs(deviationPct) / tolerancePct);
        return Math.Clamp(Math.Round(score, 2), 0m, 100m);
    }

    /// <summary>由平均绝对偏差%打综合分（0–100）。</summary>
    public static decimal CombinedAccuracyFromMeanAbs(
        decimal meanAbsDeviationPct,
        decimal tolerancePct = DefaultTolerancePct)
    {
        if (tolerancePct <= 0) return 0;
        var score = 100m * (1m - meanAbsDeviationPct / tolerancePct);
        return Math.Clamp(Math.Round(score, 2), 0m, 100m);
    }

    /// <summary>综合得分等级：优秀 / 良好 / 一般 / 较差。</summary>
    public static string AccuracyGrade(decimal? combinedAccuracyPct) => combinedAccuracyPct switch
    {
        null => "-",
        >= 80m => "优秀",
        >= 60m => "良好",
        >= 40m => "一般",
        _ => "较差"
    };

    /// <summary>
    /// 用已存偏差重算综合分（兼容旧容差落库数据的展示层刷新）。
    /// </summary>
    public static decimal? RescoreCombinedAccuracy(
        decimal? highDeviationPct,
        decimal? lowDeviationPct,
        decimal tolerancePct = DefaultTolerancePct)
    {
        if (highDeviationPct is null || lowDeviationPct is null) return null;
        var meanAbs = MeanAbsDeviationPct(highDeviationPct.Value, lowDeviationPct.Value);
        return CombinedAccuracyFromMeanAbs(meanAbs, tolerancePct);
    }

    public static (
        decimal HighDeviationPct,
        decimal LowDeviationPct,
        decimal HighAccuracyPct,
        decimal LowAccuracyPct,
        decimal CombinedAccuracyPct,
        bool RangeHit,
        decimal MeanAbsDeviationPct) Evaluate(
        decimal predictedHigh,
        decimal predictedLow,
        decimal actualHigh,
        decimal actualLow,
        decimal tolerancePct = DefaultTolerancePct)
    {
        var highDev = DeviationPct(predictedHigh, actualHigh);
        var lowDev = DeviationPct(predictedLow, actualLow);
        var highAcc = AccuracyPct(highDev, tolerancePct);
        var lowAcc = AccuracyPct(lowDev, tolerancePct);
        var meanAbs = MeanAbsDeviationPct(highDev, lowDev);
        var combined = CombinedAccuracyFromMeanAbs(meanAbs, tolerancePct);
        var lo = Math.Min(predictedLow, predictedHigh);
        var hi = Math.Max(predictedLow, predictedHigh);
        var rangeHit = actualLow >= lo && actualHigh <= hi;
        return (highDev, lowDev, highAcc, lowAcc, combined, rangeHit, meanAbs);
    }

    /// <summary>占位与 ATR 对照不计入准确率榜（ATR 仅作基线对照）。</summary>
    public static bool ShouldCountTowardAccuracy(ForecastSource source)
        => source is not ForecastSource.Placeholder and not ForecastSource.AtrBaseline;

    /// <summary>高/低偏差绝对值过大 → 异常样本。</summary>
    public static bool IsOutlierEvaluation(decimal highDeviationPct, decimal lowDeviationPct)
        => Math.Abs(highDeviationPct) >= OutlierAbsDeviationPct
           || Math.Abs(lowDeviationPct) >= OutlierAbsDeviationPct;

    /// <summary>由近史 AI 综合分决定与 ATR 融合时的 AI 权重（历史显示无样本时不宜过信 AI）。</summary>
    public static decimal ResolveAiBlendWeight(decimal? avgCombinedAccuracyPct)
    {
        if (avgCombinedAccuracyPct is null) return 0.55m;
        if (avgCombinedAccuracyPct.Value < LowAccuracyDeweightThreshold) return 0.28m;
        if (avgCombinedAccuracyPct.Value < 55m) return 0.42m;
        if (avgCombinedAccuracyPct.Value < 70m) return 0.58m;
        return 0.72m;
    }

    /// <summary>运营落盘用：默认小幅抬高 AI 权重；深度预测再抬一档。</summary>
    public static decimal ResolveOperationalAiBlendWeight(decimal? avgCombinedAccuracyPct, bool deepForecast)
    {
        var w = ResolveAiBlendWeight(avgCombinedAccuracyPct);
        return deepForecast
            ? Math.Clamp(w + 0.28m, 0.15m, 0.92m)
            : Math.Clamp(w + 0.12m, 0.15m, 0.85m);
    }

    /// <summary>
    /// 检索预算：默认条件触发且最多 1 次；深度预测开启时软上限 DeepSearchBudget。
    /// </summary>
    public static (bool Enabled, int MaxSearches, string Reason) ResolveForecastSearchPlan(
        bool deepForecast,
        bool newsCatalystSuspected,
        bool hasStockNews,
        bool hasHotNews,
        decimal? avgAiCombinedAccuracyPct,
        int biasSampleCount)
    {
        if (deepForecast)
            return (true, DeepSearchBudget, $"深度预测：允许多轮检索(≤{DeepSearchBudget})");

        if (newsCatalystSuspected)
            return (false, 0, "已有硬催化信号，默认跳过检索");

        var thinNews = !hasStockNews && !hasHotNews;
        var weakHistory = biasSampleCount < SoftHighTightenMinSamples
                          || avgAiCombinedAccuracyPct is null
                          || avgAiCombinedAccuracyPct.Value < 55m;

        if (thinNews)
            return (true, DefaultSearchBudget, $"新闻不足，条件检索×{DefaultSearchBudget}");
        if (weakHistory)
            return (true, DefaultSearchBudget, $"近史偏弱/样本不足，条件检索×{DefaultSearchBudget}");

        // 多因子预测：即使新闻尚可，也允许 1 次检索补板块/大盘短讯
        return (true, DefaultSearchBudget, $"多因子预测：补充检索板块/大盘短讯×{DefaultSearchBudget}");
    }

    public static decimal ResolveCapHighAtrMultiple(bool deepForecast)
        => deepForecast ? DeepConstraintCapHighAtrMultiple : ConstraintCapHighAtrMultiple;

    public static decimal ResolveReachableHighAtrMultiple(bool deepForecast)
        => deepForecast ? DeepReachableHighAtrMultiple : ReachableHighAtrMultiple;

    public static decimal ResolveReachableLowAtrMultiple(bool deepForecast)
        => deepForecast ? DeepReachableLowAtrMultiple : ReachableLowAtrMultiple;

    public static decimal ResolveMinAtrBandMultiple(bool deepForecast)
        => deepForecast ? DeepMinAtrBandMultiple : MinAtrBandMultiple;

    public static decimal ResolveMaxAtrBandMultiple(bool deepForecast)
        => deepForecast ? DeepMaxAtrBandMultiple : MaxAtrBandMultiple;

    /// <summary>
    /// 按 PredictedAt 相对目标日开盘划分视野。
    /// 目标日前 → NextDay；目标日 15:00 前 → SameDay；其余 Other。
    /// </summary>
    public static ForecastHorizon ClassifyForecastHorizon(DateTime predictedAt, DateTime forecastForDate)
    {
        var forDate = forecastForDate.Date;
        var at = predictedAt;
        if (at.Date < forDate) return ForecastHorizon.NextDay;
        if (at.Date == forDate && at.TimeOfDay < MarketCloseTime) return ForecastHorizon.SameDay;
        // 收盘后预测「当日」实际已无交易意义，归 Other，避免污染次日校准
        if (at.Date == forDate) return ForecastHorizon.Other;
        return ForecastHorizon.Other;
    }

    public static ForecastSource ParseSource(string? source, bool? countsTowardAccuracy = null)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            if (countsTowardAccuracy == false) return ForecastSource.Placeholder;
            return ForecastSource.Ai;
        }

        return source.Trim().ToLowerInvariant() switch
        {
            "atr" or "atr_baseline" or "baseline" => ForecastSource.AtrBaseline,
            "placeholder" or "fallback" or "stub" => ForecastSource.Placeholder,
            "calibrated" or "calibrated_ai" => ForecastSource.CalibratedAi,
            _ => ForecastSource.Ai
        };
    }

    public static string ToSourceKey(ForecastSource source) => source switch
    {
        ForecastSource.AtrBaseline => "atr_baseline",
        ForecastSource.Placeholder => "placeholder",
        ForecastSource.CalibratedAi => "calibrated_ai",
        _ => "ai"
    };

    /// <summary>是否像占位预测（禁止污染准确率）。ATR 基线不算占位。</summary>
    public static bool IsPlaceholderForecast(ForecastPolicy? forecast)
    {
        if (forecast is null) return false;
        var src = ParseSource(forecast.Source, forecast.CountsTowardAccuracy);
        if (src == ForecastSource.AtrBaseline) return false;
        if (src == ForecastSource.Placeholder) return true;
        if (forecast.CountsTowardAccuracy == false) return true;
        var rationale = forecast.Rationale ?? string.Empty;
        return rationale.Contains("占位", StringComparison.Ordinal)
               || rationale.Contains("placeholder", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>提示词用：预计算高低价数字硬顶（元）。</summary>
    public sealed record ForecastConstraints(
        [property: System.Text.Json.Serialization.JsonPropertyName("refClose")] decimal RefClose,
        [property: System.Text.Json.Serialization.JsonPropertyName("atr")] decimal? Atr14,
        [property: System.Text.Json.Serialization.JsonPropertyName("capHigh")] decimal CapHigh,
        [property: System.Text.Json.Serialization.JsonPropertyName("floorLow")] decimal FloorLow,
        [property: System.Text.Json.Serialization.JsonPropertyName("minWidth")] decimal MinWidth,
        [property: System.Text.Json.Serialization.JsonPropertyName("maxWidth")] decimal MaxWidth,
        [property: System.Text.Json.Serialization.JsonPropertyName("limitCapPct")] decimal LimitCapPct,
        [property: System.Text.Json.Serialization.JsonPropertyName("degraded")] bool Degraded,
        [property: System.Text.Json.Serialization.JsonPropertyName("note")] string? Note);

    /// <summary>
    /// 由日K/报价预计算 AI 高低价软硬顶。
    /// 默认：capHigh=min(涨停近似, ref+ATR×1.6)；深度：×2.5。仍不超过涨跌停近似。
    /// </summary>
    public static ForecastConstraints? BuildForecastConstraints(
        IEnumerable<DailyBar>? dailyBars,
        DateTime forecastTargetDate,
        decimal limitCapPct,
        decimal? boardPreClose = null,
        decimal? boardLast = null,
        int atrPeriod = DefaultAtrPeriod,
        bool deepForecast = false)
    {
        var capPct = limitCapPct > 0 ? limitCapPct : DefaultLimitCapPct;
        var bars = dailyBars?
            .Where(b => b.Close > 0)
            .OrderBy(b => b.Date)
            .ToList() ?? [];
        var hist = bars.Where(b => b.Date.Date < forecastTargetDate.Date).ToList();
        if (hist.Count < 2) hist = bars;

        decimal refClose = 0;
        decimal? atr = null;
        var degraded = false;
        string? note = null;

        if (hist.Count >= 2)
        {
            refClose = hist[^1].Close;
            atr = ComputeAverageTrueRange(hist, atrPeriod);
        }

        if (refClose <= 0)
        {
            degraded = true;
            refClose = boardPreClose is > 0
                ? boardPreClose.Value
                : boardLast is > 0 ? boardLast.Value : 0;
            note = "无足够日K，弱约束（仅昨收/现价）";
        }

        if (refClose <= 0) return null;

        var limitHigh = Math.Round(refClose * (1m + capPct / 100m), 2);
        var limitLow = Math.Round(Math.Max(0.01m, refClose * (1m - capPct / 100m)), 2);
        var capHighMult = ResolveCapHighAtrMultiple(deepForecast);
        var reachLowMult = ResolveReachableLowAtrMultiple(deepForecast);
        var minBand = ResolveMinAtrBandMultiple(deepForecast);
        var maxBand = ResolveMaxAtrBandMultiple(deepForecast);

        decimal capHigh;
        decimal floorLow;
        decimal minWidth;
        decimal maxWidth;

        if (atr is > 0)
        {
            capHigh = Math.Round(Math.Min(limitHigh, refClose + atr.Value * capHighMult), 2);
            floorLow = Math.Round(Math.Max(limitLow, refClose - atr.Value * reachLowMult), 2);
            minWidth = Math.Round(atr.Value * minBand, 2);
            maxWidth = Math.Round(atr.Value * maxBand, 2);
            note = deepForecast
                ? $"深度带宽 ATR×[{minBand:0.##},{maxBand:0.##}] capHigh×{capHighMult:0.##}"
                : $"默认带宽 ATR×[{minBand:0.##},{maxBand:0.##}] capHigh×{capHighMult:0.##}";
        }
        else
        {
            degraded = true;
            note ??= "无 ATR，仅用涨跌停近似带";
            // 弱约束：默认约半个涨跌停；深度约 0.75 个涨跌停
            var halfFactor = deepForecast ? 0.75m : 0.5m;
            var half = Math.Round(refClose * (capPct / 100m) * halfFactor, 2);
            capHigh = Math.Round(Math.Min(limitHigh, refClose + half), 2);
            floorLow = Math.Round(Math.Max(limitLow, refClose - half), 2);
            minWidth = Math.Round(Math.Max(0.01m, refClose * 0.008m), 2);
            maxWidth = Math.Round(Math.Max(minWidth, refClose * (capPct / 100m)), 2);
        }

        if (capHigh < refClose) capHigh = refClose;
        if (floorLow > refClose) floorLow = refClose;
        if (capHigh < floorLow) (capHigh, floorLow) = (floorLow, capHigh);

        return new ForecastConstraints(
            Math.Round(refClose, 4),
            atr is > 0 ? Math.Round(atr.Value, 4) : null,
            capHigh,
            floorLow,
            minWidth,
            maxWidth,
            capPct,
            degraded,
            note);
    }

    /// <summary>
    /// 近 N 日 ATR 高低带：参考价 ± ATR×倍数。
    /// 参考价优先昨收/最近收盘。
    /// </summary>
    public static ForecastPolicy? TryBuildAtrBaseline(
        IEnumerable<DailyBar>? dailyBars,
        DateTime forecastTargetDate,
        int period = DefaultAtrPeriod,
        decimal multiplier = DefaultAtrMultiplier)
    {
        if (dailyBars is null) return null;
        var bars = dailyBars
            .Where(b => b.Date.Date < forecastTargetDate.Date || b.Close > 0)
            .OrderBy(b => b.Date)
            .ToList();
        if (bars.Count < 2) return null;

        // 用目标日前已收盘的日K（不含未来）
        var hist = bars.Where(b => b.Date.Date < forecastTargetDate.Date).ToList();
        if (hist.Count < 2) hist = bars;

        var atr = ComputeAverageTrueRange(hist, period);
        if (atr is null or <= 0) return null;

        var refPrice = hist[^1].Close;
        if (refPrice <= 0) return null;

        // 不对称：上沿略宽于下沿（历史常见高估上沿/低估下沿，基线先别对称放大误差）
        var highBand = Math.Round(atr.Value * multiplier * 1.05m, 4);
        var lowBand = Math.Round(atr.Value * multiplier * 0.95m, 4);
        // 隔夜跳空：昨高低相对收盘的外延，温和并入
        var last = hist[^1];
        if (last.High > refPrice)
            highBand = Math.Max(highBand, Math.Round((last.High - refPrice) * 0.35m, 4));
        if (last.Low < refPrice && last.Low > 0)
            lowBand = Math.Max(lowBand, Math.Round((refPrice - last.Low) * 0.35m, 4));

        var high = Math.Round(refPrice + highBand, 2);
        var low = Math.Round(Math.Max(0.01m, refPrice - lowBand), 2);

        return new ForecastPolicy
        {
            ForDate = forecastTargetDate.Date.ToString("yyyy-MM-dd"),
            PredictedHigh = high,
            PredictedLow = low,
            AsOf = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Rationale =
                $"ATR{period}不对称基线：参考收盘 {refPrice:F2}，ATR={atr:F4}，上+{highBand:F3}/下−{lowBand:F3}",
            Source = ToSourceKey(ForecastSource.AtrBaseline),
            CountsTowardAccuracy = false
        };
    }

    /// <summary>
    /// 安全钳制：相对参考价涨跌停近似上沿/下沿；可选 ATR 可达包络。
    /// 默认不强制 ATR 带宽（避免 mid±对称扩宽把方向性抹平）；
    /// enforceAtrBandWidth=true 时保留旧的最小/最大带宽收束（仅回归/对照）。
    /// </summary>
    public static ForecastPolicy ClampForecastToTradingBand(
        ForecastPolicy forecast,
        decimal referencePrice,
        decimal? atr,
        decimal limitCapPct = DefaultLimitCapPct,
        bool deepForecast = false,
        bool enforceAtrBandWidth = false)
    {
        if (forecast.PredictedHigh <= 0 || forecast.PredictedLow <= 0 || referencePrice <= 0)
            return forecast;

        var high = Math.Max(forecast.PredictedHigh, forecast.PredictedLow);
        var low = Math.Min(forecast.PredictedHigh, forecast.PredictedLow);
        var capPct = limitCapPct > 0 ? limitCapPct : DefaultLimitCapPct;
        var maxHigh = Math.Round(referencePrice * (1m + capPct / 100m), 2);
        var minLow = Math.Round(Math.Max(0.01m, referencePrice * (1m - capPct / 100m)), 2);
        var reachHighMult = ResolveReachableHighAtrMultiple(deepForecast);
        var reachLowMult = ResolveReachableLowAtrMultiple(deepForecast);
        var minBand = ResolveMinAtrBandMultiple(deepForecast);
        var maxBand = ResolveMaxAtrBandMultiple(deepForecast);

        high = Math.Min(high, maxHigh);
        low = Math.Max(low, minLow);
        if (high < low) (high, low) = (low, high);

        // ATR 可达包络：软裁离谱上/下沿，但不对称扩宽
        if (atr is > 0)
        {
            var reachHigh = Math.Round(referencePrice + atr.Value * reachHighMult, 2);
            var reachLow = Math.Round(Math.Max(0.01m, referencePrice - atr.Value * reachLowMult), 2);
            high = Math.Min(high, Math.Min(maxHigh, reachHigh));
            low = Math.Max(low, Math.Max(minLow, reachLow));
            if (high < low) (high, low) = (low, high);

            if (enforceAtrBandWidth)
            {
                var width = high - low;
                var minW = Math.Round(atr.Value * minBand, 2);
                var maxW = Math.Round(atr.Value * maxBand, 2);
                if (width < minW)
                {
                    var mid = (high + low) / 2m;
                    high = Math.Round(Math.Min(maxHigh, Math.Min(reachHigh, mid + minW / 2m)), 2);
                    low = Math.Round(Math.Max(minLow, Math.Max(reachLow, mid - minW / 2m)), 2);
                }
                else if (width > maxW)
                {
                    var overflow = width - maxW;
                    high = Math.Round(Math.Max(low + minW, high - overflow * 0.65m), 2);
                    low = Math.Round(Math.Min(high - minW, low + overflow * 0.35m), 2);
                    high = Math.Min(high, Math.Min(maxHigh, reachHigh));
                    low = Math.Max(low, Math.Max(minLow, reachLow));
                }
            }
        }

        if (high <= low)
        {
            high = maxHigh;
            low = minLow;
        }

        forecast.PredictedHigh = high;
        forecast.PredictedLow = low;
        forecast.Rationale = (forecast.Rationale ?? string.Empty)
            + $" | 安全钳制 ref={referencePrice:F2} cap±{capPct:0.#}%"
            + (atr is > 0 ? $" atrReach{(deepForecast ? "Deep" : "")}" : "")
            + (enforceAtrBandWidth ? " atrWidth" : "");
        forecast.CapHighByLimitPct = capPct;
        return forecast;
    }

    /// <summary>近史振幅与高低位置（供 Round1 多因子预测）。</summary>
    public sealed record AmplitudeStats(
        [property: System.Text.Json.Serialization.JsonPropertyName("avgRangePct5")] decimal? AvgRangePct5,
        [property: System.Text.Json.Serialization.JsonPropertyName("avgRangePct10")] decimal? AvgRangePct10,
        [property: System.Text.Json.Serialization.JsonPropertyName("avgRangePct20")] decimal? AvgRangePct20,
        [property: System.Text.Json.Serialization.JsonPropertyName("spanPct20")] decimal? SpanPct20,
        [property: System.Text.Json.Serialization.JsonPropertyName("high20")] decimal? High20,
        [property: System.Text.Json.Serialization.JsonPropertyName("low20")] decimal? Low20,
        [property: System.Text.Json.Serialization.JsonPropertyName("distToHigh20Pct")] decimal? DistToHigh20Pct,
        [property: System.Text.Json.Serialization.JsonPropertyName("distToLow20Pct")] decimal? DistToLow20Pct,
        [property: System.Text.Json.Serialization.JsonPropertyName("lastClose")] decimal? LastClose,
        [property: System.Text.Json.Serialization.JsonPropertyName("atrPct14")] decimal? AtrPct14,
        [property: System.Text.Json.Serialization.JsonPropertyName("note")] string? Note);

    /// <summary>由日K计算近 5/10/20 日均振幅%、20 日高低与相对位置。</summary>
    public static AmplitudeStats? BuildAmplitudeStats(
        IEnumerable<DailyBar>? dailyBars,
        DateTime asOfDate,
        int atrPeriod = DefaultAtrPeriod)
    {
        var hist = dailyBars?
            .Where(b => b.Date.Date < asOfDate.Date && b.Close > 0 && b.High > 0 && b.Low > 0)
            .OrderBy(b => b.Date)
            .ToList() ?? [];
        if (hist.Count < 3) return null;

        static decimal? AvgRangePct(IReadOnlyList<DailyBar> bars, int n)
        {
            if (bars.Count == 0) return null;
            var take = bars.TakeLast(Math.Min(n, bars.Count)).ToList();
            if (take.Count == 0) return null;
            var sum = 0m;
            var c = 0;
            foreach (var b in take)
            {
                if (b.Close <= 0) continue;
                sum += (b.High - b.Low) / b.Close * 100m;
                c++;
            }
            return c == 0 ? null : Math.Round(sum / c, 2);
        }

        var last = hist[^1];
        var win20 = hist.TakeLast(Math.Min(20, hist.Count)).ToList();
        var high20 = win20.Max(b => b.High);
        var low20 = win20.Min(b => b.Low);
        var spanPct = last.Close > 0
            ? Math.Round((high20 - low20) / last.Close * 100m, 2)
            : (decimal?)null;
        var distHigh = last.Close > 0 && high20 > 0
            ? Math.Round((high20 - last.Close) / last.Close * 100m, 2)
            : (decimal?)null;
        var distLow = last.Close > 0 && low20 > 0
            ? Math.Round((last.Close - low20) / last.Close * 100m, 2)
            : (decimal?)null;
        var atr = ComputeAverageTrueRange(hist, atrPeriod);
        var atrPct = atr is > 0 && last.Close > 0
            ? Math.Round(atr.Value / last.Close * 100m, 2)
            : (decimal?)null;

        return new AmplitudeStats(
            AvgRangePct(hist, 5),
            AvgRangePct(hist, 10),
            AvgRangePct(hist, 20),
            spanPct,
            Math.Round(high20, 2),
            Math.Round(low20, 2),
            distHigh,
            distLow,
            Math.Round(last.Close, 2),
            atrPct,
            $"n={hist.Count} barsBefore={asOfDate:yyyy-MM-dd}");
    }

    /// <summary>AI 与 ATR 基线按权重融合（落盘为 calibrated_ai 或 ai）。</summary>
    public static ForecastPolicy BlendAiWithAtr(
        ForecastPolicy ai,
        ForecastPolicy atrBaseline,
        decimal aiWeight)
    {
        var w = Math.Clamp(aiWeight, 0.15m, 0.9m);
        var high = Math.Round(w * ai.PredictedHigh + (1m - w) * atrBaseline.PredictedHigh, 2);
        var low = Math.Round(w * ai.PredictedLow + (1m - w) * atrBaseline.PredictedLow, 2);
        if (high < low) (high, low) = (low, high);

        return new ForecastPolicy
        {
            ForDate = ai.ForDate ?? atrBaseline.ForDate,
            PredictedHigh = high,
            PredictedLow = low,
            AsOf = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Rationale = (ai.Rationale ?? string.Empty)
                        + $" | 融合ATR wAi={w:F2}",
            Source = string.Equals(ai.Source, ToSourceKey(ForecastSource.CalibratedAi), StringComparison.OrdinalIgnoreCase)
                ? ToSourceKey(ForecastSource.CalibratedAi)
                : ToSourceKey(ForecastSource.Ai),
            CountsTowardAccuracy = true,
            SoftBandMode = string.IsNullOrWhiteSpace(ai.SoftBandMode) ? "softPrefer" : ai.SoftBandMode,
            CapHighByLimitPct = ai.CapHighByLimitPct > 0 ? ai.CapHighByLimitPct : DefaultLimitCapPct,
            RecentCombinedAccuracyPct = ai.RecentCombinedAccuracyPct,
            Work = ai.Work
        };
    }

    public static decimal Median(IReadOnlyList<decimal> values)
    {
        if (values.Count == 0) return 0m;
        var sorted = values.OrderBy(x => x).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : Math.Round((sorted[mid - 1] + sorted[mid]) / 2m, 4);
    }

    public static decimal? ComputeAverageTrueRange(IReadOnlyList<DailyBar> barsAscending, int period)
    {
        if (barsAscending.Count < 2 || period < 1) return null;
        var trs = new List<decimal>();
        for (var i = 1; i < barsAscending.Count; i++)
        {
            var cur = barsAscending[i];
            var prevClose = barsAscending[i - 1].Close;
            var tr = Math.Max(
                cur.High - cur.Low,
                Math.Max(Math.Abs(cur.High - prevClose), Math.Abs(cur.Low - prevClose)));
            if (tr > 0) trs.Add(tr);
        }

        if (trs.Count == 0) return null;
        var take = Math.Min(period, trs.Count);
        return trs.Skip(trs.Count - take).Average();
    }

    /// <summary>
    /// 用历史高/低偏差校准：predicted' = predicted / (1 + meanDev%/100)。
    /// strength∈(0,1] 用于 SameDay 样本降权；|偏|&lt;0.5% 的一侧不改，避免过校。
    /// </summary>
    public static ForecastPolicy ApplyBiasCalibration(
        ForecastPolicy forecast,
        decimal meanHighDeviationPct,
        decimal meanLowDeviationPct,
        decimal strength = 1m)
    {
        static decimal Correct(decimal predicted, decimal meanDevPct)
        {
            if (predicted <= 0) return predicted;
            var clamped = Math.Clamp(meanDevPct, -MaxCalibrationAdjustPct, MaxCalibrationAdjustPct);
            var factor = 1m + clamped / 100m;
            if (Math.Abs(factor) < 0.01m) return predicted;
            return Math.Round(predicted / factor, 2);
        }

        var s = Math.Clamp(strength, 0.2m, 1m);
        var rawHigh = meanHighDeviationPct * s;
        var rawLow = meanLowDeviationPct * s;
        // 分侧：噪声带内不动
        var highDev = Math.Abs(rawHigh) >= 0.5m
            ? Math.Clamp(rawHigh, -MaxCalibrationAdjustPct, MaxCalibrationAdjustPct)
            : 0m;
        var lowDev = Math.Abs(rawLow) >= 0.5m
            ? Math.Clamp(rawLow, -MaxCalibrationAdjustPct, MaxCalibrationAdjustPct)
            : 0m;

        var high = highDev == 0m ? forecast.PredictedHigh : Correct(forecast.PredictedHigh, highDev);
        var low = lowDev == 0m ? forecast.PredictedLow : Correct(forecast.PredictedLow, lowDev);
        if (high < low) (high, low) = (low, high);

        return new ForecastPolicy
        {
            ForDate = forecast.ForDate,
            PredictedHigh = high,
            PredictedLow = low,
            AsOf = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            Rationale = (forecast.Rationale ?? string.Empty)
                        + $" | 偏差校准 highDev̄={highDev:F2}% lowDev̄={lowDev:F2}% ×{s:F2} (≤±{MaxCalibrationAdjustPct:0.#}%)",
            Source = ToSourceKey(ForecastSource.CalibratedAi),
            CountsTowardAccuracy = true,
            SoftBandMode = string.IsNullOrWhiteSpace(forecast.SoftBandMode) ? "softPrefer" : forecast.SoftBandMode,
            CapHighByLimitPct = forecast.CapHighByLimitPct > 0 ? forecast.CapHighByLimitPct : DefaultLimitCapPct,
            RecentCombinedAccuracyPct = forecast.RecentCombinedAccuracyPct,
            Work = forecast.Work
        };
    }

    /// <summary>仅压高估上沿（样本不足做全校准、但历史明显虚高时）。</summary>
    public static ForecastPolicy TightenOverestimatedHigh(
        ForecastPolicy forecast,
        decimal meanHighDeviationPct,
        decimal strength = 0.55m)
    {
        if (forecast.PredictedHigh <= 0 || meanHighDeviationPct < 0.8m)
            return forecast;
        return ApplyBiasCalibration(forecast, meanHighDeviationPct, 0m, strength);
    }

    /// <summary>样本充足且偏差非零才建议校准。</summary>
    public static bool ShouldApplyCalibration(int sampleCount, decimal meanHighDev, decimal meanLowDev)
        => sampleCount >= MinCalibrationSamples
           && (Math.Abs(meanHighDev) >= 0.5m || Math.Abs(meanLowDev) >= 0.5m);

    /// <summary>样本较少但上沿系统性虚高 → 轻量压高。</summary>
    public static bool ShouldTightenHighOnly(int sampleCount, decimal meanHighDev)
        => sampleCount >= SoftHighTightenMinSamples
           && sampleCount < MinCalibrationSamples
           && meanHighDev >= 0.8m;

    /// <summary>
    /// 预测中枢是否相对参考价（近史真实价）可信。
    /// 用于拦截「东方财富回退模拟价≈几十元、真股≈一两百」类假数据污染。
    /// </summary>
    public static bool IsForecastPriceLevelPlausible(
        decimal predictedHigh,
        decimal predictedLow,
        decimal referencePrice,
        decimal maxRelDeviation = 0.45m)
    {
        if (referencePrice <= 0 || predictedHigh <= 0 || predictedLow <= 0)
            return true;
        var mid = (Math.Max(predictedHigh, predictedLow) + Math.Min(predictedHigh, predictedLow)) / 2m;
        var lo = referencePrice * (1m - maxRelDeviation);
        var hi = referencePrice * (1m + maxRelDeviation);
        return mid >= lo && mid <= hi;
    }

    /// <summary>softPrefer 未入带时的默认缩仓系数。</summary>
    public const decimal SoftPreferShrinkScale = 0.6m;

    /// <summary>现价相对预测低跌破超过此比例（%）→ 视为预测低失效。</summary>
    public const decimal ForecastLowBreakPct = 3.0m;

    /// <summary>预测低失效日抬高的 softPrefer 缩仓系数（更接近放行）。</summary>
    public const decimal SoftPreferShrinkScaleWhenForecastBroken = 0.85m;

    /// <summary>现价是否已显著跌破预测低（预测失效日）。</summary>
    public static bool IsForecastLowBroken(ForecastPolicy? forecast, decimal lastPrice)
    {
        if (forecast is null || lastPrice <= 0) return false;
        if (forecast.PredictedHigh <= 0 || forecast.PredictedLow <= 0) return false;
        if (IsPlaceholderForecast(forecast)) return false;
        var low = Math.Min(forecast.PredictedHigh, forecast.PredictedLow);
        if (low <= 0) return false;
        var breakPct = (low - lastPrice) / low * 100m;
        return breakPct >= ForecastLowBreakPct;
    }

    /// <summary>
    /// 预测软边界（兼容旧调用）：默认按 forecast.softBandMode。
    /// hard 模式未入带返回 false；softPrefer 未入带仍返回 true（由调用方缩仓）。
    /// </summary>
    public static bool PassesForecastSoftBand(
        ForecastPolicy? forecast,
        decimal lastPrice,
        DateTime now,
        bool forSell,
        decimal bandRatio,
        out string? blockReason)
    {
        var verdict = EvaluateForecastSoftBand(
            forecast, lastPrice, now, forSell, bandRatio, out blockReason);
        return verdict != SoftBandVerdict.Block;
    }

    /// <summary>
    /// 预测软边界：高抛须接近预测上沿，低吸须接近预测下沿。
    /// 支持 softPrefer（默认）与 hard；预测高可按参考价钳制。
    /// </summary>
    public static SoftBandVerdict EvaluateForecastSoftBand(
        ForecastPolicy? forecast,
        decimal lastPrice,
        DateTime now,
        bool forSell,
        decimal bandRatio,
        out string? message,
        decimal? referencePrice = null,
        decimal? avgCombinedAccuracyPct = null)
    {
        message = null;
        if (forecast is null || lastPrice <= 0) return SoftBandVerdict.Pass;
        if (forecast.PredictedHigh <= 0 || forecast.PredictedLow <= 0) return SoftBandVerdict.Pass;
        if (IsPlaceholderForecast(forecast)) return SoftBandVerdict.Pass;

        if (!string.IsNullOrWhiteSpace(forecast.ForDate)
            && DateTime.TryParse(forecast.ForDate, out var forDate)
            && forDate.Date != now.Date)
        {
            return SoftBandVerdict.Pass;
        }

        var mode = string.IsNullOrWhiteSpace(forecast.SoftBandMode)
            ? "softPrefer"
            : forecast.SoftBandMode.Trim();
        var hard = string.Equals(mode, "hard", StringComparison.OrdinalIgnoreCase);

        var high = Math.Max(forecast.PredictedHigh, forecast.PredictedLow);
        var low = Math.Min(forecast.PredictedHigh, forecast.PredictedLow);

        var capPct = forecast.CapHighByLimitPct > 0 ? forecast.CapHighByLimitPct : 12m;
        if (referencePrice is > 0)
        {
            var capped = referencePrice.Value * (1m + capPct / 100m);
            if (capped > low)
                high = Math.Min(high, capped);
        }

        var range = high - low;
        if (range <= 0) return SoftBandVerdict.Pass;

        var ratio = Math.Clamp(bandRatio, 0.05m, 0.5m);
        var acc = avgCombinedAccuracyPct ?? forecast.RecentCombinedAccuracyPct;
        if (acc is < LowAccuracyDeweightThreshold)
            ratio = Math.Min(0.5m, ratio + 0.15m);
        else if (acc is < 55m)
            ratio = Math.Min(0.5m, ratio + 0.08m);

        // 已显著跌破预测低：低吸软边界视为失效放行（避免锚在错误预测低上）
        if (!forSell && IsForecastLowBroken(forecast, lastPrice))
        {
            message = $"预测低已失效(现价{lastPrice:F2}≪预测低{low:F2})，低吸软边界放行";
            return SoftBandVerdict.Pass;
        }

        if (forSell)
        {
            var floor = high - range * ratio;
            if (lastPrice < floor)
            {
                message = $"预测软边界：现价 {lastPrice:F2} 未进入高抛区(≥{floor:F2}，预测高 {high:F2})";
                return hard ? SoftBandVerdict.Block : SoftBandVerdict.PreferShrink;
            }
        }
        else
        {
            var ceil = low + range * ratio;
            if (lastPrice > ceil)
            {
                message = $"预测软边界：现价 {lastPrice:F2} 未进入低吸区(≤{ceil:F2}，预测低 {low:F2})";
                return hard ? SoftBandVerdict.Block : SoftBandVerdict.PreferShrink;
            }
        }

        return SoftBandVerdict.Pass;
    }

    /// <summary>近史准确率过低时，返回更保守的 aggression 缩放系数（&lt;1）。</summary>
    public static decimal ResolveAggressionScale(decimal? avgCombinedAccuracyPct)
    {
        if (avgCombinedAccuracyPct is null) return 1m;
        if (avgCombinedAccuracyPct.Value >= LowAccuracyDeweightThreshold) return 1m;
        // 0 分 → 0.7；40 分 → 1.0
        var t = Math.Clamp(avgCombinedAccuracyPct.Value / LowAccuracyDeweightThreshold, 0m, 1m);
        return Math.Round(0.70m + 0.30m * t, 3);
    }
}
