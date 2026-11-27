using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>股本变迁类别（对应 Go model_gbbq.go 头部注释的官方映射）</summary>
public static class GbbqCategory
{
    public const int XrxD = 1;             // 除权除息
    public const int SongPeiGuShangShi = 2;   // 送配股上市
    public const int FeiLiuTongShangShi = 3;  // 非流通股上市
    public const int WeiZhiBianDong = 4;      // 未知股本变动
    public const int GuBenBianHua = 5;        // 股本变化
    public const int ZengFaXinGu = 6;         // 增发新股
    public const int GuFenHuiGou = 7;         // 股份回购
    public const int ZengFaShangShi = 8;      // 增发新股上市
    public const int ZhuanPeiShangShi = 9;    // 转配股上市
    public const int KeZhuanZhaiShangShi = 10; // 可转债上市
    public const int KuoSuoGu = 11;           // 扩缩股
    public const int FeiLiuTongSuoGu = 12;    // 非流通股缩股
    public const int SongRenGouQuanZheng = 13; // 送认购权证
    public const int SongRenGuQuanZheng = 14;  // 送认沽权证
}

/// <summary>股本变迁条目（对应 Go: protocol/model_gbbq.go 的 Gbbq）</summary>
public class Gbbq
{
    /// <summary>例 sh600000</summary>
    public string Code { get; set; } = "";

    /// <summary>时间（15:00）</summary>
    public DateTime Time { get; set; }

    /// <summary>类别，见 GbbqCategory</summary>
    public int Category { get; set; }

    public double C1 { get; set; }
    public double C2 { get; set; }
    public double C3 { get; set; }
    public double C4 { get; set; }

    /// <summary>是否股本类事件（2,3,5,7,8,9,10）</summary>
    public bool IsEquity() => Category is 2 or 3 or 5 or 7 or 8 or 9 or 10;

    /// <summary>是否除权除息事件（category=1）</summary>
    public bool IsXRXD() => Category == GbbqCategory.XrxD;

    /// <summary>转为股本事件（流通/总股本，单位股）</summary>
    public Equity Equity() => new()
    {
        Category = Category,
        Code = Code,
        Time = Time,
        Float = (long)C3,
        Total = (long)C4,
    };

    /// <summary>转为除权除息事件（保留 2 位小数）</summary>
    public XrxD XrxD() => new()
    {
        Code = Code,
        Time = Time,
        Fenhong = Round2(C1),
        Peigujia = Round2(C2),
        Songzhuangu = Round2(C3),
        Peigu = Round2(C4),
    };

    private static double Round2(double v) => Math.Round(v * 100) / 100;

    public override string ToString() => $"{Code} {Time:yyyy-MM-dd} 类别{Category} [{C1},{C2},{C3},{C4}]";
}

/// <summary>股本变迁响应（对应 Go: GbbqResp）</summary>
public class GbbqResp
{
    public ushort Count { get; set; }

    public List<Gbbq> List { get; set; } = new();
}

/// <summary>股本事件（对应 Go: Equity）</summary>
public class Equity
{
    /// <summary>类别 2,3,5,7,8,9,10</summary>
    public int Category { get; set; }

    /// <summary>例 sh600000</summary>
    public string Code { get; set; } = "";

    /// <summary>时间</summary>
    public DateTime Time { get; set; }

    /// <summary>流通股本，单位股</summary>
    public long Float { get; set; }

    /// <summary>总股本，单位股</summary>
    public long Total { get; set; }

    /// <summary>换手率，传入股（通达信获取的一般是手，注意换算）</summary>
    public double Turnover(long volume) => (double)volume / Float * 100;
}

/// <summary>
/// 除权除息事件（对应 Go: XRXD）。
/// 除权 ex-rights，除息 ex-dividend。
/// </summary>
public class XrxD
{
    /// <summary>例 sh600000</summary>
    public string Code { get; set; } = "";

    /// <summary>时间</summary>
    public DateTime Time { get; set; }

