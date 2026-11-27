using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>分时图条目（对应 Go: protocol/model_minute.go 的 PriceNumber）</summary>
public class PriceNumber
{
    /// <summary>时间 "HH:mm"</summary>
    public string Time { get; set; } = "";

    /// <summary>分时价格，元（指数为点）；已按协议尺度换算</summary>
    public double Price { get; set; }

    /// <summary>原始数量槽位，标准指数分时为万元</summary>
    public int Number { get; set; }

    public override string ToString() => $"{Time} \t{Price:0.######} \t{Number}(手)";
}

/// <summary>分时响应（对应 Go: MinuteResp）</summary>
public class MinuteResp
{
    public ushort Count { get; set; }

    public List<PriceNumber> List { get; set; } = new();
}

public static class MinuteMessage
{
    /// <summary>分时请求帧（对应 Go minute.Frame）：市场号 + 0 + 代码 + 4 字节 0</summary>
    public static Frame Frame(string code)
    {
        var i = Market.ParseInstrument(code);
        var marketId = StandardMarketId(i.Exchange);
        var data = new List<byte> { marketId, 0x00 };
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        data.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00 });
        return new Frame(Consts.TypeMinute, data.ToArray(), Message.Control01);
    }

    /// <summary>标准市场 wire 市场号</summary>
    internal static byte StandardMarketId(Exchange ex) => ex switch
    {
        Exchange.SH => (byte)Market.MarketSH,
        Exchange.SZ => (byte)Market.MarketSZ,
        Exchange.BJ => (byte)Market.MarketBJ,
        _ => throw new FormatException($"暂不支持市场: {ex}"),
    };

    /// <summary>
    /// 解码分时响应（对应 Go minute.Decode）：每条 3 个变长数（价格厘、未知、数量）。
    /// 时间从 09:00 起每分钟一条，第 120 条（午休）跳过 2 小时。
    /// </summary>
    public static MinuteResp Decode(byte[] bs)
    {
        if (bs.Length < 6)
        {
            throw new InvalidDataException("数据长度不足");
        }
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

        var t = new TimeSpan(9, 0, 0);
        for (int i = 0; i < resp.Count; i++)
        {
            var price = d.Number() / 1000.0;
            d.Number(); // 未知字段
            var number = d.Number();
            if (!d.Ok)
            {
                throw new InvalidDataException("数据不足", d.Error!);
            }
            if (i == 120)
            {
                t = t.Add(TimeSpan.FromHours(2));
            }
            resp.List.Add(new PriceNumber
            {
                Time = ((DateTime.Today + t).AddMinutes(i)).ToString("HH:mm"),
                Price = price,
                Number = number,
            });
        }
        return resp;
    }
}
