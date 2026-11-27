using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>
/// K 线周期 category 常量（对应 Go: protocol/market/period.go）
/// </summary>
public static class KlineType
{
    public const byte K5Minute = 0;     // 5分钟K 线
    public const byte K15Minute = 1;    // 15分钟
    public const byte K30Minute = 2;    // 30分钟
    public const byte K60Minute = 3;    // 60分钟
    public const byte Day2 = 4;         // 日K 线（与 Day 的区别是成交量要除以 100，其他未知）
    public const byte Week = 5;         // 周K 线
    public const byte Month = 6;        // 月K 线
    public const byte Minute = 7;       // 1分钟
    public const byte Minute2 = 8;      // 1分钟K 线（与 Minute 的区别未知）
    public const byte Day = 9;          // 日K 线
    public const byte Quarter = 10;     // 季K 线
    public const byte Year = 11;        // 年K 线

    /// <summary>是否日内周期（对应 Go IsIntraday）</summary>
    public static bool IsIntraday(byte category) => category switch
    {
        Minute or Minute2 or K5Minute or K15Minute or K30Minute or K60Minute => true,
        _ => false,
    };
}

/// <summary>品种类别（对应 Go KindIndex/KindStock）</summary>
public static class Kind
{
    public const string Index = "index";
    public const string Stock = "stock";
}

/// <summary>
/// K 线解码上下文（对应 Go: model_kline.go 的 KlineCache）。
/// 标准市场默认规则：分钟成交量除数 100；指数成交量 ×100（每手股数 SharesPerLot=100）。
/// </summary>
public class KlineCache
{
    /// <summary>1分钟、5分钟、日线等</summary>
    public byte Type { get; set; }

    /// <summary>"index" 或 "stock"（见 InstrumentKind 常量）</summary>
    public string Kind { get; set; } = "stock";
    /// <summary>证券代码（前缀形式），用于区分品种的成交量单位</summary>
    public string Code { get; set; } = "";

    /// <summary>是否指数（简化自 InstrumentRules，标准市场直接由代码判断）</summary>
    public bool IsIndex { get; set; }

    /// <summary>每手股数（默认 100，债券/部分品种不同，按需覆盖）</summary>
    public int SharesPerLot { get; set; } = 100;

    /// <summary>分钟成交量除数（标准市场默认 100）</summary>
    public long MinuteVolumeDivisor { get; set; } = 100;

    /// <summary>
    /// 标准协议原始数量槽位换算（对应 Go InstrumentRules.StandardKlineVolume）。
    /// </summary>
    public long StandardKlineVolume(long volume, byte category)
    {
        if (KlineType.IsIntraday(category) || category == KlineType.Day2)
        {
            volume /= MinuteVolumeDivisor;
        }
        if (IsIndex)
        {
            volume *= SharesPerLot;
        }
        return volume;
    }
}

public static class KlineMessage
{
    /// <summary>
    /// K 线请求帧（对应 Go kline.Frame）：单次数量不能超过 800。
    /// 数据域：市场号(1) + 未知(1) + 代码(ASCII) + category(1) + 未知(1) + 未知(2) + start(2) + count(2) + 10 字节 0。
    /// </summary>
    public static Frame Frame(byte category, string code, ushort start, ushort count)
    {
        var i = Market.ParseInstrument(code);
        var marketId = i.Exchange switch
        {
            Exchange.SH => (byte)Market.MarketSH,
            Exchange.SZ => (byte)Market.MarketSZ,
            Exchange.BJ => (byte)Market.MarketBJ,
            _ => throw new FormatException($"K线暂不支持市场: {i.Exchange}"),
        };
        return FrameCode(category, marketId, i.Code, start, count);
    }

