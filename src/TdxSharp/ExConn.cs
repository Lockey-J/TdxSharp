using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

namespace TdxSharp;

/// <summary>
/// 扩展行情业务连接（对应 Go: conn_ex.go 的 ExConn，端口 7727）。
/// 期货/期权/港股/外汇/全球指数；与标准行情共用传输层（0xB1CB7400 响应帧 + zlib），
/// 请求帧头前缀为 0x01。握手用 FrameSetup（响应忽略），心跳用品种数量请求。
/// </summary>
public class ExConn : IDisposable
{
    private readonly TdxConnection _conn;
    private readonly ConnectionOptions _options;

    /// <summary>底层连接（供测试/诊断访问）</summary>
    public TdxConnection Connection => _conn;

    /// <summary>当前连接地址</summary>
    public string? Key => _conn.Key;

    /// <summary>是否已连接</summary>
    public bool Connected => _conn.Connected;

    /// <summary>业务请求超时（毫秒）；探测期用短超时，命中后调回常规值。</summary>
    public int TimeoutMs
    {
        get => _options.TimeoutMs;
        set => _options.TimeoutMs = value;
    }

    /// <summary>断线自动重连开关（探测期关闭，命中后开启）。</summary>
    public bool Redial
    {
        get => _options.Redial;
        set => _options.Redial = value;
    }

    /// <summary>连接断开事件</summary>
    public event Action<string?>? Disconnected
    {
        add => _conn.Disconnected += value;
        remove => _conn.Disconnected -= value;
    }

    /// <summary>重连成功事件</summary>
    public event Action<string?>? Reconnected
    {
        add => _conn.Reconnected += value;
        remove => _conn.Reconnected -= value;
    }

    public ExConn(TdxConnection conn, ConnectionOptions? options = null)
    {
        _conn = conn;
        _options = options ?? new ConnectionOptions();
        _conn.Decode = Decode;
    }

    /// <summary>连接扩展行情默认服务器列表（7727）</summary>
    public static async Task<ExConn> DialDefaultAsync(ConnectionOptions? options = null,
        CancellationToken ct = default)
    {
        return await DialHostsAsync(Hosts.Ex, options, ct);
    }

    /// <summary>
    /// 探测式建连：TCP 可达 ≠ 业务可用。
    /// 2026-12-03 实测 9 台 7727 全部 TCP 可连、setup/count 有应答，但 markets/quote
    /// 帧一律被 RST —— 它们都是"目录级"主站，不是供数的 DATA 级主站。
    /// 因此并发建连后用 markets 帧验证（区分度最佳），首个有响应的节点才入选。
    /// 并发而非串行：9 台 × 3s 串行要 27s，并发只需一个超时窗口。
    /// </summary>
    public static async Task<ExConn> DialProbeAsync(string[] hosts,
        ConnectionOptions? options = null, int probeTimeoutMs = 3000,
        CancellationToken ct = default)
    {
        var addrs = hosts.Select(h => h.Contains(':') ? h : h + ":7727").ToArray();
        var tasks = addrs.Select(async addr =>
        {
            // 每台独立 options：并发时共享实例会互相改 TimeoutMs
            var opts = new ConnectionOptions
            {
                Redial = false,
                TimeoutMs = probeTimeoutMs,
                DialTimeoutMs = 6000,
                Setup = options?.Setup ?? (() => ExMessage.FrameSetup()),
                Heartbeat = options?.Heartbeat ?? (() => ExMessage.FrameCount()),
            };
            var conn = new TdxConnection(opts);
            var ex = new ExConn(conn, opts);
            try
            {
                await conn.ConnectAsync(new[] { addr }, ct);
                var markets = await ex.GetMarketsAsync(ct);
                if (markets.Count == 0)
                {
                    conn.Dispose();
                    return null;
                }
                return (ExConn?)ex;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                conn.Dispose();
                throw;
            }
            catch
            {
                conn.Dispose();
                return null;
            }
        }).ToArray();
        var results = await Task.WhenAll(tasks);
        var chosen = results.FirstOrDefault(r => r is not null);
        if (chosen is null)
        {
            throw new AggregateException(
                $"扩展行情无可用节点：{addrs.Length} 台均为目录级主站（仅应答 setup/count，不供行情数据）");
        }
        // 释放探测成功的其余节点，选中节点恢复正常超时 + 断线重连全部候选
        foreach (var r in results)
        {
            if (r is not null && !ReferenceEquals(r, chosen))
            {
                try { r.Dispose(); } catch { /* 忽略 */ }
            }
        }
        chosen.TimeoutMs = 10000;
        chosen.Redial = true;
        chosen.Connection.SetDialHosts(addrs);
        return chosen;
    }

    /// <summary>遍历扩展行情服务器列表连接（裸 IP 默认端口 7727）</summary>
    public static async Task<ExConn> DialHostsAsync(string[] hosts,
        ConnectionOptions? options = null, CancellationToken ct = default)
    {
        options ??= new ConnectionOptions
        {
            TimeoutMs = 10000, // Go dialExContexts 请求超时 10s
        };
        options.Setup ??= () => ExMessage.FrameSetup();
        options.Heartbeat ??= () => ExMessage.FrameCount();
        var addrs = hosts.Select(h => h.Contains(':') ? h : h + ":7727").ToArray();
        var conn = new TdxConnection(options);
        await conn.ConnectAsync(addrs, ct);
        return new ExConn(conn);
    }

