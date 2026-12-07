using StockSim.Domain.Enums;

namespace StockSim.Domain.Trading;

/// <summary>
/// 按股账户权益：与 MatchingEngine 资金口径一致（买：价款+费；卖：价款−费）。
/// </summary>
public static class EquityCurveMath
{
    public static void ApplyTrade(
        ref decimal cash,
        ref int qty,
        ref decimal costTotal,
        OrderSide side,
        decimal price,
        int quantity,
        decimal totalFee)
    {
        if (quantity <= 0 || price <= 0) return;
        var amount = price * quantity;
        if (side == OrderSide.Buy)
        {
            cash -= amount + totalFee;
            var newQty = qty + quantity;
            costTotal = newQty <= 0 ? 0 : costTotal + amount;
            qty = Math.Max(0, newQty);
            if (qty == 0) costTotal = 0;
        }
        else
        {
            cash += amount - totalFee;
            if (qty <= quantity)
            {
                qty = 0;
                costTotal = 0;
            }
            else
            {
                var avg = costTotal / qty;
                qty -= quantity;
                costTotal = avg * qty;
            }
        }
    }

    public static decimal AvgCost(int qty, decimal costTotal)
        => qty > 0 ? costTotal / qty : 0m;

    public static decimal Equity(decimal cash, int qty, decimal markPrice)
        => Math.Round(cash + Math.Max(0, qty) * Math.Max(0, markPrice), 2);

    public static decimal ReturnPct(decimal equity, decimal initialCash)
    {
        if (initialCash <= 0) return 0m;
        return Math.Round((equity - initialCash) / initialCash * 100m, 4);
    }
}
