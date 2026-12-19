using StockSim.Domain.Enums;
using StockSim.Domain.MarketData;
using StockSim.Domain.Strategies;

namespace StockSim.Tests.Domain;

public class PriceForecastMetricsTests
{
    [Fact]
    public void CanFinalizeForecast_Rejects_Today_Before_Close()
    {
        var today = new DateTime(2026, 11, 9, 0, 40, 0);
        Assert.False(PriceForecastMetrics.CanFinalizeForecast(today.Date, today));
        Assert.False(PriceForecastMetrics.CanFinalizeForecast(
            today.Date, new DateTime(2026, 11, 9, 14, 59, 0)));
        Assert.True(PriceForecastMetrics.CanFinalizeForecast(
            today.Date, new DateTime(2026, 11, 9, 15, 0, 0)));
    }

    [Fact]
    public void ResolveForecastDisplayRefClose_Uses_Last_When_Market_Closed()
    {
        // 盘前：Last=上收 14.06，PreClose=再前一日 13.35 → 应用 Last
        Assert.Equal(14.06m, PriceForecastMetrics.ResolveForecastDisplayRefClose(14.06m, 13.35m, marketOpen: false));
        // 开市：用昨收
        Assert.Equal(13.35m, PriceForecastMetrics.ResolveForecastDisplayRefClose(14.06m, 13.35m, marketOpen: true));
    }

    [Fact]
    public void ForecastPriceChgPct_Vs_Last_Not_Stale_PreClose()
    {
        // 东方精工类：预测高 14.51，上收 14.06 → ≈+3.20%；若错用 13.35 会得到虚高 +8.69%
        var vsLast = PriceForecastMetrics.ForecastPriceChgPct(14.51m, 14.06m);
        var vsStale = PriceForecastMetrics.ForecastPriceChgPct(14.51m, 13.35m);
        Assert.Equal(3.20m, vsLast);
        Assert.Equal(8.69m, vsStale);
        Assert.True(vsStale > vsLast);
    }

    [Fact]
    public void CanFinalizeForecast_Allows_Past_Trading_Day()
    {
        var now = new DateTime(2026, 11, 9, 0, 40, 0);
        Assert.True(PriceForecastMetrics.CanFinalizeForecast(new DateTime(2026, 11, 6), now));
        Assert.False(PriceForecastMetrics.CanFinalizeForecast(new DateTime(2026, 11, 10), now));
    }

    [Fact]
    public void ResolveActualHighLow_Uses_Matching_DailyBar_Only()
    {
        var bars = new[]
        {
            new DailyBar
            {
                Date = new DateTime(2026, 11, 6),
                Open = 529m,
                High = 574.55m,
                Low = 528.88m,
                Close = 560m,
                Volume = 1,
                Amount = 1
            }
        };

        var hit = PriceForecastMetrics.ResolveActualHighLowFromDailyBars(bars, new DateTime(2026, 11, 6));
        Assert.NotNull(hit);
        Assert.Equal(574.55m, hit!.Value.High);
        Assert.Equal(528.88m, hit.Value.Low);

        Assert.Null(PriceForecastMetrics.ResolveActualHighLowFromDailyBars(bars, new DateTime(2026, 11, 9)));
        Assert.Null(PriceForecastMetrics.ResolveActualHighLowFromDailyBars(null, new DateTime(2026, 11, 6)));
    }

    [Fact]
    public void Evaluate_Deviation_Matches_Formula()
    {
        // 预测 160 vs 实际 574.55 → 约 -72%
        var (highDev, _, _, _, combined, _, meanAbs) = PriceForecastMetrics.Evaluate(
            160.85m, 155.15m, 574.55m, 528.88m);
        Assert.True(highDev < -70m);
        Assert.True(meanAbs > 5m);
        Assert.Equal(0m, combined);
        Assert.Equal("较差", PriceForecastMetrics.AccuracyGrade(combined));
    }

    [Fact]
    public void Evaluate_Uses_MeanAbs_With_5Pct_Tolerance()
    {
        // 通富例：预测 46.28/40.14 vs 实际 46.98/44.34 → 相对误差约 5.48% → 得分 0
        var (highDev, lowDev, _, _, combined, rangeHit, meanAbs) = PriceForecastMetrics.Evaluate(
            46.28m, 40.14m, 46.98m, 44.34m);
        Assert.Equal(-1.4900m, highDev);
        Assert.Equal(-9.4723m, lowDev);
        Assert.True(meanAbs > 5m && meanAbs < 6m);
        Assert.False(rangeHit);
        Assert.Equal(0m, combined);
        Assert.Equal(0.70m, PriceForecastMetrics.AbsoluteError(46.28m, 46.98m));
        Assert.Equal(4.20m, PriceForecastMetrics.AbsoluteError(40.14m, 44.34m));
    }

