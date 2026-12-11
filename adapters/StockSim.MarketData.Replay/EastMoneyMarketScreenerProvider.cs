using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using StockSim.Domain.MarketData;

namespace StockSim.MarketData.Replay;

/// <summary>东方财富 clist 全 A 成交额截面。</summary>
public sealed class EastMoneyMarketScreenerProvider : IMarketScreenerProvider
{
    /// <summary>沪深主板 + 创业板 + 科创板 + 北交所。</summary>
    private const string AShareFs =
        "m:0+t:6,m:0+t:80,m:1+t:2,m:1+t:23,m:0+t:81+s:2048";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(3);
    private const string CacheKeyPrefix = "em:clist:amount:";

    private static readonly string[] PushHosts =
    [
        "push2.eastmoney.com",
        "push2delay.eastmoney.com"
    ];

    private readonly HttpClient _http;
    private readonly ILogger<EastMoneyMarketScreenerProvider> _logger;
    private readonly IMemoryCache _cache;

    public EastMoneyMarketScreenerProvider(
        HttpClient http,
        ILogger<EastMoneyMarketScreenerProvider> logger,
        IMemoryCache cache)
    {
        _http = http;
        _logger = logger;
        _cache = cache;
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        }

        if (!_http.DefaultRequestHeaders.Contains("Referer"))
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://quote.eastmoney.com/");
    }

    public async Task<IReadOnlyList<MarketScanRow>> ScanAShareByAmountAsync(
        int maxRows = 400,
        CancellationToken ct = default)
    {
        maxRows = Math.Clamp(maxRows, 1, 1000);
        var cacheKey = CacheKeyPrefix + maxRows;
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<MarketScanRow>? cached) && cached is { Count: > 0 })
            return cached;

        var list = new List<MarketScanRow>(maxRows);
        const int pageSize = 100;
        var page = 1;
        while (list.Count < maxRows)
        {
            ct.ThrowIfCancellationRequested();
            var need = Math.Min(pageSize, maxRows - list.Count);
            var pageRows = await FetchPageAsync(page, need, ct);
            if (pageRows.Count == 0) break;
            list.AddRange(pageRows);
            if (pageRows.Count < need) break;
            page++;
            // 东财分页礼貌间隔
            if (list.Count < maxRows)
                await Task.Delay(80, ct);
        }

        IReadOnlyList<MarketScanRow> result = list;
        if (result.Count > 0)
            _cache.Set(cacheKey, result, CacheTtl);
        else
            _logger.LogWarning("EastMoney clist amount scan returned 0 rows (maxRows={Max})", maxRows);

        return result;
    }

    private async Task<IReadOnlyList<MarketScanRow>> FetchPageAsync(
        int page,
        int pageSize,
        CancellationToken ct)
    {
        // fid=f6 成交额；fields: 代码/名称/最新/涨跌幅/成交额/换手
        var url =
            "https://push2.eastmoney.com/api/qt/clist/get?" +
            $"pn={page}&pz={pageSize}&po=1&np=1&fltt=2&invt=2&fid=f6" +
            $"&fs={Uri.EscapeDataString(AShareFs)}" +
            "&fields=f12,f14,f2,f3,f6,f8";

        using var doc = await GetJsonAsync(url, ct);
        var data = doc?.RootElement.GetPropertyOrNull("data");
        var diff = data?.GetPropertyOrNull("diff");
        if (diff is null || diff.Value.ValueKind != JsonValueKind.Array)
            return Array.Empty<MarketScanRow>();

        var list = new List<MarketScanRow>();
        var asOf = DateTime.Now;
        foreach (var row in diff.Value.EnumerateArray())
        {
            var code = GetString(row, "f12");
            if (string.IsNullOrWhiteSpace(code)) continue;
            var symbol = new string(code.Where(char.IsDigit).ToArray());
            if (symbol.Length != 6) continue;
            var name = GetString(row, "f14") ?? symbol;
            list.Add(new MarketScanRow
            {
                Symbol = symbol,
                Name = name,
                Last = Round4(GetDecimal(row, "f2")),
                ChangePercent = Round2(GetDecimal(row, "f3")),
                Amount = GetDecimal(row, "f6"),
                TurnoverRate = Round2(GetDecimal(row, "f8")),
                AsOf = asOf
            });
        }

        return list;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        Exception? lastEx = null;
        foreach (var host in PushHosts)
        {
            ct.ThrowIfCancellationRequested();
            var tryUrl = ReplaceHost(url, host);
            try
            {
                using var hostCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hostCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var resp = await _http.GetAsync(tryUrl, hostCts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("clist HTTP {Code} for {Url}", (int)resp.StatusCode, tryUrl);
                    continue;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(hostCts.Token);
                return await JsonDocument.ParseAsync(stream, cancellationToken: hostCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug("clist host {Host} soft-timeout", host);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastEx = ex;
                _logger.LogDebug(ex, "clist host {Host} failed", host);
            }
        }

        if (lastEx is not null)
            _logger.LogWarning(lastEx, "clist all hosts failed");
        return null;
    }

    private static string ReplaceHost(string url, string host)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        return new UriBuilder(uri) { Host = host }.Uri.ToString();
    }

    private static decimal GetDecimal(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return 0;
        return p.ValueKind switch
        {
            JsonValueKind.Number => p.TryGetDecimal(out var d) ? d : (decimal)p.GetDouble(),
            JsonValueKind.String => IsBlank(p.GetString())
                ? 0
                : (decimal.TryParse(p.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0),
            _ => 0
        };
    }

    private static string? GetString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.ToString(),
            _ => null
        };
    }

    private static bool IsBlank(string? s) =>
        string.IsNullOrWhiteSpace(s) || s == "-" || s == "--";

    private static decimal Round2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    private static decimal Round4(decimal v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);
}
