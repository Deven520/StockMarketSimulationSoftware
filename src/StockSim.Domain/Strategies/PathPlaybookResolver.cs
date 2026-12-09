namespace StockSim.Domain.Strategies;

/// <summary>路径剧本 → 有效风格与触发偏好。</summary>
public static class PathPlaybookResolver
{
    /// <summary>LowOpenLowGo：指数反弹解锁新开正T的门槛%（原 0.6，过严导致整日空过）。</summary>
    public const decimal LowGoIndexReboundUnlockPct = 0.3m;

    /// <summary>LowOpenLowGo：自日低反弹达到该%且站上 VWAP → 个股反抽解锁。</summary>
    public const decimal LowGoBounceFromLowUnlockPct = 1.0m;

    /// <summary>未站上 VWAP 时，自日低反弹需达到该%才解锁（更严）。</summary>
    public const decimal LowGoBounceFromLowUnlockPctNoVwap = 1.5m;

    public sealed class Playbook
    {
        public string Style { get; init; } = "mean_reversion";
        public bool AllowBreakAvoid { get; init; }
        public decimal BreakAvoidSigma { get; init; } = 1.5m;
        public decimal PullbackSellPct { get; init; }
        public decimal SellThresholdScale { get; init; } = 1m;
        public decimal BuyThresholdScale { get; init; } = 1m;
        public decimal SizeScale { get; init; } = 1m;
        /// <summary>禁止新开正T卖腿；评估器仍允许现金倒T低吸（A/B）。</summary>
        public bool BlockNewT { get; init; }
        public string Label { get; init; } = "Unknown";
    }

    public static Playbook Resolve(IntradayPathRegime regime, PathPolicy? path = null)
    {
        var breakSigma = path?.BreakAvoidSigma > 0 ? path.BreakAvoidSigma : 1.5m;
        var pullback = path?.PullbackSellPct > 0 ? path.PullbackSellPct : 0.8m;

        return regime switch
        {
            IntradayPathRegime.HighOpenLowGo => new Playbook
            {
                Style = "mean_reversion",
                AllowBreakAvoid = true,
                BreakAvoidSigma = breakSigma,
                PullbackSellPct = pullback,
                SellThresholdScale = 0.9m,
                SizeScale = 1m,
                Label = "HighOpenLowGo"
            },
            IntradayPathRegime.HighOpenHighGo => new Playbook
            {
                Style = "momentum_t",
                AllowBreakAvoid = false,
                PullbackSellPct = pullback * 1.25m,
                SellThresholdScale = 1.35m,
                BuyThresholdScale = 0.9m,
                SizeScale = 0.85m,
                Label = "HighOpenHighGo"
            },
            // 倒T：优先动量低吸；Idle 高抛阈值抬高，减少早盘偏离清仓卖飞
            IntradayPathRegime.LowOpenHighGo => new Playbook
            {
                Style = "momentum_t",
                AllowBreakAvoid = false,
                PullbackSellPct = Math.Max(0.55m, pullback * 0.75m),
                SellThresholdScale = 1.35m,
                BuyThresholdScale = 0.9m,
                SizeScale = 1m,
                Label = "LowOpenHighGo"
            },
            IntradayPathRegime.LowOpenLowGo => new Playbook
            {
                Style = "defensive",
                AllowBreakAvoid = false,
                SellThresholdScale = 1.25m,
                BuyThresholdScale = 1.25m,
                SizeScale = 0.5m,
                BlockNewT = true,
                Label = "LowOpenLowGo"
            },
            _ => new Playbook
            {
                Style = "mean_reversion",
                Label = "Unknown"
            }
        };
    }

