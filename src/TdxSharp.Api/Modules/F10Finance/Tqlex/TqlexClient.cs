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

    /// <summary>传输层失败的最大尝试次数（含首次）</summary>
    private const int MaxAttempts = 4;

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
            // 只对传输层故障重试；ct 取消（停机）与业务错误(ErrorCode!=0) 直接抛出
            // 关键：HttpClient 超时抛的是 TaskCanceledException（OperationCanceledException 子类），
            // 旧代码未纳入重试名单 → 一次 30s 超时即穿透到调用方，被当成"停机取消"整体中断扫描
            catch (Exception e) when (!ct.IsCancellationRequested && attempt < MaxAttempts && IsTransient(e))
            {
                log.LogWarning("TQLEX 第{Attempt}/{Max}次请求失败 {Code}/{Table}: {Msg}（稍后重试）",
                    attempt, MaxAttempts, code, table, Describe(e));
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt * attempt), ct);
            }
        }
    }

    /// <summary>传输层可重试异常（网络抖动/超时/截断响应），业务错误不算</summary>
    private static bool IsTransient(Exception e) =>
        e is HttpRequestException or IOException or InvalidDataException
            or TimeoutException or JsonException or TaskCanceledException;

    private static string Describe(Exception e) =>
        e is TaskCanceledException ? "请求超时/连接中断(A task was canceled)" : e.Message;

    /// <summary>去后缀校验：仅保留 6 位数字，非法输入抛异常（防止 -1005 静默污染）</summary>
    public static string ToBareCode(string symbol)
    {
        var bare = new string(symbol.Where(char.IsAsciiDigit).ToArray());
        if (bare.Length is < 5 or > 6)
            throw new ArgumentException($"非法代码 {symbol}（应为 6 位裸代码或 600519.SH 形式）");
        return bare.Length == 5 ? "0" + bare : bare;
    }
}