    /// <summary>分红，10 股分 n 元</summary>
    public double Fenhong { get; set; }

    /// <summary>配股价，元/股</summary>
    public double Peigujia { get; set; }

    /// <summary>送转股</summary>
    public double Songzhuangu { get; set; }

    /// <summary>配股</summary>
    public double Peigu { get; set; }

    /// <summary>
    /// 计算除权除息参考价，p 与返回值均为元；10 元、10 股分 5 元得到 9.5 元。
    /// </summary>
    public double Pre(double p)
    {
        double numerator = (p * 10 - Fenhong) + (Peigu * Peigujia);
        double denominator = 10 + Songzhuangu + Peigu;
        return denominator == 0 ? p : numerator / denominator;
    }

    /// <summary>
    /// 单个除权除息事件(category=1)的仿射系数（对应 Go mc）：
    /// m = (10 + 送转 + 配股) / 10 乘法因子；c = (分红 − 配股*配股价) / 10 每股净现金流出。
    /// 标准除权参考价(减法口径)与 Pre 等价: P_adj = (P − c) / m。
    /// </summary>
    public (double M, double C) Mc()
    {
        var m = (10 + Songzhuangu + Peigu) / 10;
        var c = (Fenhong - Peigu * Peigujia) / 10;
        if (m == 0)
        {
            m = 1;
        }
        return (m, c);
    }
}

/// <summary>除权除息事件列表（对应 Go: XRXDs）</summary>
public static class XrxDs
{
    /// <summary>
    /// 把全部事件挂到每根 K 线上，供 Factors() 按"日期位置"复合。
    /// ks 与事件都会按时间升序排序（对应 Go XRXDs.Pre）。
    /// </summary>
    public static List<PreKline> Pre(List<XrxD> xs, List<Kline> ks)
    {
        xs.Sort((a, b) => a.Time.CompareTo(b.Time));
        ks.Sort((a, b) => a.Time.CompareTo(b.Time));
        return ks.Select(k => new PreKline(k, xs)).ToList();
    }
}

/// <summary>挂接复权事件的 K 线（对应 Go: PreKline；各 PreKline 共享同一事件切片）</summary>
public class PreKline
{
    public Kline Kline { get; }
    public List<XrxD> Events { get; }

    public PreKline(Kline kline, List<XrxD> events)
    {
        Kline = kline;
        Events = events;
    }
}

/// <summary>
/// 仿射复权系数（对应 Go: Factor）：price_adj = round_half_up(Mul*price_raw + Add)。
/// </summary>
public class Factor
{
    /// <summary>日期</summary>
    public DateTime Time { get; set; }

    /// <summary>昨收价，元</summary>
    public double Last { get; set; }

    /// <summary>前复权乘法因子 A</summary>
    public double QfqMul { get; set; }

    /// <summary>前复权加法偏移 B，单位元</summary>
    public double QfqAdd { get; set; }

    /// <summary>后复权乘法因子</summary>
    public double HfqMul { get; set; }

    /// <summary>后复权加法偏移，单位元</summary>
    public double HfqAdd { get; set; }

    /// <summary>前复权价；raw 与返回值均为元，结果四舍五入（逢五进一）到分</summary>
    public double QfqPrice(double raw) => RoundHalfUpYuan(QfqMul * raw + QfqAdd);

    /// <summary>后复权价；raw 与返回值均为元，结果四舍五入（逢五进一）到分</summary>
    public double HfqPrice(double raw) => RoundHalfUpYuan(HfqMul * raw + HfqAdd);

    /// <summary>通达信用四舍五入（非银行家舍入），逢五进一</summary>
    internal static double RoundHalfUpYuan(double yuan) => Math.Round(yuan * 100) / 100;
}

public static class GbbqMessage
{
    /// <summary>股本变迁请求帧（对应 Go gbbq.Frame）：0x01,0x00 + 市场号 + 代码</summary>
    public static Frame Frame(string code)
    {
        var i = Market.ParseInstrument(code);
        var data = new List<byte> { 0x01, 0x00, MinuteMessage.StandardMarketId(i.Exchange) };
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        return new Frame(Consts.TypeGbbq, data.ToArray(), Message.Control01);
    }

