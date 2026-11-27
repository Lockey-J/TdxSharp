using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>
/// 分笔成交（对应 Go: protocol/model_trade.go 的 Trade）。
/// 时间没有到秒，通达信客户端上也没有；成交量：股票每手百股、可转债每手十张，标准指数为百元。
/// </summary>
public class Trade
{
    /// <summary>0=买，1=卖，2=中性/汇总（盘中也可能出现）</summary>
    public const int StatusBuy = 0;
    public const int StatusSell = 1;

    /// <summary>时间（精确到分钟）</summary>
    public DateTime Time { get; set; }

    /// <summary>成交价，元（指数为点）</summary>
    public double Price { get; set; }

    /// <summary>原始量槽位</summary>
    public int Volume { get; set; }

    /// <summary>0 是买，1 是卖，2 中性/汇总</summary>
    public int Status { get; set; }

    /// <summary>单数，历史数据该字段无效</summary>
    public int Number { get; set; }

    /// <summary>每手股数（默认 100，可转债等品种由上层覆盖）</summary>
    public int SharesPerLot { get; set; } = 100;

    /// <summary>按股票每手百股计算成交额（元）。其他品种应使用统一 Client 的量额口径。</summary>
    public double Amount() => Price * ToShares(Volume);

    /// <summary>手 → 股（对应 Go ToShares）</summary>
    public long ToShares(int lots) => (long)lots * SharesPerLot;

    public string StatusString() => Status switch
    {
        StatusBuy => "买入",
        StatusSell => "卖出",
        _ => "",
    };

    /// <summary>平均每单成交量</summary>
    public double AvgVolume() => Number == 0 ? 0 : (double)Volume / Number;

    /// <summary>平均每单成交额，元</summary>
    public double AvgAmount() => AvgVolume() * Price * SharesPerLot;

    public bool IsBuy() => Status == StatusBuy;
    public bool IsSell() => Status == StatusSell;

    public override string ToString() =>
        $"{Time:HH:mm} \t{Price:0.######} \t{Volume}(手) \t{Number}(单) \t{StatusString()}";
}

/// <summary>分笔响应（对应 Go: TradeResp）</summary>
public class TradeResp
{
    public ushort Count { get; set; }

    public List<Trade> List { get; set; } = new();
}

/// <summary>分笔解码上下文（对应 Go: TradeCache）</summary>
public class TradeCache
{
    /// <summary>日期 "yyyyMMdd"</summary>
    public string Date { get; set; } = "";

    /// <summary>证券代码（用于价格除数）</summary>
    public string Code { get; set; } = "";

    /// <summary>价格除数（标准市场为 1，可转债等按需覆盖）</summary>
    public double PriceDivisor { get; set; } = 1;

    /// <summary>每手股数（默认 100）</summary>
    public int SharesPerLot { get; set; } = 100;
}

public static class TradeMessage
{
    /// <summary>分笔请求帧（对应 Go trade.Frame）：市场号 + 0 + 代码 + start(2) + count(2)</summary>
    public static Frame Frame(string code, ushort start, ushort count)
    {
        var i = Market.ParseInstrument(code);
        var data = new List<byte> { MinuteMessage.StandardMarketId(i.Exchange), 0x00 };
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        data.AddRange(Endian.GetBytes(start));
        data.AddRange(Endian.GetBytes(count));
        return new Frame(Consts.TypeTrade, data.ToArray(), Message.Control01);
    }

    /// <summary>解码实时分笔响应（对应 Go trade.Decode，每条 2+5 字段）</summary>
    public static TradeResp Decode(byte[] bs, TradeCache c) =>
        DecodeTrades(bs.Length < 2 ? throw new InvalidDataException("数据长度不足") : bs[2..],
            Endian.ToUInt16(bs.AsSpan(0, 2)), c, historical: false);

    /// <summary>
    /// 解码历史分笔数据区（每条 = 时间(2) + 4 个变长数）。
    /// 调用方传入已剥去 6 字节头部（num(2)+未知(4)）的纯记录区。
    /// </summary>
    public static TradeResp DecodeHistory(byte[] data, ushort count, TradeCache c) =>
        DecodeTrades(data.Length < 2 ? throw new InvalidDataException("数据长度不足") : data,
            count, c, historical: true);

