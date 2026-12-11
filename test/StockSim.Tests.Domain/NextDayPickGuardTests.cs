using StockSim.Domain.MarketData;
using StockSim.Domain.Strategies;

namespace StockSim.Tests.Domain;

public class NextDayPickGuardTests
{
    [Fact]
    public void ClampExpectedReturn_Caps_At_3()
    {
        Assert.Equal(3m, NextDayPickGuard.ClampExpectedReturnPct(7m));
        Assert.Equal(0.5m, NextDayPickGuard.ClampExpectedReturnPct(0.1m));
        Assert.Equal(2m, NextDayPickGuard.ClampExpectedReturnPct(2m));
        Assert.Equal(2m, NextDayPickGuard.ClampExpectedReturnForNextDay(7m));
        Assert.Equal(1.5m, NextDayPickGuard.ClampExpectedReturnForNextDay(1.5m));
    }


    [Fact]
    public void Calibrate_Raises_Chase_When_Frequent()
    {
        var tags = new Dictionary<string, int>
        {
            [NextDayPickMetrics.TagChaseHigh] = 4,
            [NextDayPickMetrics.TagWeakRelative] = 3
        };
        var t = NextDayPickGuard.CalibrateThresholds(tags, sampleSize: 10);
        Assert.True(t.ChaseHighNearHighPct >= 4m);
        Assert.True(t.WeakRelative5dThresholdPct >= -1m);
    }

    [Fact]
    public void Calibrate_Raises_On_Low_HitRate_And_MarketDrag()
    {
        var tags = new Dictionary<string, int>
        {
            [NextDayPickMetrics.TagMarketDrag] = 5
        };
        var t = NextDayPickGuard.CalibrateThresholds(
            tags, sampleSize: 10, directionHitRatePct: 40m, missSampleSize: 6);
        Assert.True(t.ConfidenceFloor >= 0.60m);
        Assert.Equal(-1.0m, t.IndexWeakDayThresholdPct);
        Assert.Equal(1.5m, t.WeakMarketMinRs5dPct);
        Assert.True(t.PreferAbsoluteDirection);
    }

    [Fact]
    public void Calibrate_MarketDrag_Half_Of_Misses_Tightens_Batch()
    {
        // 6/12 miss = 50% → MaxTheme=1, Confidence≥0.65, MaxPicks≤3（不依赖总命中率）
        var tags = new Dictionary<string, int>
        {
            [NextDayPickMetrics.TagMarketDrag] = 6
        };
        var t = NextDayPickGuard.CalibrateThresholds(
            tags, sampleSize: 20, directionHitRatePct: 55m, missSampleSize: 12);
        Assert.Equal(1, t.MaxSameThemePerBatch);
        Assert.True(t.ConfidenceFloor >= 0.65m);
        Assert.True(t.MaxPicksPerBatch <= NextDayPickGuard.WeakMarketMaxPicksPerBatch);
        Assert.True(t.PreferAbsoluteDirection);
        Assert.Equal(-1.0m, t.IndexWeakDayThresholdPct);
    }

    [Fact]
    public void IsExecutableAvoidPattern_And_SectorAlias()
    {
        Assert.True(NextDayPickGuard.IsExecutableAvoidPattern("高开低走追缺口"));
        Assert.True(NextDayPickGuard.IsExecutableAvoidPattern("隔夜低开跳空"));
        Assert.False(NextDayPickGuard.IsExecutableAvoidPattern("市场情绪一般需要观察"));
        Assert.True(NextDayPickGuard.SectorAliasMatch("化学制药", "医药生物偏弱"));
        Assert.True(NextDayPickGuard.SectorAliasMatch("光伏设备", "新能源"));
        Assert.False(NextDayPickGuard.SectorAliasMatch("银行", "半导体"));
    }

    [Fact]
    public void Calibrate_GapDown_Tightens_Gap_Threshold_And_Volume_On_Fade()
    {
        var tags = new Dictionary<string, int>
        {
            [NextDayPickMetrics.TagGapDownOpen] = 3,
            [NextDayPickMetrics.TagThemeFade] = 3,
            [NextDayPickMetrics.TagCorrectThesisWrongTiming] = 3
        };
        var t = NextDayPickGuard.CalibrateThresholds(tags, sampleSize: 12);
        Assert.True(t.BlockGapDownOpen);
        Assert.Equal(-1.2m, t.GapDownOpenThresholdPct);
        Assert.True(t.BlockHighOpenChase);
        Assert.True(t.RequireVolumeConfirmOnFade);
        Assert.True(t.RequireVolumeConfirmOnWrongTiming);
    }

