using StockSim.Domain.Strategies;

namespace StockSim.Tests.Domain;

public class StrategyParametersPathPriorsTests
{
    [Fact]
    public void FromJson_Ignores_NonNumeric_PathPriors_Fields()
    {
        var json = """
        {
          "mode": "AdaptiveIntradayT",
          "version": 2,
          "style": "mean_reversion",
          "path": {
            "enable": true,
            "confirmUntil": "10:15",
            "breakAvoidSigma": 1.5,
            "pullbackSellPct": 0.8,
            "pathPriors": {
              "mode": "momentum",
              "bias": "long",
              "intradayBias": "high_open",
              "LowOpenHighGo": 0.4,
              "HighOpenLowGo": "0.25"
            }
          }
        }
        """;

        var p = StrategyParameters.FromJson(json);
        Assert.NotNull(p.Path.PathPriors);
        Assert.Equal(0.4m, p.Path.PathPriors!["LowOpenHighGo"]);
        Assert.Equal(0.25m, p.Path.PathPriors["HighOpenLowGo"]);
        Assert.False(p.Path.PathPriors.ContainsKey("mode"));
        Assert.False(p.Path.PathPriors.ContainsKey("bias"));
        Assert.False(p.Path.PathPriors.ContainsKey("intradayBias"));
    }

    [Fact]
    public void FromJson_Accepts_PathPriors_As_NonObject_Without_Throwing()
    {
        var json = """
        {
          "mode": "AdaptiveIntradayT",
          "path": {
            "enable": true,
            "pathPriors": "invalid"
          }
        }
        """;

        var p = StrategyParameters.FromJson(json);
        Assert.Null(p.Path.PathPriors);
    }
}