    /// <summary>
    /// 结合创业板指涨跌 + 个股自日低反抽，对剧本做确认/削弱/禁止新开正T卖腿。
    /// BlockNewT 不禁止现金倒T低吸。LowOpenLowGo：指数≥0.3% 或个股反抽 → 解锁小仓正T。
    /// </summary>
    public static Playbook ApplyIndexFilter(
        Playbook playbook,
        IntradayPathRegime regime,
        decimal? indexChangePct,
        decimal bounceFromDayLowPct = 0m,
        bool aboveVwap = false)
    {
        var idx = indexChangePct;
        var filter = PathFilterAction.None;
        var unlockTag = "+Confirm";

        // 高开低走 + 指数转弱 → 确认正 T
        if (regime == IntradayPathRegime.HighOpenLowGo && idx is <= -0.3m)
            filter = PathFilterAction.Confirm;
        // 想高抛但指数仍强
        else if ((regime is IntradayPathRegime.HighOpenLowGo or IntradayPathRegime.HighOpenHighGo)
                 && idx is >= 0.8m)
            filter = PathFilterAction.Weaken;
        // 倒 T 但指数仍弱
        else if (regime == IntradayPathRegime.LowOpenHighGo && idx is <= -0.5m)
            filter = PathFilterAction.BlockNewT;
        // LowOpenLowGo：指数轻反弹 → 解锁正T
        else if (regime == IntradayPathRegime.LowOpenLowGo
                 && idx is >= LowGoIndexReboundUnlockPct)
        {
            filter = PathFilterAction.Confirm;
            unlockTag = "+ReboundUnlock";
        }
        // LowOpenLowGo：个股自日低反抽（可不依赖指数，优先生效于「指数大跌继续禁开」）
        else if (regime == IntradayPathRegime.LowOpenLowGo
                 && playbook.BlockNewT
                 && IsStockBounceUnlock(bounceFromDayLowPct, aboveVwap))
        {
            filter = PathFilterAction.Confirm;
            unlockTag = "+BounceUnlock";
        }
        else if (regime == IntradayPathRegime.LowOpenLowGo && idx is <= -0.8m)
            filter = PathFilterAction.BlockNewT;

        return filter switch
        {
            PathFilterAction.Confirm => BuildConfirmPlaybook(playbook, regime, unlockTag),
            PathFilterAction.Weaken => new Playbook
            {
                Style = playbook.Style,
                AllowBreakAvoid = playbook.AllowBreakAvoid,
                BreakAvoidSigma = playbook.BreakAvoidSigma,
                PullbackSellPct = playbook.PullbackSellPct,
                SellThresholdScale = playbook.SellThresholdScale * 1.15m,
                BuyThresholdScale = playbook.BuyThresholdScale,
                SizeScale = playbook.SizeScale * 0.7m,
                BlockNewT = playbook.BlockNewT,
                Label = playbook.Label + "+Weaken"
            },
            PathFilterAction.BlockNewT => new Playbook
            {
                Style = playbook.Style,
                AllowBreakAvoid = false,
                BreakAvoidSigma = playbook.BreakAvoidSigma,
                PullbackSellPct = playbook.PullbackSellPct,
                SellThresholdScale = playbook.SellThresholdScale,
                BuyThresholdScale = playbook.BuyThresholdScale,
                SizeScale = playbook.SizeScale * 0.5m,
                BlockNewT = true,
                Label = playbook.Label + "+BlockNewT"
            },
            _ => playbook
        };
    }

    /// <summary>自日低反弹%：DayLow&gt;0 时 (Last−Low)/Low×100。</summary>
    public static decimal BounceFromDayLowPct(decimal last, decimal dayLow)
    {
        if (dayLow <= 0 || last <= 0) return 0m;
        return Math.Max(0m, Math.Round((last - dayLow) / dayLow * 100m, 3));
    }

    public static bool IsStockBounceUnlock(decimal bounceFromDayLowPct, bool aboveVwap)
    {
        if (bounceFromDayLowPct >= LowGoBounceFromLowUnlockPctNoVwap)
            return true;
        return aboveVwap && bounceFromDayLowPct >= LowGoBounceFromLowUnlockPct;
    }

    private static Playbook BuildConfirmPlaybook(Playbook playbook, IntradayPathRegime regime, string unlockTag)
    {
        // LowOpenLowGo 解锁：切 mean_reversion 做小仓正T，并解除 BlockNewT；禁止走 momentum 反T
        if (regime == IntradayPathRegime.LowOpenLowGo)
        {
            return new Playbook
            {
                Style = "mean_reversion",
                AllowBreakAvoid = true,
                BreakAvoidSigma = playbook.BreakAvoidSigma > 0 ? playbook.BreakAvoidSigma : 1.5m,
                PullbackSellPct = playbook.PullbackSellPct > 0 ? playbook.PullbackSellPct : 0.8m,
                SellThresholdScale = 1.05m,
                BuyThresholdScale = 1.1m,
                SizeScale = 0.55m,
                BlockNewT = false,
                Label = playbook.Label + unlockTag
            };
        }

        return new Playbook
        {
            Style = playbook.Style,
            AllowBreakAvoid = playbook.AllowBreakAvoid,
            BreakAvoidSigma = playbook.BreakAvoidSigma,
            PullbackSellPct = playbook.PullbackSellPct,
            SellThresholdScale = playbook.SellThresholdScale,
            BuyThresholdScale = playbook.BuyThresholdScale,
            SizeScale = Math.Min(1.25m, playbook.SizeScale * 1.1m),
            BlockNewT = playbook.BlockNewT,
            Label = playbook.Label + unlockTag
        };
    }
}
