using StockSim.Domain.Enums;
using StockSim.Domain.Trading;

namespace StockSim.Tests.Domain;

public class EquityCurveMathTests
{
    [Fact]
    public void ApplyTrade_BuyThenMark_ReflectsUnrealized()
    {
        var cash = 200_000m;
        var qty = 0;
        var cost = 0m;
        EquityCurveMath.ApplyTrade(ref cash, ref qty, ref cost, OrderSide.Buy, 10m, 1000, totalFee: 5m);
        Assert.Equal(1000, qty);
        Assert.Equal(200_000m - 10_000m - 5m, cash);

        var equityAt10 = EquityCurveMath.Equity(cash, qty, 10m);
        var equityAt9 = EquityCurveMath.Equity(cash, qty, 9m);
        Assert.True(equityAt9 < equityAt10);
        Assert.True(EquityCurveMath.ReturnPct(equityAt9, 200_000m) < 0);
    }

    [Fact]
    public void ApplyTrade_SellCreditsCashMinusFee()
    {
        var cash = 100_000m;
        var qty = 1000;
        var cost = 10_000m;
        EquityCurveMath.ApplyTrade(ref cash, ref qty, ref cost, OrderSide.Sell, 11m, 500, totalFee: 8m);
        Assert.Equal(500, qty);
        Assert.Equal(100_000m + 5500m - 8m, cash);
        Assert.Equal(5_000m, cost);
    }

    [Fact]
    public void ReturnPct_RelativeToInitial()
    {
        Assert.Equal(10m, EquityCurveMath.ReturnPct(220_000m, 200_000m));
        Assert.Equal(-5m, EquityCurveMath.ReturnPct(190_000m, 200_000m));
    }
}