    /// <summary>解码股本变迁响应（对应 Go gbbq.Decode，每条 29 字节 = 13 头 + 16 数据体）</summary>
    public static GbbqResp Decode(byte[] bs)
    {
        if (bs.Length < 11)
        {
            throw new InvalidDataException("数据长度不足");
        }
        var count = Endian.ToUInt16(bs.AsSpan(9, 2));
        if (bs.Length - 11 < count * 29)
        {
            throw new EndOfStreamException("数据不足");
        }
        var resp = new GbbqResp { Count = count };
        int offset = 11;
        for (int i = 0; i < count; i++)
        {
            var g = new Gbbq
            {
                Code = ((Exchange)bs[offset]).Abbr() +
                       System.Text.Encoding.ASCII.GetString(bs, offset + 1, 6),
                // 条目布局：[0]市场 [1-7]代码 [8-12]日期yyyymmdd [12]类别 [13-29]数据体
                Time = KlineMessage.GetTime(bs[(offset + 8)..(offset + 12)].ToArray(), 100),
                Category = bs[offset + 12],
            };
            int body = offset + 13;
            switch (g.Category)
            {
                case GbbqCategory.XrxD:
                    // fenhong, peigujia, songzhuangu, peigu = 4 × float32
                    g.C1 = Endian.ToFloat32(bs.AsSpan(body, 4));
                    g.C2 = Endian.ToFloat32(bs.AsSpan(body + 4, 4));
                    g.C3 = Endian.ToFloat32(bs.AsSpan(body + 8, 4));
                    g.C4 = Endian.ToFloat32(bs.AsSpan(body + 12, 4));
                    break;
                case GbbqCategory.KuoSuoGu or GbbqCategory.FeiLiuTongSuoGu:
                    // 第 3 个字段为缩股比例
                    g.C3 = Endian.ToFloat32(bs.AsSpan(body + 8, 4));
                    break;
                case GbbqCategory.SongRenGouQuanZheng or GbbqCategory.SongRenGuQuanZheng:
                    // 行权价, _, 份数, _
                    g.C1 = Endian.ToFloat32(bs.AsSpan(body, 4));
                    g.C3 = Endian.ToFloat32(bs.AsSpan(body + 8, 4));
                    break;
                default:
                    // 盘前流通/前总股本/盘后流通/后总股本 = 4 × uint32(float32) × 1e4（万股 → 股）
                    g.C1 = Endian.ToFloat32(bs.AsSpan(body, 4)) * 1e4;
                    g.C2 = Endian.ToFloat32(bs.AsSpan(body + 4, 4)) * 1e4;
                    g.C3 = Endian.ToFloat32(bs.AsSpan(body + 8, 4)) * 1e4;
                    g.C4 = Endian.ToFloat32(bs.AsSpan(body + 12, 4)) * 1e4;
                    break;
            }
            resp.List.Add(g);
            offset += 29;
        }
        return resp;
    }
}

