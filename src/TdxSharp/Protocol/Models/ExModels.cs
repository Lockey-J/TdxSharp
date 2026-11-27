using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>扩展行情协议常量（对应 Go model_ex.go，7727 端口）</summary>
public static class ExConsts
{
    public const ushort TypeExSetup = 0x2454;      // 扩展行情握手
    public const ushort TypeExMarkets = 0x23F4;    // 市场代码表
    public const ushort TypeExCount = 0x23F0;      // 品种数量
    public const ushort TypeExInstrument = 0x23F5; // 品种(代码)列表
    public const ushort TypeExQuote = 0x23FA;      // 单品种五档行情
    public const ushort TypeExQuoteList = 0x2400;  // 批量行情列表
    public const ushort TypeExBars = 0x23FF;       // K线
    public const ushort TypeExMinute = 0x240B;     // 当日分时
    public const ushort TypeExHistMinute = 0x240C; // 历史分时
    public const ushort TypeExTrade = 0x23FC;      // 分笔成交
    public const ushort TypeExHistTrade = 0x2406;  // 历史分笔成交
    public const ushort TypeExBarsRange = 0x240D;  // 历史K线区间

    /// <summary>扩展行情请求帧头前缀（标准为 0x0C）</summary>
    public const byte ExPrefix = 0x01;
}

/// <summary>扩展市场（对应 Go ExMarket）</summary>
public class ExMarket
{
    public ushort Market { get; set; }
    public byte Category { get; set; }
    public string Name { get; set; } = "";
    public string ShortName { get; set; } = "";
}

/// <summary>扩展品种（对应 Go ExInstrument）</summary>
public class ExInstrument
{
    public byte Category { get; set; }
    public byte Market { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Desc { get; set; } = "";
}

/// <summary>扩展单品种五档行情（价格均为原始浮点值，原币种/报价单位）</summary>
public class ExQuote
{
    public byte Market { get; set; }
    public string Code { get; set; } = "";
    public double PreClose { get; set; }  // 昨收/昨结
    public double Open { get; set; }
    public double High { get; set; }
    public double Low { get; set; }
    public double Price { get; set; }     // 最新价
    public uint KaiCang { get; set; }     // 开仓
    public uint ZongLiang { get; set; }   // 总量
    public uint XianLiang { get; set; }   // 现量
    public uint NeiPan { get; set; }      // 内盘
    public uint WaiPan { get; set; }      // 外盘
    public uint ChiCang { get; set; }     // 持仓
    public double[] Bid { get; } = new double[5];
    public uint[] BidVol { get; } = new uint[5];
    public double[] Ask { get; } = new double[5];
    public uint[] AskVol { get; } = new uint[5];
}

/// <summary>扩展 K 线一根（对应 Go ExKline）</summary>
public class ExKline
{
    public string Datetime { get; set; } = "";
    public double Open { get; set; }
    public double High { get; set; }
    public double Low { get; set; }
    public double Close { get; set; }
    public uint Position { get; set; } // 原始整数值，期货为持仓
    public uint Trade { get; set; }    // 成交量
    public double Price { get; set; }  // 结算价
    public double Amount { get; set; } // Position 字节按 float32 重解释（港美股周期 4 为成交额）
}

/// <summary>扩展分时一笔（对应 Go ExMinuteTick）</summary>
public class ExMinuteTick
{
    public int Hour { get; set; }
    public int Minute { get; set; }
    public double Price { get; set; }
    public double AvgPrice { get; set; }
    public uint Volume { get; set; }
    public uint OpenInterest { get; set; }
}

/// <summary>扩展分笔成交一笔（对应 Go ExTradeTick）</summary>
public class ExTradeTick
{
    public int Hour { get; set; }
    public int Minute { get; set; }
    public int Second { get; set; }
    /// <summary>原始整数价格，尺度未确认；不可直接当作元值或自行除以 100/1000</summary>
    public uint Price { get; set; }
    public uint Volume { get; set; }
    public int ZengCang { get; set; }  // 增仓
    public ushort Nature { get; set; }
    /// <summary>1=买 -1=卖 0=中性（简化判断，分市场成交性质待接 market 规则）</summary>
    public int Direction { get; set; }
    public string NatureName { get; set; } = "";
}

/// <summary>扩展历史 K 线区间一根（对应 Go ExRangeKline）</summary>
public class ExRangeKline
{
    public string Datetime { get; set; } = "";
    public double Open { get; set; }
    public double High { get; set; }
    public double Low { get; set; }
    public double Close { get; set; }
    public uint Position { get; set; } // 港美股按 float32 解释为成交额，期货为持仓
    public uint Trade { get; set; }
    public double SettlementPrice { get; set; }
}

/// <summary>小端游标读取器（对应 Go exReader）</summary>
public class ExReader
{
    private readonly byte[] _b;
    private int _p;