    /// <summary>使用已解析的市场号与代码主体构造请求帧（对应 Go FrameCode）</summary>
    public static Frame FrameCode(byte category, byte marketId, string code,
        ushort start, ushort count)
    {
        if (count > 800)
        {
            throw new ArgumentException("单次数量不能超过800");
        }
        var data = new byte[20 + code.Length];
        data[0] = marketId;
        System.Text.Encoding.ASCII.GetBytes(code).CopyTo(data, 2);
        int pos = 2 + code.Length;
        data[pos] = category;
        data[pos + 2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(pos + 4, 2), start);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(pos + 6, 2), count);
        return new Frame(Consts.TypeKline, data, Message.Control01);
    }

    /// <summary>
    /// 时间解码（对应 Go protocol/time.go GetTime）。
    /// 日线及更长周期：uint32 yyyymmdd，时间取 15:00；
    /// 日内周期：前 2 字节压缩日期（year=(v>>11)+2004, month=v%2048/100, day=v%2048%100），
    /// 后 2 字节为分钟数（hh = m/60, mm = m%60）。
    /// </summary>
    public static DateTime GetTime(byte[] bs, byte category)
    {
        if (KlineType.IsIntraday(category))
        {
            var yearMonthDay = Endian.ToUInt16(bs.AsSpan(0, 2));
            var hourMinute = Endian.ToUInt16(bs.AsSpan(2, 2));
            int year = (yearMonthDay >> 11) + 2004;
            int month = yearMonthDay % 2048 / 100;
            int day = yearMonthDay % 2048 % 100;
            int hour = hourMinute / 60;
            int minute = hourMinute % 60;
            return new DateTime(year, month, day, hour, minute, 0);
        }
        var ymd = Endian.ToUInt32(bs.AsSpan(0, 4));
        int y = (int)(ymd / 10000);
        int m = (int)(ymd % 10000 / 100);
        int d = (int)(ymd % 100);
        return new DateTime(y, m, d, 15, 0, 0);
    }

    /// <summary>
    /// 解码 K 线响应（对应 Go kline.Decode）。
    /// 价格为厘级差值累加：线上先累加整数厘差值再转元，避免累计浮点误差。
    /// </summary>
    public static KlineResp Decode(byte[] bs, KlineCache c)
    {
        if (bs.Length < 2)
        {
            throw new InvalidDataException("数据长度不足");
        }
        var resp = new KlineResp
        {
            Count = Endian.ToUInt16(bs.AsSpan(0, 2)),
        };
        var d = new WireDecoder(bs[2..]);
        int minRecord = 16; // 日期、四个变长价格、量和额
        if (c.IsIndex)
        {
            minRecord += 4;
        }
        if (resp.Count > (bs.Length - 2) / minRecord)
        {
            throw new EndOfStreamException("数据不足");
        }

        long last = 0; // 线上的整数厘差值先累加，再转换为元
        for (int i = 0; i < resp.Count; i++)
        {
            var date = d.Take(4);
            if (!d.Ok)
            {
                throw new InvalidDataException($"K线记录 {i}: 数据不足");
            }
            var k = new Kline { Time = GetTime(date, c.Type) };
            var open = d.Number();
            var closePrice = d.Number();
            var high = d.Number();
            var low = d.Number();

            k.Last = last / 1000.0;
            k.Open = (open + last) / 1000.0;
            k.Close = (last + open + closePrice) / 1000.0;
            k.High = (open + last + high) / 1000.0;
            k.Low = (open + last + low) / 1000.0;
            last = last + open + closePrice;

            // 分钟周期 wire 值需除以 100，日线等不需要（Go 源码实测注释）
            var wire = (long)BitConverter.UInt32BitsToSingle(d.UInt32());
            k.Volume = c.StandardKlineVolume(wire, c.Type);
            k.WireVolume = wire;
            k.Amount = Endian.ToFloat32(d.Take(4));

            if (c.IsIndex)
            {
                // 指数多带两个 uint16 涨跌家数
                k.UpCount = d.UInt16();
                k.DownCount = d.UInt16();
            }

            if (!d.Ok)
            {
                throw new InvalidDataException($"K线记录 {i}: 解码失败");
            }
            resp.List.Add(k);
        }

        // 午休时间修正（对应 Go FixKlineTime，仅国内默认时段适用）
        if (c.Code != "" && FixLunchTime())
        {
            FixKlineTime(resp.List);
        }
        return resp;
    }

    /// <summary>
    /// 修复盘内下午(13~15点)拉取数据时 11:30 的时间变成 13:00（对应 Go FixKlineTime）。
    /// </summary>
    public static void FixKlineTime(List<Kline> ks)
    {
        if (ks.Count == 0)
        {
            return;
        }
        var now = DateTime.Now;
        var node1 = new DateTime(now.Year, now.Month, now.Day, 13, 0, 0);
        var node2 = new DateTime(now.Year, now.Month, now.Day, 15, 0, 0);
        var lastTime = ks[^1].Time;
        if (lastTime < node1 || lastTime > node2)
        {
            return;
        }
        int start = ks.Count >= 120 ? ks.Count - 120 : 0;
        for (int i = start; i < ks.Count; i++)
        {
            if (ks[i].Time == node1)
            {
                ks[i].Time = new DateTime(now.Year, now.Month, now.Day, 11, 30, 0);
            }
        }
    }

    /// <summary>午休修正是否适用（标准协议分钟报文不带分钟钟面时适用，先按国内市场处理）</summary>
    private static bool FixLunchTime() => true;
}