    /// <summary>分笔解码核心（对应 Go decodeTrades）</summary>
    private static TradeResp DecodeTrades(byte[] bs, ushort count, TradeCache c, bool historical)
    {
        var resp = new TradeResp { Count = count };
        int fields = historical ? 4 : 5;
        if (count > bs.Length / (2 + fields))
        {
            throw new EndOfStreamException("数据不足");
        }
        if (count == 0)
        {
            return resp;
        }
        if (!DateTime.TryParseExact(c.Date, "yyyyMMdd", null,
                System.Globalization.DateTimeStyles.None, out var date))
        {
            throw new FormatException($"无效日期: {c.Date}");
        }
        var d = new WireDecoder(bs);
        long lastPrice = 0; // 先累计线上整数分，再换算为元
        for (int i = 0; i < count; i++)
        {
            var clock = d.UInt16();
            if (!d.Ok || clock >= 24 * 60)
            {
                throw new InvalidDataException($"成交记录 {i}: 无效时间 {clock}");
            }
            var mt = new Trade
            {
                Time = new DateTime(date.Year, date.Month, date.Day, clock / 60, clock % 60, 0),
                SharesPerLot = c.SharesPerLot,
            };
            Span<int> values = stackalloc int[5];
            for (int field = 0; field < fields; field++)
            {
                values[field] = d.Number();
                if (!d.Ok)
                {
                    throw new InvalidDataException($"成交记录 {i} 字段 {field}: 数据不足");
                }
            }
            lastPrice += values[0];
            mt.Price = lastPrice / 100.0 / c.PriceDivisor;
            mt.Volume = values[1];
            mt.Status = values[2];
            if (!historical)
            {
                mt.Number = values[2];
                mt.Status = values[3];
            }
            resp.List.Add(mt);
        }
        return resp;
    }

    /// <summary>主动卖出和主动买入股数（对应 Go Trades.SideVolumes，沿用 Status 分类口径）</summary>
    public static (long Sell, long Buy) SideVolumes(IEnumerable<Trade> ts)
    {
        long sell = 0, buy = 0;
        foreach (var v in ts)
        {
            switch (v.Status)
            {
                case Trade.StatusBuy:
                    buy += v.ToShares(v.Volume);
                    break;
                case Trade.StatusSell:
                    sell += v.ToShares(v.Volume);
                    break;
            }
        }
        return (sell, buy);
    }

    /// <summary>
    /// 合并分时成交为一根 K 线（对应 Go Trades.Kline）。
    /// last 与分笔价格同单位（元/指数点），成交额为元。
    /// </summary>
    public static Kline MergeKline(IEnumerable<Trade> ts, DateTime t, double last)
    {
        var k = new Kline
        {
            Time = t,
            Last = last,
            Open = last,
            High = last,
            Low = last,
            Close = last,
        };
        int first = 0;
        foreach (var v in ts)
        {
            if (v.Price <= 0)
            {
                continue;
            }
            if (first == 0)
            {
                k.Open = v.Price;
                k.High = v.Price;
                k.Low = v.Price;
            }
            else
            {
                k.High = Math.Max(k.High, v.Price);
                k.Low = Math.Min(k.Low, v.Price);
            }
            k.Close = v.Price;
            k.Volume += v.Volume;
            k.Order += v.Number;
            k.Amount += v.Amount();
            first++;
        }
        return k;
    }

    // 沪深分钟网格：09:30 竞价、09:31～11:30、13:01～15:00（对应 Go minutes241）
    private static readonly int[] Minutes241 = BuildMinutes241();

    private static int[] BuildMinutes241()
    {
        var list = new List<int>(241);
        for (int minute = 9 * 60 + 30; minute <= 11 * 60 + 30; minute++)
        {
            list.Add(minute);
        }
        for (int minute = 13 * 60 + 1; minute <= 15 * 60; minute++)
        {
            list.Add(minute);
        }
        return list.ToArray();
    }