    /// <summary>按响应类型分发扩展行情解码</summary>
    private static object? Decode(Response f, object? cache) => f.Type switch
    {
        ExConsts.TypeExSetup => null,
        ExConsts.TypeExMarkets => (object)ExMessage.DecodeMarkets(f.Data),
        ExConsts.TypeExCount => (object)ExMessage.DecodeCount(f.Data),
        ExConsts.TypeExInstrument => (object)ExMessage.DecodeInstrument(f.Data),
        ExConsts.TypeExQuote => (object)ExMessage.DecodeQuote(f.Data),
        ExConsts.TypeExBars => (object)ExMessage.DecodeBars(f.Data, (byte)(cache ?? 0)),
        ExConsts.TypeExMinute => (object)ExMessage.DecodeMinute(f.Data),
        ExConsts.TypeExHistMinute => (object)ExMessage.DecodeHistMinute(f.Data),
        ExConsts.TypeExTrade => (object)ExMessage.DecodeTrade(f.Data),
        ExConsts.TypeExHistTrade => (object)ExMessage.DecodeTrade(f.Data),
        ExConsts.TypeExBarsRange => (object)ExMessage.DecodeBarsRange(f.Data),
        _ => throw new InvalidDataException($"扩展行情通讯类型未解析:0x{f.Type:X}"),
    };

    private async Task<T> SendAsync<T>(Frame f, object? cache = null,
        CancellationToken ct = default)
    {
        var result = await _conn.SendFrameAsync(f, cache, ct);
        if (result is T typed)
        {
            return typed;
        }
        throw new InvalidDataException(
            $"响应类型不匹配: 预期 {typeof(T).Name}, 得到 {result?.GetType().Name ?? "null"}");
    }

    // ---------- 业务方法 ----------

    /// <summary>市场代码表（对应 Go GetMarkets）</summary>
    public Task<List<ExMarket>> GetMarketsAsync(CancellationToken ct = default) =>
        SendAsync<List<ExMarket>>(ExMessage.FrameMarkets(), null, ct);

    /// <summary>品种数量（对应 Go GetInstrumentsCount；亦作心跳帧）</summary>
    public Task<int> GetInstrumentsCountAsync(CancellationToken ct = default) =>
        SendAsync<int>(ExMessage.FrameCount(), null, ct);

    /// <summary>品种列表分页（对应 Go GetInstruments）</summary>
    public Task<List<ExInstrument>> GetInstrumentsAsync(uint start = 0, ushort count = 100,
        CancellationToken ct = default) =>
        SendAsync<List<ExInstrument>>(ExMessage.FrameInstrument(start, count), null, ct);

    /// <summary>单品种五档行情（对应 Go GetExQuote）</summary>
    public Task<ExQuote> GetQuoteAsync(byte market, string code,
        CancellationToken ct = default) =>
        SendAsync<ExQuote>(ExMessage.FrameQuote(market, code), null, ct);

    /// <summary>K 线（对应 Go GetExBars；category 决定周期与时间编码）</summary>
    public Task<List<ExKline>> GetBarsAsync(byte category, byte market, string code,
        ushort start = 0, ushort count = 800, CancellationToken ct = default) =>
        SendAsync<List<ExKline>>(
            ExMessage.FrameBars(category, market, code, start, count), category, ct);

    /// <summary>当日分时（对应 Go GetExMinute）</summary>
    public Task<List<ExMinuteTick>> GetMinuteAsync(byte market, string code,
        CancellationToken ct = default) =>
        SendAsync<List<ExMinuteTick>>(ExMessage.FrameMinute(market, code), null, ct);

    /// <summary>历史分时（对应 Go GetExHistoryMinute）</summary>
    public Task<List<ExMinuteTick>> GetHistoryMinuteAsync(byte market, string code,
        uint date, CancellationToken ct = default) =>
        SendAsync<List<ExMinuteTick>>(
            ExMessage.FrameHistMinute(market, code, date), null, ct);

    /// <summary>当日分笔成交（对应 Go GetExTrade）</summary>
    public Task<List<ExTradeTick>> GetTradeAsync(byte market, string code,
        ushort start = 0, ushort count = 1800, CancellationToken ct = default) =>
        SendAsync<List<ExTradeTick>>(
            ExMessage.FrameTrade(market, code, start, count), null, ct);

    /// <summary>历史分笔成交（对应 Go GetExHistoryTrade）</summary>
    public Task<List<ExTradeTick>> GetHistoryTradeAsync(byte market, string code,
        uint date, ushort start = 0, ushort count = 1800, CancellationToken ct = default) =>
        SendAsync<List<ExTradeTick>>(
            ExMessage.FrameHistTrade(market, code, date, start, count), null, ct);

    /// <summary>历史 K 线区间（对应 Go GetExBarsRange）</summary>
    public Task<List<ExRangeKline>> GetBarsRangeAsync(byte market, string code,
        uint startDate, uint endDate, CancellationToken ct = default) =>
        SendAsync<List<ExRangeKline>>(
            ExMessage.FrameBarsRange(market, code, startDate, endDate), null, ct);

    /// <summary>关闭连接</summary>
    public void Dispose() => _conn.Dispose();
}
