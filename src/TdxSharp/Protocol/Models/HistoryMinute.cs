using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>
/// 交易时段（对应 Go: protocol/market/session.go 的 TradingSession）。
/// 分钟数为当日 0 点起算；用于报文本身不带钟面、按记录顺序推导时间的布局。
/// </summary>
public readonly record struct TradingSession(int Open, int LunchStart, int LunchEnd)
{
    /// <summary>沪深北共用连续竞价时段：09:30-11:30、13:00-15:00，产出 09:31-11:30、13:01-15:00 根</summary>
    public static readonly TradingSession Domestic = new(570, 690, 780);

    /// <summary>时段能否按记录顺序推导分钟钟面</summary>
    public bool Valid()
    {
        if (Open <= 0 || Open >= 24 * 60)
        {
            return false;
        }
        if (LunchStart == 0)
        {
            return true;
        }
        return LunchStart > Open && LunchStart < LunchEnd && LunchEnd < 24 * 60;
    }

    /// <summary>上午与下午之间是否有午休</summary>
    public bool HasLunchBreak() => LunchStart > 0;

    /// <summary>是否匹配 241 根布局（09:30 竞价 + 09:31-11:30 + 13:01-15:00）</summary>
    public bool AuctionMinute() => this == Domestic;

    /// <summary>13:00 记录是否需要回改到 11:30（标准日内 K 线布局）</summary>
    public bool LunchTimeFix() => HasLunchBreak() && LunchStart == 690 && LunchEnd == 780;

    /// <summary>推导开盘后第 index 根的当日分钟数（对应 Go MinuteOfDay）</summary>
    public int MinuteOfDay(int index)
    {
        if (!Valid())
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"无效交易时段 {this}");
        }
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"分钟序号 {index} 不能为负");
        }
        int morning = LunchStart - Open;
        int value;
        if (HasLunchBreak() && index >= morning)
        {
            value = LunchEnd + index - morning + 1;
        }
        else
        {
            value = Open + index + 1;
        }
        if (value >= 24 * 60)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"分钟序号 {index} 超出交易时段 {this}");
        }
        return value;
    }

    /// <summary>推导开盘后第 index 根的 "HH:mm" 钟面（对应 Go HourMinute）</summary>
    public string HourMinute(int index)
    {
        var value = MinuteOfDay(index);
        return $"{value / 60:D2}:{value % 60:D2}";
    }
}

/// <summary>历史分时解码上下文（对应 Go: MinuteCache）</summary>
public class MinuteCache
{
    /// <summary>交易时段（默认沪深北 Domestic）</summary>
    public TradingSession Session { get; set; } = TradingSession.Domestic;
}

public static class HistoryMinuteMessage
{
    /// <summary>
    /// 历史分时请求帧（对应 Go historyMinute.Frame）：
    /// 日期(uint32 yyyymmdd, LE) + 市场号(1) + 代码(ASCII)。
    /// </summary>
    public static Frame Frame(string date, string code)
    {
        if (!uint.TryParse(date, out var ymd))
        {
            throw new FormatException($"无效日期: {date}");
        }
        var i = Market.ParseInstrument(code);
        var data = new List<byte>();
        data.AddRange(Endian.GetBytes(ymd));
        data.Add(MinuteMessage.StandardMarketId(i.Exchange));
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        return new Frame(Consts.TypeHistoryMinute, data.ToArray(), Message.Control01);
    }

    /// <summary>
    /// 解码历史分时响应（对应 Go historyMinute.Decode）。
    /// 价格为厘差值累计（/100 转元），时间按交易时段从记录序号推导。
    /// </summary>
    public static MinuteResp Decode(byte[] bs, MinuteCache? cache = null)
    {
        if (bs.Length < 6)
        {
            // 空响应帧 = 非交易日/无分时数据的合法空响应 — 返回 0 条而非抛错。
            // 曾因窗口模式逐自然日遍历撞周末空帧: 每帧抛 InvalidDataException →
            // 连接毒化+节点冷却 → 冷却表被空帧污染 → 拨号序列枯竭 → 连锁失败。
            // 真正的协议失步由下方 Count>容量 校验与后续解码兜底。
            return new MinuteResp { Count = 0, List = new List<MinutePoint>() };
        }
        var session = cache?.Session ?? TradingSession.Domestic;

        var resp = new MinuteResp
        {
            Count = Endian.ToUInt16(bs.AsSpan(0, 2)),
        };
        // 2-6 字节含义未知
        var d = new WireDecoder(bs[6..]);
        if (resp.Count > (bs.Length - 6) / 3)
        {
            throw new EndOfStreamException("数据不足");
        }

        long lastPrice = 0;
        for (int i = 0; i < resp.Count; i++)
        {
            var price = d.Number();
            d.Number(); // 未知字段
            lastPrice += price;
            var number = d.Number();
            if (!d.Ok)
            {
                throw new InvalidDataException("数据不足", d.Error!);
            }
            resp.List.Add(new PriceNumber
            {
                Time = session.HourMinute(i),
                Price = lastPrice / 100.0,
                Number = number,
            });
        }
        return resp;
    }
}
