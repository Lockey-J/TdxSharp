using System.IO.Compression;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

namespace TdxSharp;

/// <summary>
/// 标准行情业务连接（对应 Go: conn_st.go 的 StConn，端口 7709）。
/// 握手帧 = 建立连接，心跳帧 = 心跳；业务方法按已移植的协议模型收发。
/// </summary>
public class StConn : IDisposable
{
    private readonly TdxConnection _conn;
    private static readonly DateTime Now = DateTime.Now;

    /// <summary>底层连接（可订阅断线/重连事件）</summary>
    public TdxConnection Connection => _conn;

    /// <summary>当前连接地址</summary>
    public string? Key => _conn.Key;

    /// <summary>是否已连接</summary>
    public bool Connected => _conn.Connected;

    /// <summary>Socket 级活性检查: 识别被服务器踢掉/半开的死连接(Connected 仍为 true)</summary>
    public bool IsAlive() => _conn.IsAlive();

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

    public StConn(TdxConnection conn)
    {
        _conn = conn;
        _conn.Decode = Decode;
    }

    /// <summary>连接默认服务器列表（遍历直到成功，支持断线重连）</summary>
    public static async Task<StConn> DialDefaultAsync(ConnectionOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new ConnectionOptions();
        options.Setup ??= () => Message.Connect();
        options.Heartbeat ??= () => Message.Heart();
        var conn = new TdxConnection(options);
        await conn.ConnectAsync(Hosts.All, ct);
        return new StConn(conn);
    }

    /// <summary>连接指定服务器</summary>
    public static async Task<StConn> DialAsync(string addr,
        ConnectionOptions? options = null, CancellationToken ct = default)
    {
        return await DialHostsAsync(new[] { addr }, options, ct);
    }

    /// <summary>遍历指定服务器列表连接（成功即停；用于连接池分散到多台服务器做负载均衡）</summary>
    public static async Task<StConn> DialHostsAsync(string[] hosts,
        ConnectionOptions? options = null, CancellationToken ct = default)
    {
        options ??= new ConnectionOptions();
        options.Setup ??= () => Message.Connect();
        options.Heartbeat ??= () => Message.Heart();
        var conn = new TdxConnection(options);
        try
        {
            await conn.ConnectAsync(hosts, ct);
        }
        catch
        {
            // 拨号失败必须释放底层连接: TdxConnection 持有 CancellationTokenSource
            // 与心跳定时器, 不 Dispose 会成为孤儿 socket(2026-12-02 连接泄漏修复)。
            try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
            throw;
        }
        return new StConn(conn);
    }

    /// <summary>
    /// 按响应类型分发业务解码（对应 Go StConn.decode）。
    /// </summary>
    private static object? Decode(Response f, object? cache)
    {
        return f.Type switch
        {
            Consts.TypeConnect or Consts.TypeHeart => null,
            Consts.TypeCount => Message.DecodeCount(f.Data),
            Consts.TypeCode => Message.DecodeCode(f.Data),
            Consts.TypeQuote => QuoteMessage.DecodeQuote(f.Data),
            Consts.TypeMinute => MinuteMessage.Decode(f.Data),
            Consts.TypeHistoryMinute => HistoryMinuteMessage.Decode(f.Data,
                cache as MinuteCache),
            Consts.TypeCallAuction => CallAuctionMessage.Decode(f.Data),
            Consts.TypeTrade => TradeMessage.Decode(f.Data, (TradeCache)cache!),
            Consts.TypeHistoryTrade => HistoryTradeMessage.Decode(f.Data, (TradeCache)cache!),
            Consts.TypeKline => KlineMessage.Decode(f.Data, (KlineCache)cache!),
            Consts.TypeGbbq => GbbqMessage.Decode(f.Data),
            BlockConsts.TypeBlockMeta => BlockMessage.DecodeMeta(f.Data),
            BlockConsts.TypeBlockInfo => BlockMessage.DecodeInfo(f.Data),
            BlockConsts.TypeFinance => BlockMessage.DecodeFinance(f.Data),
            CompanyConsts.TypeCompanyCat => CompanyMessage.DecodeCategory(f.Data),
            CompanyConsts.TypeCompanyContent => CompanyMessage.DecodeContent(f.Data),
            _ => throw new InvalidDataException($"通讯类型未解析:0x{f.Type:X}"),
        };
    }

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