    public ExReader(byte[] b, int p = 0)
    {
        _b = b;
        _p = p;
    }

    public int Pos
    {
        get => _p;
        set => _p = value;
    }

    public int Remain => _b.Length - _p;

    public byte U8() => _b[_p++];

    public ushort U16()
    {
        var v = BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(_p, 2));
        _p += 2;
        return v;
    }

    public uint U32()
    {
        var v = BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(_p, 4));
        _p += 4;
        return v;
    }

    public int I32() => (int)U32();

    public double F32()
    {
        var v = BitConverter.UInt32BitsToSingle(
            BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(_p, 4)));
        _p += 4;
        return v;
    }

    public byte[] Bytes(int n)
    {
        var v = _b[_p..(_p + n)];
        _p += n;
        return v;
    }

    public void Skip(int n) => _p += n;
}

public static class ExMessage
{
    /// <summary>构造扩展行情请求帧（前缀 0x01）</summary>
    private static Frame ExFrame(ushort type, byte[]? data, byte control = Message.Control01) =>
        new(type, data, control, ExConsts.ExPrefix);

    /// <summary>代码 9 字节 null 填充</summary>
    private static void PutCode(byte[] dst, int offset, string code)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(code);
        Array.Copy(bytes, 0, dst, offset, Math.Min(bytes.Length, 9));
    }

    /// <summary>GBK 字段取首个 NUL 前（对应 Go decodeGBKName/cutAtNull 组合）</summary>
    private static string GbkName(byte[] b)
    {
        int i = Array.IndexOf(b, (byte)0);
        return Endian.GbkToUtf8(i >= 0 ? b[..i] : b);
    }

    /// <summary>ASCII 字段取首个 NUL 前</summary>
    private static string AsciiName(byte[] b)
    {
        int i = Array.IndexOf(b, (byte)0);
        return System.Text.Encoding.ASCII.GetString(i >= 0 ? b[..i] : b);
    }

    // ---------- Setup ----------

    /// <summary>握手帧（响应忽略，对应 Go FrameSetup，数据体 80 字节）</summary>
    public static Frame FrameSetup()
    {
        var data = new byte[80];
        for (int i = 0; i < 8; i++)
        {
            Array.Copy(
                new byte[] { 0x1f, 0x32, 0xc6, 0xe5, 0xd5, 0x3d, 0xfb, 0x41 },
                0, data, i * 8, 8);
        }
        Array.Copy(
            new byte[]
            {
                0xcc, 0xe1, 0x6d, 0xff, 0xd5, 0xba, 0x3f, 0xb8,
                0xcb, 0xc5, 0x7a, 0x05, 0x4f, 0x77, 0x48, 0xea,
            },
            0, data, 64, 16);
        return ExFrame(ExConsts.TypeExSetup, data);
    }

    // ---------- 市场 ----------

    public static Frame FrameMarkets() => ExFrame(ExConsts.TypeExMarkets, null);

    /// <summary>解析市场代码表（每项 64 字节）</summary>
    public static List<ExMarket> DecodeMarkets(byte[] bs)
    {
        if (bs.Length < 2)
        {
            throw new EndOfStreamException("数据不足");
        }
        var r = new ExReader(bs, 2);
        int cnt = Endian.ToUInt16(bs.AsSpan(0, 2));
        if (cnt > r.Remain / 64)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExMarket>(cnt);
        for (int i = 0; i < cnt; i++)
        {
            var category = r.U8();
            var name = GbkName(r.Bytes(32));
            var market = r.U8();
            var shortName = GbkName(r.Bytes(2));
            r.Skip(28);
            if (category == 0 && market == 0)
            {
                continue;
            }
            output.Add(new ExMarket { Market = market, Category = category, Name = name, ShortName = shortName });
        }
        return output;
    }

    // ---------- 品种数量 ----------

    public static Frame FrameCount() => ExFrame(ExConsts.TypeExCount, null);

    /// <summary>解析品种数量（取 [19:23]）</summary>
    public static int DecodeCount(byte[] bs)
    {
        if (bs.Length < 23)
        {
            throw new EndOfStreamException("数据不足");
        }
        return (int)Endian.ToUInt32(bs.AsSpan(19, 4));
    }

    // ---------- 品种列表 ----------

    /// <summary>品种列表请求（分页）</summary>
    public static Frame FrameInstrument(uint start, ushort count)
    {
        var data = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), start);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), count);
        return ExFrame(ExConsts.TypeExInstrument, data);
    }

    /// <summary>解析品种列表。每项占 64 字节（仅前 40 字节有效）</summary>
    public static List<ExInstrument> DecodeInstrument(byte[] bs)
    {
        if (bs.Length < 6)
        {
            throw new EndOfStreamException("数据不足");
        }
        int count = Endian.ToUInt16(bs.AsSpan(4, 6 - 4));
        var r = new ExReader(bs, 6);
        if (count > r.Remain / 64)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExInstrument>(count);
        for (int i = 0; i < count; i++)
        {
            int begin = r.Pos;
            var category = r.U8();
            var market = r.U8();
            r.Skip(3);
            var code = AsciiName(r.Bytes(9));
            var name = GbkName(r.Bytes(17));
            var desc = GbkName(r.Bytes(9));
            r.Pos = begin + 64;
            output.Add(new ExInstrument { Category = category, Market = market, Code = code, Name = name, Desc = desc });
        }
        return output;
    }

    // ---------- 单品种五档 ----------

    public static Frame FrameQuote(byte market, string code)
    {
        var data = new byte[10];
        data[0] = market;
        PutCode(data, 1, code);
        return ExFrame(ExConsts.TypeExQuote, data);
    }

    /// <summary>解析单品种五档（最少 150 字节，头部 14 字节后为字段区）</summary>
    public static ExQuote DecodeQuote(byte[] bs)
    {
        if (bs.Length < 150)
        {
            throw new EndOfStreamException("数据不足");
        }
        var q = new ExQuote
        {
            Market = bs[0],
            Code = AsciiName(bs[1..10]),
        };
        var r = new ExReader(bs, 14); // 跳过 10(market+code) + 4
        q.PreClose = r.F32();
        q.Open = r.F32();
        q.High = r.F32();
        q.Low = r.F32();
        q.Price = r.F32();
        q.KaiCang = r.U32();
        r.Skip(4);
        q.ZongLiang = r.U32();
        q.XianLiang = r.U32();
        r.Skip(4);
        q.NeiPan = r.U32();
        q.WaiPan = r.U32();
        r.Skip(4);
        q.ChiCang = r.U32();
        for (int i = 0; i < 5; i++)
        {
            q.Bid[i] = r.F32();
        }
        for (int i = 0; i < 5; i++)
        {
            q.BidVol[i] = r.U32();
        }
        for (int i = 0; i < 5; i++)
        {
            q.Ask[i] = r.F32();
        }
        for (int i = 0; i < 5; i++)
        {
            q.AskVol[i] = r.U32();
        }
        return q;
    }

    // ---------- K线 ----------

    /// <summary>K 线请求。category 决定时间编码；data[12]=1 疑似复权标志</summary>
    public static Frame FrameBars(byte category, byte market, string code,
        ushort start, ushort count)
    {
        var data = new byte[20];
        data[0] = market;
        PutCode(data, 1, code);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10, 2), category);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), start);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18, 2), count);
        return ExFrame(ExConsts.TypeExBars, data);
    }

    /// <summary>解析 K 线（头部 18 字节 + 每根 32 字节）</summary>
    public static List<ExKline> DecodeBars(byte[] bs, byte category)
    {
        if (bs.Length < 20)
        {
            throw new EndOfStreamException("数据不足");
        }
        var r = new ExReader(bs, 18);
        int cnt = r.U16();
        if (cnt > r.Remain / 32)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExKline>(cnt);
        for (int i = 0; i < cnt; i++)
        {
            var dt = r.Bytes(4);
            var t = KlineMessage.GetTime(dt, category);
            int begin = r.Pos;
            var open = r.F32();
            var high = r.F32();
            var low = r.F32();
            var cls = r.F32();
            var amount = Endian.ToFloat32(bs.AsSpan(begin + 16, 4)); // 与 position 字节重叠
            var position = r.U32();
            var trade = r.U32();
            var price = r.F32();
            output.Add(new ExKline
            {
                Datetime = KlineTimeString(t, category),
                Open = open, High = high, Low = low, Close = cls,
                Position = position, Trade = trade, Price = price, Amount = amount,
            });
        }
        return output;
    }

    /// <summary>K 线时间格式化：日+周期 → 日期，日内 → 日期+时分（对应 Go KlineTime）</summary>
    private static string KlineTimeString(DateTime t, byte category) =>
        KlineType.IsIntraday(category)
            ? t.ToString("yyyy-MM-dd HH:mm")
            : t.ToString("yyyy-MM-dd");

    // ---------- 分时 ----------

    public static Frame FrameMinute(byte market, string code)
    {
        var data = new byte[10];
        data[0] = market;
        PutCode(data, 1, code);
        return ExFrame(ExConsts.TypeExMinute, data);
    }

    /// <summary>解析当日分时（头部 12 字节）</summary>
    public static List<ExMinuteTick> DecodeMinute(byte[] bs) => DecodeExMinute(bs, 12);

    public static Frame FrameHistMinute(byte market, string code, uint date)
    {
        var data = new byte[14];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), date);
        data[4] = market;
        PutCode(data, 5, code);
        return ExFrame(ExConsts.TypeExHistMinute, data);
    }

    /// <summary>解析历史分时（头部 20 字节）</summary>
    public static List<ExMinuteTick> DecodeHistMinute(byte[] bs) => DecodeExMinute(bs, 20);

    private static List<ExMinuteTick> DecodeExMinute(byte[] bs, int headerLen)
    {
        if (bs.Length < headerLen)
        {
            throw new EndOfStreamException("数据不足");
        }
        int num = Endian.ToUInt16(bs.AsSpan(headerLen - 2, 2));
        var r = new ExReader(bs, headerLen);
        if (num > r.Remain / 18)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExMinuteTick>(num);
        for (int i = 0; i < num; i++)
        {
            var raw = r.U16();
            var price = r.F32();
            var avg = r.F32();
            var vol = r.U32();
            var amt = r.U32();
            output.Add(new ExMinuteTick
            {
                Hour = raw / 60,
                Minute = raw % 60,
                Price = price,
                AvgPrice = avg,
                Volume = vol,
                OpenInterest = amt,
            });
        }
        return output;
    }

    // ---------- 分笔成交 ----------

    public static Frame FrameTrade(byte market, string code, ushort start, ushort count)
    {
        var data = new byte[16];
        data[0] = market;
        PutCode(data, 1, code);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(10, 4), start);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14, 2), count);
        return ExFrame(ExConsts.TypeExTrade, data);
    }

    public static Frame FrameHistTrade(byte market, string code, uint date,
        ushort start, ushort count)
    {
        var data = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), date);
        data[4] = market;
        PutCode(data, 5, code);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), start);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18, 2), count);
        return ExFrame(ExConsts.TypeExHistTrade, data);
    }

    /// <summary>解析分笔（当日头部 16 字节，历史同构）</summary>
    public static List<ExTradeTick> DecodeTrade(byte[] bs)
    {
        if (bs.Length < 16)
        {
            throw new EndOfStreamException("数据不足");
        }
        int num = Endian.ToUInt16(bs.AsSpan(14, 2));
        var r = new ExReader(bs, 16);
        if (num > r.Remain / 16)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExTradeTick>(num);
        for (int i = 0; i < num; i++)
        {
            var raw = r.U16();
            var price = r.U32();
            var volume = r.U32();
            var zengcang = r.I32();
            var direction = r.U16();
            int second = direction % 10000;
            if (second > 59)
            {
                second = 0;
            }
            // 分市场成交性质解码（Go market.TradeNatureOf）暂用简化规则：
            // 增仓>0 视为开仓买入，<0 视为平仓卖出，0 按量方向不定
            int dir = zengcang > 0 ? 1 : zengcang < 0 ? -1 : 0;
            output.Add(new ExTradeTick
            {
                Hour = raw / 60,
                Minute = raw % 60,
                Second = second,
                Price = price,
                Volume = volume,
                ZengCang = zengcang,
                Nature = direction,
                NatureName = "",
                Direction = dir,
            });
        }
        return output;
    }

    // ---------- 历史K线区间 ----------

    /// <summary>历史 K 线区间请求（category 固定 0x0007）</summary>
    public static Frame FrameBarsRange(byte market, string code, uint date, uint date2)
    {
        var data = new byte[20];
        data[0] = market;
        PutCode(data, 1, code);
        data[10] = 0x07;
        data[11] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), date);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), date2);
        return ExFrame(ExConsts.TypeExBarsRange, data);
    }

    /// <summary>解析历史 K 线区间（头部 12 字节 + 每根 32 字节）</summary>
    public static List<ExRangeKline> DecodeBarsRange(byte[] bs)
    {
        if (bs.Length < 14)
        {
            throw new EndOfStreamException("数据不足");
        }
        var r = new ExReader(bs, 12);
        int cnt = r.U16();
        if (cnt > r.Remain / 32)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<ExRangeKline>(cnt);
        for (int i = 0; i < cnt; i++)
        {
            int d1 = r.U16();
            int d2 = r.U16();
            var open = r.F32();
            var high = r.F32();
            var low = r.F32();
            var cls = r.F32();
            var position = r.U32();
            var trade = r.U32();
            var settle = r.F32();
            int year = d1 / 2048 + 2004;
            int month = d1 % 2048 / 100;
            int day = d1 % 2048 % 100;
            int hour = d2 / 60;
            int minute = d2 % 60;
            output.Add(new ExRangeKline
            {
                Datetime = $"{year:D4}-{month:D2}-{day:D2} {hour:D2}:{minute:D2}",
                Open = open, High = high, Low = low, Close = cls,
                Position = position, Trade = trade, SettlementPrice = settle,
            });
        }
        return output;
    }
}
