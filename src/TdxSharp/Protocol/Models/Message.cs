using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>连接响应（对应 Go: protocol/model_connect.go 的 ConnectResp）</summary>
public class ConnectResp
{
    /// <summary>服务器信息（GBK 解码后的文本）</summary>
    public string Info { get; set; } = "";
}

/// <summary>报文构建与解码入口（对应 Go: model_connect.go 中的 MConnect/MHeart 等单例）</summary>
public static class Message
{
    /// <summary>控制码 0x01（对应 Go Control01，含义未知但所有请求均为 01）</summary>
    public const byte Control01 = 0x01;

    /// <summary>建立连接请求帧（对应 Go connect.Frame）</summary>
    public static Frame Connect() => new(Consts.TypeConnect, new byte[] { 0x01 }, Control01);

    /// <summary>解码连接响应（前 68 字节含义未知，之后为 GBK 文本）</summary>
    public static ConnectResp DecodeConnect(byte[] bs)
    {
        if (bs.Length < 68)
        {
            throw new InvalidDataException("数据长度不足");
        }
        return new ConnectResp { Info = Endian.GbkToUtf8(bs[68..]) };
    }

    /// <summary>心跳请求帧（对应 Go heart.Frame）</summary>
    public static Frame Heart() => new(Consts.TypeHeart, null, Control01);

    /// <summary>获取股票数量请求帧（对应 Go count.Frame）</summary>
    /// <param name="exchange">交易所</param>
    public static Frame Count(Exchange exchange) => new(
        Consts.TypeCount,
        new byte[] { (byte)exchange, 0x00, 0x75, 0xC7, 0x33, 0x01 }, // 后 4 字节含义未知
        Control01);

    /// <summary>解码股票数量响应</summary>
    public static CountResp DecodeCount(byte[] bs)
    {
        if (bs.Length < 2)
        {
            throw new InvalidDataException("数据长度不足");
        }
        return new CountResp { Count = Endian.ToUInt16(bs.AsSpan(0, 2)) };
    }

    /// <summary>获取股票代码列表请求帧（对应 Go code.Frame）</summary>
    public static Frame Code(Exchange exchange, ushort start) => new(
        Consts.TypeCode,
        new byte[] { (byte)exchange, 0x00, (byte)start, (byte)(start >> 8) },
        Control01);

    /// <summary>解码股票代码列表响应（每条 29 字节）</summary>
    public static CodeResp DecodeCode(byte[] bs)
    {
        if (bs.Length < 2)
        {
            throw new InvalidDataException("数据长度不足");
        }
        var resp = new CodeResp
        {
            Count = Endian.ToUInt16(bs.AsSpan(0, 2)),
        };
        var body = bs[2..];
        if (body.Length < resp.Count * 29)
        {
            throw new EndOfStreamException("数据不足");
        }
        int offset = 0;
        for (int i = 0; i < resp.Count; i++)
        {
            resp.List.Add(new Code
            {
                Symbol = System.Text.Encoding.ASCII.GetString(body, offset, 6),
                Multiple = Endian.ToUInt16(body.AsSpan(offset + 6, 2)),
                Name = Endian.GbkToUtf8(body[(offset + 8)..(offset + 16)]),
                Decimal = (sbyte)body[offset + 20],
                LastPrice = BitConverter.UInt32BitsToSingle(
                    Endian.ToUInt32(body.AsSpan(offset + 21, 4))),
            });
            offset += 29;
        }
        return resp;
    }
}