    [Fact]
    public void Evaluate_Rejects_GapDownOpen()
    {
        var bars = new List<DailyBar>();
        var d0 = new DateTime(2026, 11, 1);
        for (var i = 0; i < 10; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d0.AddDays(i),
                Open = 10, High = 10.2m, Low = 9.8m, Close = 10m,
                Amount = 200_000_000m
            });
        }

        // 最后一日相对昨收低开 -2.5%
        bars.Add(new DailyBar
        {
            Date = d0.AddDays(10),
            Open = 9.75m, High = 9.9m, Low = 9.5m, Close = 9.6m,
            Amount = 180_000_000m
        });

        var detail = new StockDetailBundle
        {
            Board = new StockQuoteBoard
            {
                Symbol = "300161", Name = "测", Last = 9.6m, Open = 9.75m, High = 9.9m,
                Low = 9.5m, PreClose = 10m, Change = -0.4m, ChangePercent = -4m,
                Volume = 1, Amount = 180_000_000m, TurnoverRate = 1, AsOf = DateTime.Now
            },
            Fundamentals = new StockFundamentals(),
            FundFlow = new FundFlowSnapshot(),
            DailyBars = bars,
            MinuteBars = Array.Empty<MinuteBar>(),
            IsSimulated = false
        };

        var v = NextDayPickGuard.EvaluateLiquidityAndPath(
            detail, null, NextDayPickThresholds.Default, bars[^1].Date);
        Assert.False(v.Accepted);
        Assert.Contains("GapDownOpen", v.Reason!);
    }

    [Fact]
    public void Evaluate_Rejects_StrongIndex_WeakRs()
    {
        var d0 = new DateTime(2026, 11, 1);
        var stockBars = new List<DailyBar>();
        var indexBars = new List<DailyBar>();
        for (var i = 0; i < 8; i++)
        {
            stockBars.Add(new DailyBar
            {
                Date = d0.AddDays(i),
                Open = 10, High = 10.1m, Low = 9.9m, Close = 10m,
                Amount = 200_000_000m
            });
            indexBars.Add(new DailyBar
            {
                Date = d0.AddDays(i),
                Open = 100, High = 101, Low = 99, Close = 100m + i * 0.1m,
                Amount = 1
            });
        }

        // 指数近1日大涨 ~+3%，个股5日几乎不涨 → RS 明显落后
        indexBars[^1] = new DailyBar
        {
            Date = d0.AddDays(7),
            Open = 100.5m, High = 104m, Low = 100m, Close = 103.5m,
            Amount = 1
        };

        var stock = new StockDetailBundle
        {
            Board = new StockQuoteBoard
            {
                Symbol = "603501", Name = "测", Last = 10m, Open = 10, High = 10.1m,
                Low = 9.9m, PreClose = 10, Change = 0, ChangePercent = 0,
                Volume = 1, Amount = 200_000_000m, TurnoverRate = 1, AsOf = DateTime.Now
            },
            Fundamentals = new StockFundamentals(),
            FundFlow = new FundFlowSnapshot(),
            DailyBars = stockBars,
            MinuteBars = Array.Empty<MinuteBar>(),
            IsSimulated = false
        };
        var index = new StockDetailBundle
        {
            Board = new StockQuoteBoard
            {
                Symbol = "399006", Name = "创指", Last = 103.5m, Open = 100.5m, High = 104m,
                Low = 100m, PreClose = 100.6m, Change = 2.9m, ChangePercent = 2.9m,
                Volume = 1, Amount = 1, TurnoverRate = 0, AsOf = DateTime.Now
            },
            Fundamentals = new StockFundamentals(),
            FundFlow = new FundFlowSnapshot(),
            DailyBars = indexBars,
            MinuteBars = Array.Empty<MinuteBar>(),
            IsSimulated = false
        };

        var v = NextDayPickGuard.EvaluateLiquidityAndPath(
            stock, index, NextDayPickThresholds.Default, stockBars[^1].Date);
        Assert.False(v.Accepted);
        Assert.Contains("强指数日", v.Reason!);
    }

    [Fact]
    public void WeakMarket_Adjust_Forces_Batch_And_Confidence()
    {
        var t = NextDayPickGuard.AdjustForThemeAndSession(
            NextDayPickThresholds.Default, "电网设备持续放量", weakMarketDay: true);
        Assert.True(t.ConfidenceFloor >= 0.65m);
        Assert.True(t.MaxPicksPerBatch <= NextDayPickGuard.WeakMarketMaxPicksPerBatch);
        Assert.Equal(1, t.MaxSameThemePerBatch);
        Assert.True(t.BlockGapDownOpen);
        Assert.True(t.BlockStrongIndexWeakRs);
    }

    [Fact]
    public void IsWeakMarketDay_Uses_Threshold()
    {
        var t = NextDayPickThresholds.Default with { IndexWeakDayThresholdPct = -1.0m };
        Assert.True(NextDayPickGuard.IsWeakMarketDay(-1.2m, t));
        Assert.False(NextDayPickGuard.IsWeakMarketDay(-0.5m, t));
        Assert.False(NextDayPickGuard.IsWeakMarketDay(null, t));
    }

    [Fact]
    public void ClassifyTheme_Blocks_Pure_Narrative()
    {
        Assert.Equal(NextDayThemeClass.NarrativeBlocked, NextDayPickGuard.ClassifyTheme("有重大利好"));
        Assert.Equal(NextDayThemeClass.NarrativeBlocked, NextDayPickGuard.ClassifyTheme("重磅利好"));
        Assert.Equal(NextDayThemeClass.SoftPenalty, NextDayPickGuard.ClassifyTheme("有利好"));
        // 空心口号（无板块）即使带放量也软降权
        Assert.Equal(NextDayThemeClass.SoftPenalty, NextDayPickGuard.ClassifyTheme("有利好，持续放量"));
        Assert.Equal(NextDayThemeClass.Ok, NextDayPickGuard.ClassifyTheme("超跌反弹"));
        Assert.Equal(NextDayThemeClass.Ok, NextDayPickGuard.ClassifyTheme("半导体超跌反弹+放量"));
        Assert.True(NextDayPickGuard.RequiresVolumeSurge("有利好，持续放量"));
        Assert.False(NextDayPickGuard.RequiresVolumeSurge("超跌反弹"));
    }

    [Fact]
    public void Evaluate_Rejects_ChaseHigh()
    {
        var bars = new List<DailyBar>();
        var d0 = new DateTime(2026, 11, 1);
        for (var i = 0; i < 20; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d0.AddDays(i),
                Open = 10, High = 10.5m, Low = 9.8m, Close = 10.2m, Amount = 200_000_000m
            });
        }

        // 最后两日大涨并贴近前高
        bars.Add(new DailyBar
        {
            Date = d0.AddDays(20),
            Open = 10.2m, High = 11.2m, Low = 10.1m, Close = 11.1m, Amount = 300_000_000m
        });
        bars.Add(new DailyBar
        {
            Date = d0.AddDays(21),
            Open = 11.1m, High = 11.3m, Low = 10.9m, Close = 11.2m, Amount = 280_000_000m
        });

        var detail = new StockDetailBundle
        {
            Board = new StockQuoteBoard
            {
                Symbol = "000001", Name = "测试", Last = 11.2m, Open = 11.1m, High = 11.3m,
                Low = 10.9m, PreClose = 11.1m, Change = 0.1m, ChangePercent = 0.9m,
                Volume = 1, Amount = 280_000_000m, TurnoverRate = 1, AsOf = DateTime.Now
            },
            Fundamentals = new StockFundamentals(),
            FundFlow = new FundFlowSnapshot(),
            DailyBars = bars,
            MinuteBars = Array.Empty<MinuteBar>(),
            IsSimulated = false
        };

        var v = NextDayPickGuard.EvaluateLiquidityAndPath(
            detail, null, NextDayPickThresholds.Default, bars[^1].Date);
        Assert.False(v.Accepted);
        Assert.Contains("追高", v.Reason!);
    }

    [Fact]
    public void TryParseConfidence_And_Invalidation()
    {
        var json = """{"confidence":0.7,"invalidation":"低开超2%失效","catalystType":"theme"}""";
        Assert.True(NextDayPickGuard.TryParseConfidence(json, out var c));
        Assert.Equal(0.7m, c);
        Assert.True(NextDayPickGuard.HasInvalidation(json));
        Assert.Equal("theme", NextDayPickGuard.TryGetCatalystType(json));
    }

    [Fact]
    public void TryParseConfidence_Accepts_Qualitative_Strings()
    {
        Assert.True(NextDayPickGuard.TryParseConfidence("""{"confidence":"medium"}""", out var m));
        Assert.Equal(0.6m, m);
        Assert.True(NextDayPickGuard.TryParseConfidence("""{"confidence":"medium-high"}""", out var mh));
        Assert.Equal(0.7m, mh);
        Assert.True(NextDayPickGuard.TryParseConfidence("""{"confidence":"80"}""", out var p));
        Assert.Equal(0.8m, p);
    }

    [Fact]
    public void ThemeComposer_Compose_Sector_Plus_Style()
    {
        Assert.Equal("半导体超跌反弹", NextDayThemeComposer.Compose("半导体", "oversold", "无"));
        Assert.Equal("电网设备持续放量", NextDayThemeComposer.Compose("电网设备", "volume", null));
        Assert.Equal("医药低位企稳+订单", NextDayThemeComposer.Compose("医药", "stabilize", "订单"));
        Assert.Equal("超跌反弹", NextDayThemeComposer.Compose(null, "oversold", null));
        Assert.Throws<ArgumentException>(() => NextDayThemeComposer.Compose(null, "volume", null));
        Assert.Throws<ArgumentException>(() => NextDayThemeComposer.Compose(null, "heavy_news", null));
    }

    [Fact]
    public void MeanReversion_Theme_Relaxes_Sticky_PreferAbsolute()
    {
        Assert.True(NextDayPickGuard.IsMeanReversionTheme("低位企稳"));
        Assert.True(NextDayPickGuard.IsMeanReversionTheme("半导体超跌反弹"));
        Assert.False(NextDayPickGuard.IsMeanReversionTheme("电网设备持续放量"));

        var sticky = NextDayPickThresholds.Default with
        {
            PreferAbsoluteDirection = true,
            WeakMarketMinRs5dPct = 1.5m,
            WeakRelative5dThresholdPct = -1.0m
        };

        var calm = NextDayPickGuard.AdjustForThemeAndSession(sticky, "低位企稳", weakMarketDay: false);
        Assert.False(calm.PreferAbsoluteDirection);
        Assert.Equal(-4.0m, calm.WeakRelative5dThresholdPct);

        var weak = NextDayPickGuard.AdjustForThemeAndSession(sticky, "超跌反弹", weakMarketDay: true);
        Assert.False(weak.PreferAbsoluteDirection);
        Assert.Equal(0m, weak.WeakMarketMinRs5dPct);

        var volume = NextDayPickGuard.AdjustForThemeAndSession(sticky, "电网设备持续放量", weakMarketDay: false);
        Assert.False(volume.PreferAbsoluteDirection); // 非弱市取消粘滞 PreferAbsolute
        Assert.Equal(1.5m, volume.WeakMarketMinRs5dPct); // 校准值保留，仅弱市日启用

        var volumeWeak = NextDayPickGuard.AdjustForThemeAndSession(sticky, "电网设备持续放量", weakMarketDay: true);
        Assert.True(volumeWeak.PreferAbsoluteDirection);

        var seeds = NextDayPickGuard.ResolveSectorSeedSymbols("电网设备持续放量");
        Assert.Contains(seeds, s => s.Symbol == "600406");

        var gates = NextDayPickGuard.FormatHardGatesForPrompt(calm, "低位企稳", weakMarketDay: false);
        Assert.Contains("可计算硬门槛", gates);
        Assert.Contains("8～10", gates);
    }

    [Fact]
    public void Preview_SoftLiquidity_Still_Checks_Path()
    {
        var bars = new List<DailyBar>();
        var d0 = new DateTime(2026, 11, 1);
        for (var i = 0; i < 10; i++)
        {
            bars.Add(new DailyBar
            {
                Date = d0.AddDays(i),
                Open = 10, High = 10.2m, Low = 9.8m, Close = 10m + i * 0.01m,
                Amount = 45_000_000m
            });
        }

        var detail = new StockDetailBundle
        {
            Board = new StockQuoteBoard
            {
                Symbol = "000001", Name = "测", Last = 10.1m, Open = 10, High = 10.2m,
                Low = 9.9m, PreClose = 10, Change = 0.1m, ChangePercent = 1,
                Volume = 1, Amount = 45_000_000m, TurnoverRate = 1, AsOf = DateTime.Now
            },
            Fundamentals = new StockFundamentals(),
            FundFlow = new FundFlowSnapshot(),
            DailyBars = bars,
            MinuteBars = Array.Empty<MinuteBar>(),
            IsSimulated = false
        };

        var preview = NextDayPickThresholds.Default with
        {
            MinAmountYuan = NextDayPickGuard.PreviewMinAmountYuan,
            SoftLiquidityReject = true,
            PreferAbsoluteDirection = false,
            WeakRelative5dThresholdPct = -4m
        };
        var v = NextDayPickGuard.EvaluateLiquidityAndPath(detail, null, preview, bars[^1].Date);
        // 无指数时不做 RS 硬拦；成交额 45M ≥ 40M 预检下限 → 应 Pass
        Assert.True(v.Accepted);
    }

    [Fact]
    public void ThemeComposer_Rewrite_Vague_And_Normalize()
    {
        var sug = NextDayThemeComposer.TrySuggestRewrite("有利好，持续放量");
        Assert.NotNull(sug);
        Assert.Equal("超跌反弹", sug!.Preferred);

        Assert.Throws<ArgumentException>(() =>
            NextDayThemeComposer.NormalizeForNextDay("有重大利好", null, null, null, acceptRewrite: false, weakOrDragHeavy: false));

        var rewritten = NextDayThemeComposer.NormalizeForNextDay(
            "有重大利好", null, null, null, acceptRewrite: true, weakOrDragHeavy: false);
        Assert.True(rewritten.Rewritten);
        Assert.Equal("超跌反弹", rewritten.Theme);

        Assert.Throws<ArgumentException>(() =>
            NextDayThemeComposer.NormalizeForNextDay(
                "有利好，持续放量", null, null, null, acceptRewrite: false, weakOrDragHeavy: true));

        var composed = NextDayThemeComposer.NormalizeForNextDay(
            null, "半导体", "oversold", null, acceptRewrite: false, weakOrDragHeavy: true);
        Assert.Equal("半导体超跌反弹", composed.Theme);
        Assert.Equal(NextDayThemeClass.Ok, composed.ThemeClass);
    }

    [Fact]
    public void CoarseFilter_Drops_ST_And_Low_Amount()
    {
        var rows = new[]
        {
            new MarketScanRow { Symbol = "600000", Name = "浦发银行", Amount = 80_000_000m, Last = 10, ChangePercent = 1, TurnoverRate = 1, AsOf = DateTime.Now },
            new MarketScanRow { Symbol = "600001", Name = "ST示例", Amount = 200_000_000m, Last = 3, ChangePercent = 2, TurnoverRate = 1, AsOf = DateTime.Now },
            new MarketScanRow { Symbol = "600002", Name = "退市整理", Amount = 200_000_000m, Last = 1, ChangePercent = 0, TurnoverRate = 1, AsOf = DateTime.Now },
            new MarketScanRow { Symbol = "600003", Name = "小额", Amount = 10_000_000m, Last = 5, ChangePercent = 1, TurnoverRate = 1, AsOf = DateTime.Now },
            new MarketScanRow { Symbol = "600004", Name = "白云机场", Amount = 120_000_000m, Last = 12, ChangePercent = 0.5m, TurnoverRate = 1, AsOf = DateTime.Now },
        };
        var passed = NextDayPickGuard.CoarseFilterMarketScan(rows, NextDayPickGuard.PreviewMinAmountYuan, 10);
        Assert.Equal(2, passed.Count);
        Assert.Equal("600004", passed[0].Symbol); // higher amount first
        Assert.Equal("600000", passed[1].Symbol);
    }

    [Fact]
    public void ComputeSystemScore_Prefers_Higher_Rs_And_Penalizes_Soft()
    {
        var strong = NextDayPickGuard.ComputeSystemScore(6m, 200_000_000m, hasSoftNote: false, nearHighPct: 6m);
        var soft = NextDayPickGuard.ComputeSystemScore(6m, 200_000_000m, hasSoftNote: true, nearHighPct: 6m);
        var weak = NextDayPickGuard.ComputeSystemScore(-3m, 50_000_000m, hasSoftNote: false, nearHighPct: 1m);
        Assert.True(strong > soft);
        Assert.True(strong > weak);
        Assert.InRange(strong, 0m, 100m);
    }

    [Fact]
    public void FuseRankScore_Weights_System_Over_Ai()
    {
        // 系统满分 + AI 低置信 应高于 系统很低 + AI 满分（0.65/0.35）
        var a = NextDayPickGuard.FuseRankScore(100m, 0.2m);
        var b = NextDayPickGuard.FuseRankScore(20m, 1.0m);
        Assert.True(a > b);
        Assert.Equal(50m, NextDayPickGuard.FuseRankScore(50m, null)); // AI 缺省 0.5 → 50
    }
}
