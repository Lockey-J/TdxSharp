using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>五档行情（对应 Go: protocol/model_quote.go 的 Quote）</summary>
public class Quote
{
    /// <summary>市场</summary>
    public Exchange Exchange { get; set; }

    /// <summary>股票代码（6 个 ASCII 字符）</summary>
    public string Code { get; set; } = "";

    /// <summary>活跃度</summary>
    public ushort Active1 { get; set; }

    /// <summary>内嵌 K 线快照（时间取当前，昨收盘可能有偏差）</summary>
    public Kline Kline { get; set; } = new();

    /// <summary>服务器时间原始值</summary>
    public string ServerTime { get; set; } = "";

    public int Reserved0 { get; set; }
    public int Reserved1 { get; set; }

    /// <summary>现量（当前成交量）</summary>
    public int Intuition { get; set; }

    /// <summary>内盘</summary>
    public int InsideDish { get; set; }

    /// <summary>外盘</summary>
    public int OuterDisc { get; set; }

    public int Reserved2 { get; set; }
    public int Reserved3 { get; set; }

    /// <summary>5 档买盘（买1-5）</summary>
    public PriceLevels BuyLevel { get; } = new();

    /// <summary>5 档卖盘（卖1-5）</summary>
    public PriceLevels SellLevel { get; } = new();

    public ushort Reserved4 { get; set; }
    public int Reserved5 { get; set; }
    public int Reserved6 { get; set; }
    public int Reserved7 { get; set; }
    public int Reserved8 { get; set; }
    public ushort Reserved9 { get; set; }

    /// <summary>涨速（多为 0）</summary>
    public double Rate { get; set; }

    /// <summary>活跃度</summary>
    public ushort Active2 { get; set; }

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Market.Abbr(Exchange) + Code);
        sb.AppendLine(Kline.ToString());
        sb.AppendLine($"现量：{Intuition},  内盘：{InsideDish}, 外盘：{OuterDisc}");
        sb.Append(SellLevel);
        sb.Append(BuyLevel);
        return sb.ToString();
    }
}

/// <summary>报价响应列表（对应 Go: QuotesResp）</summary>
public class QuotesResp : List<Quote>
{
}

public static class QuoteMessage
{
    /// <summary>
    /// 行情请求帧（对应 Go quote.Frame）：
    /// 固定 8 字节头 + 数量(2) + 每品种(市场号 1 + 代码 6)。
    /// </summary>
    public static Frame Quote(params string[] codes)
    {
        var data = new List<byte>
        {
            0x05, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        };
        data.AddRange(Endian.GetBytes((ushort)codes.Length));
        foreach (var v in codes)
        {
            var (exchange, code, _) = Parse(v);
            data.Add((byte)exchange);
            data.AddRange(System.Text.Encoding.ASCII.GetBytes(code));
        }
        return new Frame(Consts.TypeQuote, data.ToArray(), Message.Control01);
    }

    private static (Exchange Exchange, string Code, int _) Parse(string v)
    {
        var i = Market.ParseInstrument(v);
        // 市场号映射：沪/深/北走标准市场号
        var marketId = i.Exchange switch
        {
            Exchange.SH => (byte)Market.MarketSH,
            Exchange.SZ => (byte)Market.MarketSZ,
            Exchange.BJ => (byte)Market.MarketBJ,
            _ => throw new FormatException($"报价暂不支持市场: {i.Exchange}"),
        };
        return ((Exchange)marketId, i.Code, 0);
    }

    /// <summary>解码报价响应（对应 Go quote.Decode，畸形数据返回错误）</summary>
    public static QuotesResp DecodeQuote(byte[] bs)
    {
        var d = new WireDecoder(bs);
        d.Take(2); // 响应前缀
        var number = d.UInt16();
        if (!d.Ok)
        {
            throw new InvalidDataException("数据不足", d.Error!);
        }
        var resp = new QuotesResp();
        for (int i = 0; i < number; i++)
        {
            var prefix = d.Take(9);
            if (!d.Ok)
            {
                throw new InvalidDataException($"报价记录 {i}: 数据不足");
            }
            var sec = new Quote
            {
                Exchange = (Exchange)prefix[0],
                Code = Endian.GbkToUtf8(prefix[1..7]),
                Active1 = Endian.ToUInt16(prefix.AsSpan(7, 2)),
            };
            var closePrice = (long)d.Number();
            var k = new Kline
            {
                Time = DateTime.Now,
                Close = closePrice / 100.0,
                Last = (closePrice + d.Number()) / 100.0,
                Open = (closePrice + d.Number()) / 100.0,
                High = (closePrice + d.Number()) / 100.0,
                Low = (closePrice + d.Number()) / 100.0,
            };
            sec.Kline = k;
            sec.Reserved0 = d.Number();
            sec.ServerTime = sec.Reserved0.ToString();
            sec.Reserved1 = d.Number();
            k.Volume = d.Number();
            sec.Intuition = d.Number();
            k.Amount = Endian.ToFloat32(d.Take(4));
            sec.InsideDish = d.Number();
            sec.OuterDisc = d.Number();
            sec.Reserved2 = d.Number();
            sec.Reserved3 = d.Number();
            for (int level = 0; level < 5; level++)
            {
                var buyPrice = (closePrice + d.Number()) / 100.0;
                var sellPrice = (closePrice + d.Number()) / 100.0;
                sec.BuyLevel[level] = new PriceLevel { Buy = true, Price = buyPrice, Number = d.Number() };
                sec.SellLevel[level] = new PriceLevel { Price = sellPrice, Number = d.Number() };
            }
            sec.Reserved4 = d.UInt16();
            sec.Reserved5 = d.Number();
            sec.Reserved6 = d.Number();
            sec.Reserved7 = d.Number();
            sec.Reserved8 = d.Number();
            sec.Reserved9 = d.UInt16();
            sec.Rate = sec.Reserved9 / 100.0;
            sec.Active2 = d.UInt16();
            if (!d.Ok)
            {
                throw new InvalidDataException($"报价记录 {i}: 解码失败", d.Error!);
            }
            // ETF 线上价格 ×1000 编码(厘级, 与 K 线解码 ÷1000 同一口径):
            // 统一 ÷100 解码对 ETF 会大 10 倍(实测 510300 快照 40.88, 日K 4.09,
            // 2026-12-08 全 ETF 样本一致)。只缩价格(昨收/现价/开高低/五档),
            // 量额口径与股票一致不动。
            if (Market.IsETF(Market.Abbr(sec.Exchange) + sec.Code))
            {
                // ÷10 后取整到小数点后 4 位: 消除浮点噪声(4.063000000000001),
                // 同时统一 ETF 价格精度口径
                k.Close = Math.Round(k.Close / 10, 4);
                k.Last = Math.Round(k.Last / 10, 4);
                k.Open = Math.Round(k.Open / 10, 4);
                k.High = Math.Round(k.High / 10, 4);
                k.Low = Math.Round(k.Low / 10, 4);
                for (int lv = 0; lv < 5; lv++)
                {
                    sec.BuyLevel[lv].Price = Math.Round(sec.BuyLevel[lv].Price / 10, 4);
                    sec.SellLevel[lv].Price = Math.Round(sec.SellLevel[lv].Price / 10, 4);
                }
            }
            resp.Add(sec);
        }
        return resp;
    }
}
