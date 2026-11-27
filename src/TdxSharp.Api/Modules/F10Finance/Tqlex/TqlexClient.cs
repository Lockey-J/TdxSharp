using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TdxSharp.Api.Modules.F10Finance.Tqlex;

/// <summary>
/// TQLEX HTTP 客户端。
/// 坑点（详见 docs/F10_FINANCE.md §2）：
/// 1. symbol 必须 6 位裸代码，带 .SH/.SZ 后缀返回 ErrorCode -1005；
/// 2. 三张报表 Entry=CWServ.tdxf10_gg_cwfx + Params [code, table, ""]，
///    股本结构 Entry=CWServ.tdxf10_gg_gbjg + Params [code, "gbjg"]（两参数）；
/// 3. 第三参数实测无口径意义，恒传空串，不要再探测。
/// </summary>
public sealed class TqlexClient(IHttpClientFactory httpFactory, IOptions<F10Options> opt, ILogger<TqlexClient> log)
{
    private const string EntryCwfx = "CWServ.tdxf10_gg_cwfx";
    private const string EntryGbjg = "CWServ.tdxf10_gg_gbjg";
    private static readonly string[] CwfxTables = ["zyzb", "zcfzb", "lyb", "xjllb"];

    public string BaseUrl => opt.Value.TqlexBaseUrl.TrimEnd('/');

    /// <summary>取一个 symbol 的指定表原始响应。symbol 允许 600519 / 600519.SH / 600519.SZ 等格式。</summary>
    public async Task<TqlexResponse> FetchAsync(string symbol, string table, CancellationToken ct)
    {
        var code = ToBareCode(symbol);
        string entry, body;
        if (table == "gbjg")
        {
            entry = EntryGbjg;
            body = JsonSerializer.Serialize(new { Params = new[] { code, "gbjg" } });
        }
        else if (CwfxTables.Contains(table))
        {
            entry = EntryCwfx;
            body = JsonSerializer.Serialize(new { Params = new[] { code, table, "" } });
        }
        else
        {
            throw new ArgumentException($"未知表名 {table}（可选 zyzb/zcfzb/lyb/xjllb/gbjg）");
        }

        var client = httpFactory.CreateClient("Tqlex");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync($"{BaseUrl}/TQLEX?Entry={entry}", content, ct);
                resp.EnsureSuccessStatusCode();
                var data = await resp.Content.ReadFromJsonAsync<TqlexResponse>(cancellationToken: ct);
                if (data == null) throw new InvalidDataException("TQLEX 空响应");
                if (data.ErrorCode != 0)
                    throw new InvalidOperationException($"TQLEX ErrorCode={data.ErrorCode} {data.ErrorInfo} ({code}/{table})");
                return data;
            }
            catch (Exception e) when ((e is HttpRequestException or IOException or InvalidDataException
                                        or TimeoutException or InvalidOperationException)
                                      && attempt < 3)
            {
                log.LogWarning("TQLEX 第{Attempt}次请求失败 {Code}/{Table}: {Msg}", attempt, code, table, e.Message);
                await Task.Delay(500 * attempt, ct);
            }
        }
    }

    /// <summary>去后缀校验：仅保留 6 位数字，非法输入抛异常（防止 -1005 静默污染）</summary>
    public static string ToBareCode(string symbol)
    {
        var bare = new string(symbol.Where(char.IsAsciiDigit).ToArray());
        if (bare.Length is < 5 or > 6)
            throw new ArgumentException($"非法代码 {symbol}（应为 6 位裸代码或 600519.SH 形式）");
        return bare.Length == 5 ? "0" + bare : bare;
    }
}
