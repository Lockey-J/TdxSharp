using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

namespace TdxSharp;

/// <summary>
/// 统一行情客户端（对应 Go: client.go 的 MarketClient 简化版）。
/// 按证券代码前缀自动路由：A股/指数/ETF/可转债 → 标准行情连接（7709），
/// 港股/期货/外盘（hk/cff/dce/czc/shf/gfe 前缀或点后缀）→ 扩展行情连接（7727）。
/// </summary>
public class TdxClient : IDisposable
{
    private readonly Lazy<StConn> _st;
    private readonly Lazy<ExConn> _ex;
    private readonly ConnectionOptions _options;

    /// <summary>标准行情连接</summary>
    public StConn Standard => _st.Value;

    /// <summary>扩展行情连接（期货/港股/外盘）</summary>
    public ExConn Extended => _ex.Value;

    /// <summary>是否已初始化标准连接</summary>
    public bool StandardReady => _st.IsValueCreated;

    /// <summary>是否已初始化扩展连接</summary>
    public bool ExtendedReady => _ex.IsValueCreated;

    public TdxClient(ConnectionOptions? options = null)
    {
        _options = options ?? new ConnectionOptions();
        // 首次查询才联网（对应 Go NewClient(WithRedial(false)) 的懒连接语义）
        _st = new Lazy<StConn>(() =>
        {
            var op = CloneOptions();
            op.Setup ??= () => Message.Connect();
            op.Heartbeat ??= () => Message.Heart();
            var conn = new TdxConnection(op);
            conn.ConnectAsync(Hosts.All).Wait();
            return new StConn(conn);
        });
        _ex = new Lazy<ExConn>(() =>
        {
            var op = CloneOptions();
            op.Setup ??= () => ExMessage.FrameSetup();
            op.Heartbeat ??= () => ExMessage.FrameCount();
            op.TimeoutMs = Math.Max(op.TimeoutMs, 10000);
            var conn = new TdxConnection(op);
            conn.ConnectAsync(Hosts.Ex).Wait();
            return new ExConn(conn);
        });
    }

    private ConnectionOptions CloneOptions() => new()
    {
        TimeoutMs = _options.TimeoutMs,
        Redial = _options.Redial,
        HeartbeatMs = _options.HeartbeatMs,
        DialTimeoutMs = _options.DialTimeoutMs,
    };

    /// <summary>判断代码是否走扩展行情（对应 Go 市场路由的标准协议判断简化版）</summary>
    public static bool IsExtendedCode(string code)
    {
        var lower = code.ToLowerInvariant();
        // 港股/美股/期货交易所前缀
        if (lower.StartsWith("hk") || lower.StartsWith("us") ||
            lower.StartsWith("cff") || lower.StartsWith("dce") ||
            lower.StartsWith("czc") || lower.StartsWith("shf") ||
            lower.StartsWith("gfe") || lower.StartsWith("qhz"))
        {
            return true;
        }
        // 点后缀
        int dot = lower.LastIndexOf('.');
        if (dot > 0)
        {
            var suffix = lower[(dot + 1)..];
            if (suffix is "hk" or "us" or "cff" or "czc" or "dce" or "shf" or "gfe" or "qhz")
            {
                return true;
            }
        }
        return false;
    }

    // ---------- 跨市场统一入口 ----------

    /// <summary>
    /// 获取五档行情，按代码自动路由标准/扩展连接。
    /// 标准市场返回 QuotesResp；扩展市场返回单条 ExQuote（无输入顺序保证）。
    /// </summary>
    public async Task<object> GetQuoteAsync(string code, CancellationToken ct = default)
    {
        if (IsExtendedCode(code))
        {
            var (market, exCode) = SplitExCode(code);
            return await Extended.GetQuoteAsync((byte)market, exCode, ct);
        }
        var quotes = await Standard.GetQuoteAsync(code);
        return quotes.Count > 0 ? quotes[0] : throw new InvalidDataException($"无行情: {code}");
    }

    /// <summary>
    /// 获取日线 K 线，按代码自动路由。
    /// 标准市场返回 KlineResp；扩展市场返回 List&lt;ExKline&gt;（日线）。
    /// </summary>
    public async Task<object> GetKlineDayAsync(string code, int count = 800,
        CancellationToken ct = default)
    {
        if (IsExtendedCode(code))
        {
            var (market, exCode) = SplitExCode(code);
            return await Extended.GetBarsAsync(KlineType.Day, (byte)market, exCode,
                0, (ushort)Math.Min(count, 800), ct);
        }
        return await Standard.GetKlineAsync(KlineType.Day, code, 0, (ushort)count, ct);
    }

    /// <summary>
    /// 解析扩展代码 → (市场号, 代码主体)。
    /// cffIF2609 → (8, IF2609)；hk00700 → (31, 00700)；期货市场号按交易所映射。
    /// </summary>
    public static (byte Market, string Code) SplitExCode(string code)
    {
        var lower = code.ToLowerInvariant();
        if (lower.StartsWith("hk"))
        {
            return ((byte)Market.MarketHK, code[2..]);
        }
        if (lower.StartsWith("cff"))
        {
            return ((byte)Market.MarketCFF, code[3..]);
        }
        if (lower.StartsWith("dce"))
        {
            return ((byte)Market.MarketDCE, code[3..]);
        }
        if (lower.StartsWith("czc"))
        {
            return ((byte)Market.MarketCZC, code[3..]);
        }
        if (lower.StartsWith("shf"))
        {
            return ((byte)Market.MarketSHF, code[3..]);
        }
        if (lower.StartsWith("gfe"))
        {
            return (unchecked((byte)Market.MarketGFE), code[3..]);
        }
        throw new FormatException($"无法识别的扩展代码: {code}");
    }

    /// <summary>关闭全部已建立的连接</summary>
    public void Dispose()
    {
        if (_st.IsValueCreated)
        {
            _st.Value.Dispose();
        }
        if (_ex.IsValueCreated)
        {
            _ex.Value.Dispose();
        }
    }
}