    /// <summary>
    /// 按分笔自带的交易日期合并为沪深 241 根分钟线（对应 Go Trades.Klines + klinesForDay），
    /// 保留 09:30 竞价，按每手百股计算成交额。
    /// </summary>
    public static List<Kline> MergeKlines(IEnumerable<Trade> ts)
    {
        // 按天分组
        var byDay = new Dictionary<DateTime, List<Trade>>();
        foreach (var v in ts)
        {
            var day = v.Time.Date;
            if (!byDay.TryGetValue(day, out var list))
            {
                byDay[day] = list = new List<Trade>();
            }
            list.Add(v);
        }

        var result = new List<Kline>();
        foreach (var day in byDay.Keys.OrderBy(x => x))
        {
            result.AddRange(KlinesForDay(byDay[day], day));
        }
        return result;
    }

    /// <summary>一天的分笔合并为一分钟 K 线（对应 Go klinesForDay）</summary>
    private static List<Kline> KlinesForDay(List<Trade> ts, DateTime date)
    {
        const int at929 = 9 * 60 + 29;
        const int at1130 = 11 * 60 + 30;
        const int at1300 = 13 * 60;
        const int at1500 = 15 * 60;

        // 获取开盘价，有可能前几分钟没有数据，先遍历一遍
        double open = 0;
        foreach (var v in ts)
        {
            if (v.Price > 0)
            {
                open = v.Price;
                break;
            }
        }

        // 按分钟分组
        var groups = new Dictionary<int, List<Trade>>();
        foreach (var v in ts)
        {
            int ms = v.Time.Hour * 60 + v.Time.Minute;
            int t = ms < at929 ? at929 : ms;
            t++;
            if (t > at1130 && t <= at1300)
            {
                t = at1130;
            }
            if (t > at1500)
            {
                t = at1500;
            }
            if (!groups.TryGetValue(t, out var list))
            {
                groups[t] = list = new List<Trade>();
            }
            list.Add(v);
        }

        // 合并
        var ls = new List<Kline>(Minutes241.Length);
        foreach (var minute in Minutes241)
        {
            groups.TryGetValue(minute, out var trades);
            var t = new DateTime(date.Year, date.Month, date.Day, minute / 60, minute % 60, 0);
            var k = MergeKline(trades ?? new List<Trade>(), t, open);
            open = k.Close;
            ls.Add(k);
        }
        return ls;
    }
}

public static class HistoryTradeMessage
{
    /// <summary>
    /// 历史分笔请求帧（对应 Go historyTrade.Frame）：
    /// 日期(uint32 yyyymmdd LE) + 市场号(1) + 0 + 代码(6) + start(2) + count(2)。
    /// </summary>
    public static Frame Frame(string date, string code, ushort start, ushort count)
    {
        if (!uint.TryParse(date, out var ymd))
        {
            throw new FormatException($"无效日期: {date}");
        }
        var i = Market.ParseInstrument(code);
        var data = new List<byte>();
        data.AddRange(Endian.GetBytes(ymd));
        data.Add(MinuteMessage.StandardMarketId(i.Exchange));
        data.Add(0x00);
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        data.AddRange(Endian.GetBytes(start));
        data.AddRange(Endian.GetBytes(count));
        return new Frame(Consts.TypeHistoryTrade, data.ToArray(), Message.Control01);
    }

    /// <summary>
    /// 解码历史分笔响应（对应 Go historyTrade.Decode）：
    /// 头部 6 字节 = num(2) + 未知(4)，数据从 [6] 开始，每条 = 时间(2) + 4 个变长数。
    /// </summary>
    public static TradeResp Decode(byte[] bs, TradeCache c)
    {
        if (bs.Length < 6)
        {
            throw new InvalidDataException("数据长度不足");
        }
        var count = Endian.ToUInt16(bs.AsSpan(0, 2));
        return TradeMessage.DecodeHistory(bs[6..], count, c);
    }
}
