using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>集合竞价条目（对应 Go: protocol/model_call_auction.go 的 CallAuction）</summary>
public class CallAuction
{
    /// <summary>时间（当日日期 + 时分秒）</summary>
    public DateTime Time { get; set; }

    /// <summary>集合竞价价格，元；保留源 float32 精度，不截断到厘</summary>
    public double Price { get; set; }

    /// <summary>匹配量</summary>
    public long Match { get; set; }

    /// <summary>未匹配量（已取绝对值，方向见 Flag）</summary>
    public long Unmatched { get; set; }

    /// <summary>1=未匹配量是买单（买盘排队），-1=未匹配量是卖单（卖盘排队）</summary>
    public sbyte Flag { get; set; }
}

/// <summary>集合竞价响应（对应 Go: CallAuctionResp）</summary>
public class CallAuctionResp
{
    public ushort Count { get; set; }

    public List<CallAuction> List { get; set; } = new();
}

public static class CallAuctionMessage
{
    /// <summary>集合竞价请求帧（对应 Go callAuction.Frame，代码后 20 字节固定）</summary>
    public static Frame Frame(string code)
    {
        var i = Market.ParseInstrument(code);
        var data = new List<byte> { MinuteMessage.StandardMarketId(i.Exchange), 0x00 };
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(i.Code));
        data.AddRange(new byte[]
        {
            0x00, 0x00, 0x00, 0x00,
            0x03, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0xF4, 0x01, 0x00, 0x00,
        });
        return new Frame(Consts.TypeCallAuction, data.ToArray(), Message.Control01);
    }

    /// <summary>
    /// 解码集合竞价响应（对应 Go callAuction.Decode，每条 16 字节）。
    /// 未匹配量为 4 字节有符号数：正值=买盘未匹配，负值=卖盘未匹配；
    /// 必须读完整 4 字节——只读低 2 字节会在量超 32767 时截断并可能翻转方向。
    /// </summary>
    public static CallAuctionResp Decode(byte[] bs)
    {
        if (bs.Length < 2)
        {
            throw new InvalidDataException("数据长度不足");
        }
        var count = Endian.ToUInt16(bs.AsSpan(0, 2));
        if (count > (bs.Length - 2) / 16)
        {
            throw new EndOfStreamException("数据不足");
        }
        var resp = new CallAuctionResp
        {
            Count = count,
        };
        var now = DateTime.Now;
        int offset = 2;
        for (int i = 0; i < count; i++)
        {
            var n = Endian.ToUInt16(bs.AsSpan(offset, 2));
            int hour = n / 60;
            int minute = n % 60;

            var a = new CallAuction
            {
                Price = Endian.ToFloat32(bs.AsSpan(offset + 2, 4)),
                Match = Endian.ToUInt32(bs.AsSpan(offset + 6, 4)),
                Unmatched = (int)Endian.ToUInt32(bs.AsSpan(offset + 10, 4)), // int32 有符号
                Flag = 1,
            };
            if (a.Unmatched < 0)
            {
                a.Flag = -1;
                a.Unmatched = -a.Unmatched;
            }
            int second = bs[offset + 15];
            a.Time = new DateTime(now.Year, now.Month, now.Day, hour, minute, second);
            resp.List.Add(a);
            offset += 16;
        }
        return resp;
    }
}