    private static byte StandardMarketId(Exchange ex) =>
        MinuteMessage.StandardMarketId(ex);

    // ---------- 行情 ----------

    /// <summary>获取五档报价（对应 Go GetQuote，保持输入顺序）</summary>
    public async Task<QuotesResp> GetQuoteAsync(params string[] codes)
        => await GetQuoteCoreAsync(codes, strict: true);

    /// <summary>
    /// 弹性模式: 服务器会跳过无报价标的（新股上市前/长期停牌/退市整理）,
    /// 响应数可能少于请求数 — strict=false 时返回实际数量, 由调用方
    /// 二分递归对齐(见 MarketDataService.GetDepth5Async)。
    /// </summary>
    public async Task<QuotesResp> GetQuoteFlexAsync(params string[] codes)
        => await GetQuoteCoreAsync(codes, strict: false);

    private async Task<QuotesResp> GetQuoteCoreAsync(string[] codes, bool strict)
    {
        var f = QuoteMessage.Quote(codes);
        var quotes = await SendAsync<QuotesResp>(f);
        if (strict && quotes.Count != codes.Length)
        {
            throw new InvalidDataException($"预期{codes.Length}个，实际{quotes.Count}个");
        }
        return quotes;
    }

    /// <summary>
    /// 获取 K 线（对应 Go GetKline 简化路径）。价格浮点元值，指数自动带涨跌家数。
    /// count ≤ 800；指数代码（如 sh000001）自动按指数换算成交量。
    /// </summary>
    public Task<KlineResp> GetKlineAsync(byte category, string code,
        ushort start = 0, ushort count = 800, CancellationToken ct = default)
    {
        if (count > 800)
        {
            throw new ArgumentException("单次数量不能超过800");
        }
        var i = Market.ParseInstrument(code);
        // 指数判定用原始 code 形态: IsIndex 支持点后缀(000001.SH)与前缀(sh000001)。
        // 不可用 AddPrefix(i.Code) — AddPrefix 对 00 开头按 SZ 股票规则加前缀,
        // 00 开头的沪市指数(上证/科创综指/沪深300)会被错判成股票 → Kind 错 → 解码空。
        var isIndex = Market.IsIndex(code) && i.Exchange is Exchange.SH or Exchange.SZ or Exchange.BJ;
        var cache = new KlineCache
        {
            Type = category,
            Kind = isIndex ? Kind.Index : Kind.Stock,
            Code = i.ToString(),
            IsIndex = isIndex,
        };
        var marketId = (byte)StandardMarketId(i.Exchange);
        var f = KlineMessage.FrameCode(category, marketId, i.Code, start, count);
        return SendAsync<KlineResp>(f, cache, ct);
    }

    /// <summary>日K分页页间默认间隔(ms)，可用 TDX_KLINE_PAGE_DELAY_MS 覆盖。
    /// 默认 30: 原 250(2026-12-03 前) 源于早期"每次分页都新拨连接"被服务器判为异常
    /// 会话而踢线，真正解决问题的是后来的连接复用；实测 32 并发预建长连接下 0ms 也
    /// 零失败(96 只 × 4 页 / 384 请求全通过)，30ms 保留为节流余量。</summary>
    public static int KlinePageDelayMs { get; set; } = ReadPageDelayEnv();

    private static int ReadPageDelayEnv()
    {
        var v = Environment.GetEnvironmentVariable("TDX_KLINE_PAGE_DELAY_MS");
        return int.TryParse(v, out var ms) && ms >= 0 ? ms : 30;
    }

