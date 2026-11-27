using System.Buffers.Binary;

namespace TdxSharp.Protocol;

/// <summary>
/// 请求类型功能号（对应 Go: protocol/const.go）
/// </summary>
public static class Consts
{
    public const ushort TypeConnect = 0x000D;        // 建立连接
    public const ushort TypeHeart = 0x0004;          // 心跳
    public const ushort TypeGbbq = 0x000F;           // 除权除息
    public const ushort TypeCount = 0x044E;          // 获取股票数量
    public const ushort TypeCode = 0x0450;           // 获取股票代码
    public const ushort TypeQuote = 0x053E;          // 行情信息
    public const ushort TypeMinute = 0x051D;         // 分时数据
    public const ushort TypeCallAuction = 0x056A;    // 集合竞价
    public const ushort TypeTrade = 0x0FC5;          // 分时交易
    public const ushort TypeHistoryMinute = 0x0FB4;  // 历史分时数据
    public const ushort TypeHistoryTrade = 0x0FB5;   // 历史分时交易
    public const ushort TypeKline = 0x052D;          // K线图
}

/// <summary>盘口档位（对应 Go: protocol/types_price.go 的 PriceLevel）</summary>
public class PriceLevel
{
    /// <summary>true=买盘，false=卖盘</summary>
    public bool Buy { get; set; }

    /// <summary>档位报价，元（指数为点）</summary>
    public double Price { get; set; }

    /// <summary>量：想买卖的数量</summary>
    public int Number { get; set; }

    public override string ToString() =>
        $"{(Buy ? "买" : "卖")} {Price:0.######}元 {Number}";
}

/// <summary>五档盘口（对应 Go: protocol/types_price.go 的 PriceLevels）</summary>
public class PriceLevels
{
    public PriceLevel[] Levels { get; } = new PriceLevel[5];

    public PriceLevels()
    {
        for (int i = 0; i < 5; i++)
        {
            Levels[i] = new PriceLevel();
        }
    }

    public PriceLevel this[int index]
    {
        get => Levels[index];
        set => Levels[index] = value;
    }

    /// <summary>格式化为买5/卖5视图（对应 Go String()）</summary>
    public override string ToString()
    {
        var sb = new System.Text.StringBuilder();
        if (Levels[0].Buy)
        {
            for (int i = 0; i < 5; i++)
            {
                sb.AppendLine($"买{i + 1}  {Levels[i].Price:0.######}元  {Levels[i].Number}");
            }
        }
        else
        {
            for (int i = 4; i >= 0; i--)
            {
                sb.AppendLine($"卖{i + 1}  {Levels[i].Price:0.######}元  {Levels[i].Number}");
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// 协议线格式解码器（对应 Go: protocol/decode.go 的 wireDecoder）。
/// 通达信变长整数：首字节含 6 位数值 + 1 位符号 + 1 位继续位，后续每字节 7 位数值。
/// </summary>
public class WireDecoder
{
    private byte[] _bs;
    private int _pos;

    /// <summary>保留第一个错误，固定字段与变长整数共用边界检查</summary>
    public Exception? Error { get; private set; }

    public WireDecoder(byte[] bs)
    {
        _bs = bs;
        _pos = 0;
    }

    public bool Ok => Error == null;

    /// <summary>取 n 字节（对应 Go take）</summary>
    public byte[] Take(int n)
    {
        if (Error != null)
        {
            return Array.Empty<byte>();
        }
        if (_bs.Length - _pos < n)
        {
            Error = new EndOfStreamException("数据不足");
            return Array.Empty<byte>();
        }
        var result = _bs[_pos..(_pos + n)];
        _pos += n;
        return result;
    }

    public ushort UInt16()
    {
        var b = Take(2);
        return Error == null ? BinaryPrimitives.ReadUInt16LittleEndian(b) : (ushort)0;
    }

    public uint UInt32()
    {
        var b = Take(4);
        return Error == null ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0u;
    }

    public float Float32()
    {
        var b = Take(4);
        return Error == null ? BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(b)) : 0f;
    }

    /// <summary>读取变长整数（对应 Go number → cutIntChecked/getData）</summary>
    public int Number()
    {
        if (Error != null)
        {
            return 0;
        }
        // cutIntChecked：最多 5 字节，第 5 字节只剩 4 个有效数值位
        int len = -1;
        for (int i = 0; i < _bs.Length - _pos; i++)
        {
            byte b = _bs[_pos + i];
            if (i >= 5 || (i == 4 && (b & 0x7F) > 0x0F))
            {
                Error = new InvalidDataException("整数超出 int32 范围");
                return 0;
            }
            if ((b & 0x80) == 0)
            {
                len = i + 1;
                break;
            }
        }
        if (len < 0)
        {
            Error = new EndOfStreamException("整数数据不足或未结束");
            return 0;
        }
        var bs = _bs[_pos..(_pos + len)];
        _pos += len;
        return GetData(bs);
    }

    /// <summary>解码已校验的变长整数（对应 Go getData）</summary>
    private static int GetData(byte[] bs)
    {
        int data = 0;
        for (int i = 0; i < bs.Length; i++)
        {
            if (i == 0)
            {
                data += bs[0] & 0x3F;
            }
            else
            {
                data += (bs[i] & 0x7F) << (6 + (i - 1) * 7);
            }
            if ((bs[i] & 0x80) == 0)
            {
                break;
            }
        }
        if (bs.Length > 0 && (bs[0] & 0x40) > 0)
        {
            data = -data;
        }
        return data;
    }
}