public static class FactorCalculator
{
    /// <summary>
    /// 计算每个交易日的仿射复权系数（对应 Go PreKlines.Factors）。
    ///
    /// QFQ(前复权)：锚定最新交易日 A=1,B=0，自今向过去回溯，遇 ex-day：
    /// A ← A / m；B ← B − A_new * c。
    /// HFQ(后复权)：锚定最早交易日 (A0,B0)，hfq = (qfq − B0) / A0。
    ///
    /// 关键规则：
    /// 1. 事件按【日期位置】施加，不依赖 ex-day 是否命中交易日——停牌缺口内的多个事件都会复合；
    /// 2. 必须丢弃 ex-day 严格晚于最新交易日的事件（已公告未生效的分红），
    ///    否则最新日 B≠0，整条历史被平移一个未发生的分红额。
    /// </summary>
    public static List<Factor> Factors(List<PreKline> ks)
    {
        if (ks.Count == 0)
        {
            return new List<Factor>();
        }
        ks.Sort((a, b) => a.Kline.Time.CompareTo(b.Kline.Time));

        // 收集全部 ex-day 事件（各 PreKline 共享同一事件列表）
        var src = ks[0].Events;
        var latest = ks[^1].Kline.Time;
        var evs = new List<(DateTime T, double M, double C)>(src.Count);
        foreach (var x in src)
        {
            if (x.Time > latest)
            {
                continue; // 未来 ex-day（已公告未生效），不施加
            }
            var (m, c) = x.Mc();
            evs.Add((x.Time, m, c));
        }
        evs.Sort((a, b) => a.T.CompareTo(b.T));

        var ls = new List<Factor>(ks.Count);

        // QFQ：自今向过去，写入每个交易日系数前，复合所有 exday 严格晚于该交易日的未施加事件
        double a = 1.0, b = 0.0;
        int ei = evs.Count - 1;
        for (int i = ks.Count - 1; i >= 0; i--)
        {
            var k = ks[i];
            while (ei >= 0 && evs[ei].T > k.Kline.Time)
            {
                var (m, c) = (evs[ei].M, evs[ei].C);
                a = a / m;
                b = b - a * c;
                ei--;
            }
            ls.Add(new Factor
            {
                Time = k.Kline.Time,
                Last = k.Kline.Last,
                QfqMul = a,
                QfqAdd = b,
            });
        }
        ls.Reverse(); // 自今向过去回溯，恢复为时间升序

        // HFQ：由最早交易日的 QFQ 系数 (a0,b0) 锚定：hfq = (a/a0)*raw + (b-b0)/a0
        double a0 = ls[0].QfqMul, b0 = ls[0].QfqAdd;
        foreach (var f in ls)
        {
            if (a0 != 0)
            {
                f.HfqMul = f.QfqMul / a0;
                f.HfqAdd = (f.QfqAdd - b0) / a0;
            }
            else
            {
                f.HfqMul = 1;
                f.HfqAdd = 0;
            }
        }
        return ls;
    }

    /// <summary>
    /// 用前复权因子按日期对齐，把不复权日线整段转为前复权日线（对应 Go ApplyQFQ）。
    /// OHLC 与昨收均复权（四舍五入到分，对齐通达信桌面端），成交量/额不变。返回新列表。
    /// </summary>
    public static List<Kline> ApplyQfq(List<Kline> ks, List<Factor> fs) => ApplyFq(ks, fs, true);

    /// <summary>用后复权因子把不复权日线整段转为后复权日线（对应 Go ApplyHFQ）</summary>
    public static List<Kline> ApplyHfq(List<Kline> ks, List<Factor> fs) => ApplyFq(ks, fs, false);

    private static List<Kline> ApplyFq(List<Kline> ks, List<Factor> fs, bool qfq)
    {
        var fm = new Dictionary<DateTime, Factor>();
        foreach (var f in fs)
        {
            fm[f.Time.Date] = f;
        }
        var output = new List<Kline>(ks.Count);
        foreach (var k in ks)
        {
            var nk = new Kline
            {
                Last = k.Last, Open = k.Open, High = k.High, Low = k.Low, Close = k.Close,
                Order = k.Order, Volume = k.Volume, Amount = k.Amount, Time = k.Time,
                UpCount = k.UpCount, DownCount = k.DownCount, WireVolume = k.WireVolume,
            };
            if (fm.TryGetValue(k.Time.Date, out var f))
            {
                double Price(double raw) => qfq ? f.QfqPrice(raw) : f.HfqPrice(raw);
                nk.Last = Price(k.Last);
                nk.Open = Price(k.Open);
                nk.High = Price(k.High);
                nk.Low = Price(k.Low);
                nk.Close = Price(k.Close);
            }
            output.Add(nk);
        }
        return output;
    }
}