    /// <summary>
    /// 日K分页大小（按品种自适应）: 股票等 2 位小数报价品种, 线上每根差值是
    /// 10 厘的整数倍, 差值累加链任意长度零漂移, 保持 800/页；指数/ETF/可转债
    /// 等高精度报价品种, 服务器每根差值带 ±1~3 厘固有噪声, 累加链跨页累积
    /// 漂移（实测 399001 每页 800 根漂移 +0.031 元, 与官方收盘 10768.176 对不上）,
    /// 单页压到 ≤62 根把漂移限到 +0.008 元内（2 位小数显示不翻值）。
    /// </summary>
    public static int KlineDayPageSize(string code)
    {
        // IsStock 是纯字符串匹配（sz000001 / 000001.SZ 等），无解析异常路径
        return Market.IsStock(code) ? 800 : 62;
    }

    /// <summary>获取日线（全量分页，自最新往回拉取 total 根；页大小按品种自适应，
    /// 见 <see cref="KlineDayPageSize"/>）</summary>
    /// <param name="pageDelayMs">页间间隔(ms)，-1 用 <see cref="KlinePageDelayMs"/>。
    /// 该间隔源于早期"每次分页都新拨连接"被服务器判为异常会话而踢线；连接复用后实测
    /// 32 并发预建长连接下 0ms 亦零失败，批量同步场景可显著调低。</param>
    public async Task<KlineResp> GetKlineDayAllAsync(string code, int total = 10000,
        CancellationToken ct = default, int pageDelayMs = -1)
    {
        int page = KlineDayPageSize(code);
        if (pageDelayMs < 0)
        {
            pageDelayMs = KlinePageDelayMs;
        }
        var all = new List<Kline>();
        ushort start = 0;
        while (all.Count < total)
        {
            var resp = await GetKlineAsync(KlineType.Day, code, start, (ushort)page, ct);
            all.AddRange(resp.List);
            if (resp.List.Count < page)
            {
                break; // 不足一页说明到头了
            }
            start += (ushort)page;
            if (pageDelayMs > 0)
            {
                await Task.Delay(pageDelayMs, ct); // 页间间隔，防服务器踢线
            }
        }
        // 页按 start 递增回溯, 拼接后整体新→旧; 裁掉超出 total 的最旧尾部,
        // 再统一排成时间升序（单页时服务器本就升序返回, 保持下游"末行=最新"语义）
        if (all.Count > total)
        {
            all.RemoveRange(total, all.Count - total);
        }
        if (all.Count > 1)
        {
            all.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        return new KlineResp { Count = (ushort)all.Count, List = all };
    }

    // ---------- 代码表 ----------

    /// <summary>获取市场品种数量（对应 Go GetCount）</summary>
    public async Task<int> GetCountAsync(Exchange exchange, CancellationToken ct = default)
    {
        var resp = await SendAsync<CountResp>(Message.Count(exchange), null, ct);
        return resp.Count;
    }

    /// <summary>获取代码列表单页（对应 Go getStandardCode，单页上限约 1000）</summary>
    public Task<CodeResp> GetCodeAsync(Exchange exchange, ushort start = 0,
        CancellationToken ct = default)
    {
        return SendAsync<CodeResp>(Message.Code(exchange, start), null, ct);
    }

    /// <summary>获取完整代码列表（分页拉全，对应 Go GetCodeAll）</summary>
    public async Task<CodeResp> GetCodeAllAsync(Exchange exchange,
        CancellationToken ct = default)
    {
        // 对照 Go getStandardCodeAll：固定步长 1000 分页，本页条数 < 1000 即结束
        const int size = 1000;
        var list = new List<Code>();
        ushort start = 0;
        while (true)
        {
            var pageSw = System.Diagnostics.Stopwatch.StartNew();
            var resp = await GetCodeAsync(exchange, start, ct);
            pageSw.Stop();
            Console.WriteLine($"[codepage] ex={exchange} start={start} 条数={resp.List.Count} 耗时={pageSw.ElapsedMilliseconds}ms");
            list.AddRange(resp.List);
            if (resp.List.Count < size)
            {
                break;
            }
            if (start > 65535 - size)
            {
                break; // 协议 uint16 分页上限
            }
            start += size;
            // 通达信服务器对连续快速请求会踢线，页间加间隔
            await Task.Delay(250, ct);
        }
        return new CodeResp { Count = (ushort)list.Count, List = list };
    }

    /// <summary>按市场号分类过滤股票代码列表（对应 Go GetStockCodeAll 简化版）</summary>
    public async Task<List<string>> GetStockCodeAllAsync(Exchange exchange,
        CancellationToken ct = default)
    {
        var resp = await GetCodeAllAsync(exchange, ct);
        var result = new List<string>();
        var prefix = exchange.Abbr();
        foreach (var c in resp.List)
        {
            var full = prefix + c.Symbol;
            if (Market.IsStock(full))
            {
                result.Add(full);
            }
        }
        return result;
    }

    // ---------- 分时/分笔 ----------

    /// <summary>实时分时图（Go 实时解析存疑，统一走历史分时当日，对应 Go getStandardMinute）</summary>
    public Task<MinuteResp> GetMinuteAsync(string code, CancellationToken ct = default)
    {
        var date = DateTime.Now.ToString("yyyyMMdd");
        return GetHistoryMinuteAsync(date, code, ct);
    }

    /// <summary>历史分时图（对应 Go getStandardHistoryMinute）</summary>
    public Task<MinuteResp> GetHistoryMinuteAsync(string date, string code,
        CancellationToken ct = default)
    {
        var f = HistoryMinuteMessage.Frame(date, code);
        return SendAsync<MinuteResp>(f, new MinuteCache(), ct);
    }

    /// <summary>实时分笔（服务器最多返回 1800 条，count-start ≤ 1800）</summary>
    public async Task<TradeResp> GetTradeAsync(string code, ushort start = 0,
        ushort count = 1800, CancellationToken ct = default)
    {
        if (count - start > 1800)
        {
            throw new ArgumentException("count-start 不能超过 1800");
        }
        var f = TradeMessage.Frame(code, start, count);
        var cache = new TradeCache { Date = DateTime.Now.ToString("yyyyMMdd"), Code = code };
        return await SendAsync<TradeResp>(f, cache, ct);
    }

    /// <summary>历史分笔（对应 Go getStandardHistoryTrade）</summary>
    public Task<TradeResp> GetHistoryTradeAsync(string date, string code,
        ushort start = 0, ushort count = 1800, CancellationToken ct = default)
    {
        var f = HistoryTradeMessage.Frame(date, code, start, count);
        return SendAsync<TradeResp>(f, new TradeCache { Date = date, Code = code }, ct);
    }

    // ---------- 集合竞价/股本/财务/F10 ----------

    /// <summary>集合竞价（对应 Go GetCallAuction）</summary>
    public Task<CallAuctionResp> GetCallAuctionAsync(string code,
        CancellationToken ct = default)
    {
        return SendAsync<CallAuctionResp>(CallAuctionMessage.Frame(code), null, ct);
    }

    /// <summary>单只股票股本变迁（对应 Go GetGbbq）</summary>
    public Task<GbbqResp> GetGbbqAsync(string code, CancellationToken ct = default)
    {
        return SendAsync<GbbqResp>(GbbqMessage.Frame(code), null, ct);
    }

    /// <summary>财务信息（对应 Go GetFinanceInfo）</summary>
    public Task<FinanceInfo> GetFinanceInfoAsync(string code, CancellationToken ct = default)
    {
        var i = Market.ParseInstrument(code);
        return SendAsync<FinanceInfo>(
            BlockMessage.FrameFinance(StandardMarketId(i.Exchange), i.Code), null, ct);
    }

    /// <summary>F10 分类目录（对应 Go GetCompanyCategory）</summary>
    public Task<List<CompanyCategory>> GetCompanyCategoryAsync(string code,
        CancellationToken ct = default)
    {
        var i = Market.ParseInstrument(code);
        return SendAsync<List<CompanyCategory>>(
            CompanyMessage.FrameCategory(StandardMarketId(i.Exchange), i.Code), null, ct);
    }

    /// <summary>F10 分类内容（对应 Go GetCompanyContent）</summary>
    public Task<string> GetCompanyContentAsync(string code, string filename,
        uint start, uint length, CancellationToken ct = default)
    {
        var i = Market.ParseInstrument(code);
        return SendAsync<string>(
            CompanyMessage.FrameContent(StandardMarketId(i.Exchange), i.Code, filename,
                start, length), null, ct);
    }

    // ---------- 板块/报表文件 ----------

    /// <summary>下载并解析板块文件（如 block_gn.dat 概念板块）</summary>
    public async Task<List<Block>> GetBlockDataAsync(string file,
        CancellationToken ct = default)
    {
        var buf = await GetBlockFileRawAsync(file, ct);
        return BlockMessage.ParseBlockFile(buf);
    }

    /// <summary>下载板块文件原始字节（先查元信息再分块，对应 Go GetBlockFileRaw）</summary>
    public async Task<byte[]> GetBlockFileRawAsync(string file,
        CancellationToken ct = default)
    {
        var meta = await SendAsync<BlockMetaResp>(BlockMessage.FrameMeta(file), null, ct);
        var buf = new MemoryStream();
        uint start = 0;
        while (start < meta.Size)
        {
            var data = await FileChunkAsync(file, start, BlockConsts.BlockChunk, ct);
            if (data.Length == 0)
            {
                throw new InvalidDataException(
                    $"文件 {file} 下载不完整: 预期 {meta.Size} 字节，收到 {start}");
            }
            buf.Write(data);
            start += (uint)data.Length;
        }
        return buf.ToArray();
    }

    /// <summary>
    /// 下载任意报表/数据文件原始字节（对应 Go GetReportFile）：
    /// 无元信息预查，按 30000 块循环递增 offset，直到返回块短于请求块（末块）或为空。
    /// </summary>
    public async Task<byte[]> GetReportFileAsync(string file, CancellationToken ct = default)
    {
        const uint chunk = 0x7530;
        var buf = new MemoryStream();
        uint start = 0;
        while (true)
        {
            var data = await FileChunkAsync(file, start, chunk, ct);
            buf.Write(data);
            if (data.Length < chunk)
            {
                break;
            }
            start += (uint)data.Length;
        }
        return buf.ToArray();
    }

    private async Task<byte[]> FileChunkAsync(string file, uint start, uint count,
        CancellationToken ct)
    {
        var info = await SendAsync<BlockInfoResp>(
            BlockMessage.FrameInfo(start, count, file), null, ct);
        if (info.Data.Length > count)
        {
            throw new InvalidDataException(
                $"文件 {file} 分块过长: 预期最多 {count} 字节，收到 {info.Data.Length}");
        }
        return info.Data;
    }

    /// <summary>
    /// 下载 zhb.zip 总包并解压 → 文件名→原始字节（对应 Go GetZHBFiles）。
    /// 内含 tdxzs.cfg/tdxbk.cfg/tdxstat.cfg/xgsg.cfg/spblock.dat 等配置。
    /// </summary>
    public async Task<Dictionary<string, byte[]>> GetZhbFilesAsync(
        CancellationToken ct = default)
    {
        var raw = await GetReportFileAsync(ReportFiles.Zhb, ct);
        if (raw.Length == 0)
        {
            throw new InvalidDataException($"{ReportFiles.Zhb} 无数据");
        }
        using var zr = new ZipArchive(new MemoryStream(raw), ZipArchiveMode.Read);
        var output = new Dictionary<string, byte[]>();
        foreach (var entry in zr.Entries)
        {
            using var rc = entry.Open();
            using var ms = new MemoryStream();
            await rc.CopyToAsync(ms, ct);
            output[entry.Name] = ms.ToArray();
        }
        return output;
    }

    /// <summary>关闭连接</summary>
    public void Dispose() => _conn.Dispose();
}