    [Fact]
    public void Evaluate_Near_Perfect_Scores_Excellent()
    {
        var (_, _, _, _, combined, rangeHit, meanAbs) = PriceForecastMetrics.Evaluate(
            100.5m, 99.5m, 100m, 100m);
        Assert.True(meanAbs < 1m);
        Assert.True(combined >= 80m);
        Assert.True(rangeHit);
        Assert.Equal("优秀", PriceForecastMetrics.AccuracyGrade(combined));
    }

    [Fact]
    public void ResolveForecastTargetDate_Same_Trading_Day_Until_Close()
    {
        var morning = new DateTime(2026, 11, 9, 9, 34, 0);
        Assert.Equal(new DateTime(2026, 11, 9), PriceForecastMetrics.ResolveForecastTargetDate(morning));
        Assert.True(PriceForecastMetrics.IsSameDayForecastWindow(morning));

        var beforeClose = new DateTime(2026, 11, 9, 14, 59, 0);
        Assert.Equal(new DateTime(2026, 11, 9), PriceForecastMetrics.ResolveForecastTargetDate(beforeClose));

        var afterClose = new DateTime(2026, 11, 9, 15, 0, 0);
        Assert.Equal(new DateTime(2026, 11, 10), PriceForecastMetrics.ResolveForecastTargetDate(afterClose));
        Assert.False(PriceForecastMetrics.IsSameDayForecastWindow(afterClose));
    }

    [Fact]
    public void IsPlaceholderForecast_Detects_Source_And_Rationale()
    {
        Assert.True(PriceForecastMetrics.IsPlaceholderForecast(new ForecastPolicy
        {
            PredictedHigh = 10,
            PredictedLow = 9,
            Source = "placeholder",
            CountsTowardAccuracy = false
        }));
        Assert.True(PriceForecastMetrics.IsPlaceholderForecast(new ForecastPolicy
        {
            PredictedHigh = 10,
            PredictedLow = 9,
            Rationale = "占位：按参考价±1.5%"
        }));
        Assert.False(PriceForecastMetrics.IsPlaceholderForecast(new ForecastPolicy
        {
            PredictedHigh = 10,
            PredictedLow = 9,
            Source = "ai",
            CountsTowardAccuracy = true
        }));
    }

    [Fact]
    public void BuildForecastConstraints_Caps_High_By_Atr_And_Limit()
    {
        var bars = new List<DailyBar>();
        var d = new DateTime(2026, 10, 1);
        var close = 100m;
        for (var i = 0; i < 20; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d.AddDays(i),
                Open = close,
                High = close + 2m,
                Low = close - 2m,
                Close = close + 0.5m,
                Volume = 1000,
                Amount = 100000
            });
            close += 0.5m;
        }

        var target = new DateTime(2026, 10, 25);
        var c = PriceForecastMetrics.BuildForecastConstraints(bars, target, 12m);
        Assert.NotNull(c);
        Assert.False(c!.Degraded);
        Assert.True(c.Atr14 is > 0);
        Assert.True(c.CapHigh <= c.RefClose * 1.12m + 0.01m);
        Assert.True(c.CapHigh <= c.RefClose + c.Atr14!.Value * PriceForecastMetrics.ConstraintCapHighAtrMultiple + 0.01m);
        Assert.True(c.FloorLow >= c.RefClose * 0.88m - 0.01m);
        Assert.True(c.MinWidth > 0 && c.MaxWidth >= c.MinWidth);
        Assert.True(c.CapHigh >= c.FloorLow);
    }

    [Fact]
    public void BuildForecastConstraints_Degrades_Without_Bars_Using_Board()
    {
        var c = PriceForecastMetrics.BuildForecastConstraints(
            null, new DateTime(2026, 11, 10), 12m, boardPreClose: 50m, boardLast: 51m);
        Assert.NotNull(c);
        Assert.True(c!.Degraded);
        Assert.Equal(50m, c.RefClose);
        Assert.True(c.CapHigh > c.FloorLow);
        Assert.Null(c.Atr14);
    }

    [Fact]
    public void TryBuildAtrBaseline_Uses_Recent_Bars()
    {
        var bars = new List<DailyBar>();
        var d = new DateTime(2026, 10, 1);
        var close = 100m;
        for (var i = 0; i < 20; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d.AddDays(i),
                Open = close,
                High = close + 2m,
                Low = close - 2m,
                Close = close + 0.5m,
                Volume = 1000,
                Amount = 100000
            });
            close += 0.5m;
        }

        var target = new DateTime(2026, 10, 25);
        var fc = PriceForecastMetrics.TryBuildAtrBaseline(bars, target);
        Assert.NotNull(fc);
        Assert.True(fc!.PredictedHigh > fc.PredictedLow);
        Assert.Equal("atr_baseline", fc.Source);
        Assert.False(fc.CountsTowardAccuracy);
        Assert.False(PriceForecastMetrics.ShouldCountTowardAccuracy(ForecastSource.AtrBaseline));
        Assert.False(PriceForecastMetrics.IsPlaceholderForecast(fc));
    }

    [Fact]
    public void ApplyBiasCalibration_Corrects_Systematic_Overestimate()
    {
        var raw = new ForecastPolicy
        {
            ForDate = "2026-11-10",
            PredictedHigh = 110m,
            PredictedLow = 100m,
            Source = "ai"
        };
        // 历史系统性偏高 10% → 校准偏差钳制在 ±MaxCalibrationAdjustPct
        var calibrated = PriceForecastMetrics.ApplyBiasCalibration(raw, 10m, 10m);
        Assert.Equal("calibrated_ai", calibrated.Source);
        Assert.True(calibrated.PredictedHigh < 110m);
        Assert.True(calibrated.PredictedLow < 100m);
        // 10% 输入钳到 6%：110/1.06 ≈ 103.77
        Assert.Equal(103.77m, calibrated.PredictedHigh);
        Assert.False(PriceForecastMetrics.ShouldApplyCalibration(3, 2m, 2m));
        Assert.True(PriceForecastMetrics.ShouldApplyCalibration(4, 2m, 2m));
        Assert.True(PriceForecastMetrics.ShouldTightenHighOnly(3, 1.5m));
        var light = PriceForecastMetrics.TightenOverestimatedHigh(raw, 2.5m, 0.55m);
        Assert.True(light.PredictedHigh < raw.PredictedHigh);
    }

    [Fact]
    public void ClampForecastToTradingBand_Caps_Limit_And_Atr_Reach_Without_Symmetric_Width()
    {
        var raw = new ForecastPolicy
        {
            PredictedHigh = 140m,
            PredictedLow = 90m,
            Source = "ai",
            CountsTowardAccuracy = true
        };
        // 默认：涨跌停 + ATR 可达软裁，不再强制 ATR 带宽对称收束
        var clamped = PriceForecastMetrics.ClampForecastToTradingBand(raw, 100m, atr: 5m, limitCapPct: 12m);
        Assert.True(clamped.PredictedHigh <= 112m);
        Assert.True(clamped.PredictedLow >= 88m);
        var reachHigh = 100m + 5m * PriceForecastMetrics.ReachableHighAtrMultiple;
        Assert.True(clamped.PredictedHigh <= reachHigh + 0.01m);

        // 对照：enforceAtrBandWidth 仍可收最大带宽
        var raw2 = new ForecastPolicy
        {
            PredictedHigh = 140m,
            PredictedLow = 90m,
            Source = "ai",
            CountsTowardAccuracy = true
        };
        var tight = PriceForecastMetrics.ClampForecastToTradingBand(
            raw2, 100m, atr: 5m, limitCapPct: 12m, enforceAtrBandWidth: true);
        Assert.True(tight.PredictedHigh - tight.PredictedLow
                    <= 5m * PriceForecastMetrics.MaxAtrBandMultiple + 0.01m);
    }

    [Fact]
    public void ClampForecastToTradingBand_Does_Not_Symmetrically_Expand_Narrow_Band()
    {
        // AI 给出偏多窄区间：上沿明显多于下沿相对中枢
        var raw = new ForecastPolicy
        {
            PredictedHigh = 103.5m,
            PredictedLow = 99.8m,
            Source = "ai",
            CountsTowardAccuracy = true
        };
        var clamped = PriceForecastMetrics.ClampForecastToTradingBand(
            raw, 100m, atr: 5m, limitCapPct: 12m, enforceAtrBandWidth: false);
        Assert.Equal(103.5m, clamped.PredictedHigh);
        Assert.Equal(99.8m, clamped.PredictedLow);
        // 若旧逻辑 mid±对称扩，会把低点压到约 100-(minW/2)
        Assert.True(clamped.PredictedHigh - 100m > 100m - clamped.PredictedLow);
    }

    [Fact]
    public void BlendAiWithAtr_Weights_Toward_Atr_When_Accuracy_Low()
    {
        var ai = new ForecastPolicy
        {
            PredictedHigh = 120m,
            PredictedLow = 110m,
            Source = "ai",
            CountsTowardAccuracy = true
        };
        var atr = new ForecastPolicy
        {
            PredictedHigh = 105m,
            PredictedLow = 95m,
            Source = "atr_baseline",
            CountsTowardAccuracy = false
        };
        var w = PriceForecastMetrics.ResolveAiBlendWeight(20m);
        Assert.Equal(0.28m, w);
        var blended = PriceForecastMetrics.BlendAiWithAtr(ai, atr, w);
        Assert.True(blended.PredictedHigh < 120m);
        Assert.True(blended.PredictedHigh > 105m);
        Assert.True(blended.CountsTowardAccuracy);
    }

    [Fact]
    public void IsOutlierEvaluation_Flags_Large_Deviation()
    {
        Assert.True(PriceForecastMetrics.IsOutlierEvaluation(-35m, 1m));
        Assert.False(PriceForecastMetrics.IsOutlierEvaluation(-10m, 8m));
    }

    [Fact]
    public void PassesForecastSoftBand_Hard_Blocks_Sell_Too_Far_From_High()
    {
        var fc = new ForecastPolicy
        {
            ForDate = "2026-11-09",
            PredictedHigh = 110m,
            PredictedLow = 100m,
            Source = "ai",
            CountsTowardAccuracy = true,
            SoftBandMode = "hard"
        };
        var now = new DateTime(2026, 11, 9, 10, 0, 0);
        Assert.False(PriceForecastMetrics.PassesForecastSoftBand(
            fc, lastPrice: 101m, now, forSell: true, 0.35m, out var reason));
        Assert.Contains("高抛区", reason);
        Assert.True(PriceForecastMetrics.PassesForecastSoftBand(
            fc, lastPrice: 108m, now, forSell: true, 0.35m, out _));
        Assert.True(PriceForecastMetrics.PassesForecastSoftBand(
            fc, lastPrice: 101m, now, forSell: false, 0.35m, out _));
    }

    [Fact]
    public void SoftPrefer_Does_Not_HardBlock_But_PreferShrink()
    {
        var fc = new ForecastPolicy
        {
            ForDate = "2026-11-09",
            PredictedHigh = 110m,
            PredictedLow = 100m,
            Source = "ai",
            SoftBandMode = "softPrefer",
            CapHighByLimitPct = 12m
        };
        var now = new DateTime(2026, 11, 9, 10, 0, 0);
        var v = PriceForecastMetrics.EvaluateForecastSoftBand(
            fc, 101m, now, forSell: true, 0.35m, out var msg, referencePrice: 100m);
        Assert.Equal(SoftBandVerdict.PreferShrink, v);
        Assert.Contains("高抛区", msg);

        // 钳制后预测高上限 112，区间仍可用
        var capped = PriceForecastMetrics.EvaluateForecastSoftBand(
            fc, 109m, now, forSell: true, 0.35m, out _, referencePrice: 100m);
        Assert.Equal(SoftBandVerdict.Pass, capped);
    }

    [Fact]
    public void ResolveAggressionScale_Deweights_When_Accuracy_Low()
    {
        Assert.Equal(1m, PriceForecastMetrics.ResolveAggressionScale(80m));
        Assert.True(PriceForecastMetrics.ResolveAggressionScale(0m) < 1m);
        Assert.Equal(1m, PriceForecastMetrics.ResolveAggressionScale(null));
    }

    [Fact]
    public void IsForecastPriceLevelPlausible_Rejects_Simulated_Scale_Jump()
    {
        // 新易盛真价~180，模拟回退~40
        Assert.False(PriceForecastMetrics.IsForecastPriceLevelPlausible(40.76m, 38.96m, 190m));
        Assert.True(PriceForecastMetrics.IsForecastPriceLevelPlausible(197m, 168m, 190m));
        Assert.True(PriceForecastMetrics.IsForecastPriceLevelPlausible(40m, 38m, 0m)); // 无参考不拦
    }

    [Fact]
    public void ClassifyForecastHorizon_Splits_SameDay_And_NextDay()
    {
        var forDate = new DateTime(2026, 11, 24);
        Assert.Equal(
            PriceForecastMetrics.ForecastHorizon.NextDay,
            PriceForecastMetrics.ClassifyForecastHorizon(new DateTime(2026, 11, 23, 22, 0, 0), forDate));
        Assert.Equal(
            PriceForecastMetrics.ForecastHorizon.SameDay,
            PriceForecastMetrics.ClassifyForecastHorizon(new DateTime(2026, 11, 24, 10, 0, 0), forDate));
        Assert.Equal(
            PriceForecastMetrics.ForecastHorizon.Other,
            PriceForecastMetrics.ClassifyForecastHorizon(new DateTime(2026, 11, 24, 16, 0, 0), forDate));
    }

    [Fact]
    public void ClampForecastToTradingBand_Caps_Reachable_High_By_Atr()
    {
        var raw = new ForecastPolicy
        {
            PredictedHigh = 112m, // 涨停级虚高
            PredictedLow = 98m,
            Source = "ai",
            CountsTowardAccuracy = true
        };
        var clamped = PriceForecastMetrics.ClampForecastToTradingBand(raw, 100m, atr: 3m, limitCapPct: 12m);
        // 可达上沿 100+3*ReachableHighAtrMultiple（默认档已放宽）
        var reach = 100m + 3m * PriceForecastMetrics.ReachableHighAtrMultiple;
        Assert.True(clamped.PredictedHigh <= reach + 0.01m);
        Assert.True(clamped.PredictedHigh < 112m);
    }

    [Fact]
    public void ResolveForecastSearchPlan_Default_Conditional_And_Deep_Budget()
    {
        var skip = PriceForecastMetrics.ResolveForecastSearchPlan(
            deepForecast: false,
            newsCatalystSuspected: true,
            hasStockNews: true,
            hasHotNews: true,
            avgAiCombinedAccuracyPct: 70m,
            biasSampleCount: 8);
        Assert.False(skip.Enabled);
        Assert.Equal(0, skip.MaxSearches);

        var conditional = PriceForecastMetrics.ResolveForecastSearchPlan(
            deepForecast: false,
            newsCatalystSuspected: false,
            hasStockNews: false,
            hasHotNews: false,
            avgAiCombinedAccuracyPct: 70m,
            biasSampleCount: 8);
        Assert.True(conditional.Enabled);
        Assert.Equal(PriceForecastMetrics.DefaultSearchBudget, conditional.MaxSearches);

        // 多因子：新闻与近史尚可时仍允许 1 次补充检索
        var multiFactor = PriceForecastMetrics.ResolveForecastSearchPlan(
            deepForecast: false,
            newsCatalystSuspected: false,
            hasStockNews: true,
            hasHotNews: true,
            avgAiCombinedAccuracyPct: 70m,
            biasSampleCount: 8);
        Assert.True(multiFactor.Enabled);
        Assert.Equal(PriceForecastMetrics.DefaultSearchBudget, multiFactor.MaxSearches);

        var deep = PriceForecastMetrics.ResolveForecastSearchPlan(
            deepForecast: true,
            newsCatalystSuspected: true,
            hasStockNews: true,
            hasHotNews: true,
            avgAiCombinedAccuracyPct: 80m,
            biasSampleCount: 10);
        Assert.True(deep.Enabled);
        Assert.Equal(PriceForecastMetrics.DeepSearchBudget, deep.MaxSearches);
    }

    [Fact]
    public void BuildAmplitudeStats_Computes_Ranges_And_Dist_To_HighLow()
    {
        var bars = new List<DailyBar>();
        var d = new DateTime(2026, 10, 1);
        for (var i = 0; i < 25; i++)
        {
            var close = 100m + i;
            bars.Add(new DailyBar
            {
                Date = d.AddDays(i),
                Open = close,
                High = close + 2m,
                Low = close - 1m,
                Close = close,
                Volume = 1000,
                Amount = 100000
            });
        }

        var stats = PriceForecastMetrics.BuildAmplitudeStats(bars, new DateTime(2026, 10, 30));
        Assert.NotNull(stats);
        Assert.True(stats!.AvgRangePct5 is > 0);
        Assert.True(stats.AvgRangePct20 is > 0);
        Assert.True(stats.High20 >= stats.Low20);
        Assert.True(stats.LastClose is > 0);
        Assert.True(stats.DistToHigh20Pct is >= 0);
        Assert.True(stats.DistToLow20Pct is >= 0);
        Assert.True(stats.AtrPct14 is > 0);
    }

    [Fact]
    public void BlendAiWithAtr_Skipped_Path_Preserves_Asymmetric_Ai()
    {
        // 模拟运营：只钳制、不融合 → 保留 AI 不对称
        var ai = new ForecastPolicy
        {
            PredictedHigh = 108m,
            PredictedLow = 99m,
            Source = "ai",
            CountsTowardAccuracy = true,
            Rationale = "偏多"
        };
        var atr = new ForecastPolicy
        {
            PredictedHigh = 105m,
            PredictedLow = 95m,
            Source = "atr_baseline"
        };
        var clamped = PriceForecastMetrics.ClampForecastToTradingBand(
            ai, 100m, atr: 5m, limitCapPct: 12m, enforceAtrBandWidth: false);
        // 运营路径跳过融合：保留 AI 不对称；融合会把区间拉向 ATR±对称壳
        var blended = PriceForecastMetrics.BlendAiWithAtr(clamped, atr, 0.5m);
        Assert.Equal(108m, clamped.PredictedHigh);
        Assert.Equal(99m, clamped.PredictedLow);
        Assert.True(clamped.PredictedHigh > blended.PredictedHigh);
        Assert.True(clamped.PredictedLow > blended.PredictedLow);
    }

    [Fact]
    public void BuildForecastConstraints_Deep_Allows_Wider_Cap()
    {
        var bars = new List<DailyBar>();
        var d = new DateTime(2026, 10, 1);
        var close = 100m;
        for (var i = 0; i < 20; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d.AddDays(i),
                Open = close,
                High = close + 2m,
                Low = close - 2m,
                Close = close + 0.5m,
                Volume = 1000,
                Amount = 100000
            });
            close += 0.5m;
        }

        var target = new DateTime(2026, 10, 25);
        var std = PriceForecastMetrics.BuildForecastConstraints(bars, target, 12m, deepForecast: false);
        var deep = PriceForecastMetrics.BuildForecastConstraints(bars, target, 12m, deepForecast: true);
        Assert.NotNull(std);
        Assert.NotNull(deep);
        Assert.True(deep!.CapHigh >= std!.CapHigh);
        Assert.True(deep.MaxWidth >= std.MaxWidth);
    }

    [Fact]
    public void SoftBand_Widens_When_Recent_Accuracy_Low()
    {
        var fc = new ForecastPolicy
        {
            ForDate = "2026-11-09",
            PredictedHigh = 110m,
            PredictedLow = 100m,
            Source = "ai",
            SoftBandMode = "softPrefer",
            RecentCombinedAccuracyPct = 20m
        };
        var now = new DateTime(2026, 11, 9, 10, 0, 0);
        // 低准 → ratio 0.35+0.15=0.5 → 高抛区 ≥110-5=105；无准数字时 0.35→≥106.5
        var lowAcc = PriceForecastMetrics.EvaluateForecastSoftBand(
            fc, 105.2m, now, forSell: true, 0.35m, out _, referencePrice: 100m);
        Assert.Equal(SoftBandVerdict.Pass, lowAcc);
        fc.RecentCombinedAccuracyPct = 90m;
        var highAcc = PriceForecastMetrics.EvaluateForecastSoftBand(
            fc, 105.2m, now, forSell: true, 0.35m, out _, referencePrice: 100m);
        Assert.Equal(SoftBandVerdict.PreferShrink, highAcc);
    }

    [Fact]
    public void ForecastLowBroken_Passes_Buy_SoftBand()
    {
        var fc = new ForecastPolicy
        {
            ForDate = "2026-11-13",
            PredictedHigh = 224m,
            PredictedLow = 204m,
            SoftBandMode = "softPrefer",
            Source = "ai",
            CountsTowardAccuracy = true
        };
        Assert.True(PriceForecastMetrics.IsForecastLowBroken(fc, 186m));
        var v = PriceForecastMetrics.EvaluateForecastSoftBand(
            fc, 186m, new DateTime(2026, 11, 13, 14, 0, 0), forSell: false, 0.35m, out var msg);
        Assert.Equal(SoftBandVerdict.Pass, v);
        Assert.Contains("失效", msg);
    }
}
