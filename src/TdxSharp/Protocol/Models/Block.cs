using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>板块文件协议常量（对应 Go model_block.go）</summary>
public static class BlockConsts
{
    public const ushort TypeBlockMeta = 0x02C5; // 板块文件元信息（大小）
    public const ushort TypeBlockInfo = 0x06B9; // 板块文件内容（分块）
    public const ushort TypeFinance = 0x0010;   // 财务信息

    public const string BlockFileZS = "block_zs.dat"; // 指数板块
    public const string BlockFileGN = "block_gn.dat"; // 概念板块
    public const string BlockFileFG = "block_fg.dat"; // 风格板块（含地域）
    public const string BlockFileHY = "block_hy.dat"; // 行业板块
    public const string BlockFile = "block.dat";      // 一般板块

    public const int BlockChunk = 0x7530; // 单次下载块大小 30000
}

/// <summary>一个板块及其成分（对应 Go Block）。Codes 为 7 字符，首字符为市场标志：1=沪 0=深。</summary>
public class Block
{
    public string Name { get; set; } = "";

    /// <summary>板块指数代码(id)，block 文件本身不含，需经 tdxzs.cfg 按名称回填（FillBlockIndex）</summary>
    public string Index { get; set; } = "";

    public ushort Type { get; set; }

    public List<string> Codes { get; set; } = new();
}

/// <summary>板块文件元信息响应</summary>
public class BlockMetaResp
{
    /// <summary>文件大小</summary>
    public uint Size { get; set; }
}

/// <summary>板块文件分块内容响应</summary>
public class BlockInfoResp
{
    /// <summary>文件内容（已去掉前 4 字节块长度）</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// 单只标的财务/基本面信息（对应 Go FinanceInfo）。
/// 股本用股，资产、收入等财务金额用元（已按标准市场尺度换算）。
/// </summary>
public class FinanceInfo
{
    public byte Market { get; set; }
    public string Code { get; set; } = "";

    public double LiuTongGuBen { get; set; }       // 流通股本
    public ushort Province { get; set; }           // 地域码
    public ushort Industry { get; set; }           // 行业码
    public uint UpdatedDate { get; set; }          // 更新日期
    public uint IpoDate { get; set; }              // 上市日期
    public double ZongGuBen { get; set; }          // 总股本
    public double GuoJiaGu { get; set; }           // 国家股
    public double FaQiRenFaRenGu { get; set; }
    public double FaRenGu { get; set; }
    public double BGu { get; set; }
    public double HGu { get; set; }
    public double ZhiGongGu { get; set; }
    public double ZongZiChan { get; set; }         // 总资产
    public double LiuDongZiChan { get; set; }      // 流动资产
    public double GuDingZiChan { get; set; }       // 固定资产
    public double WuXingZiChan { get; set; }       // 无形资产
    public double GuDongRenShu { get; set; }       // 股东户数
    public double LiuDongFuZhai { get; set; }      // 流动负债
    public double ChangQiFuZhai { get; set; }      // 长期负债
    public double ZiBenGongJiJin { get; set; }     // 资本公积金
    public double JingZiChan { get; set; }         // 净资产
    public double ZhuYingShouRu { get; set; }      // 主营收入
    public double ZhuYingLiRun { get; set; }       // 主营利润
    public double YingShouZhangKuan { get; set; }  // 应收账款
    public double YingYeLiRun { get; set; }        // 营业利润
    public double TouZiShouYi { get; set; }        // 投资收益
    public double JingYingXianJinLiu { get; set; } // 经营现金流
    public double ZongXianJinLiu { get; set; }     // 总现金流
    public double CunHuo { get; set; }             // 存货
    public double LiRunZongHe { get; set; }        // 利润总额
    public double ShuiHouLiRun { get; set; }       // 税后利润
    public double JingLiRun { get; set; }          // 净利润
    public double WeiFenLiRun { get; set; }        // 未分配利润
    public double BaoLiu1 { get; set; }
    public double BaoLiu2 { get; set; }
}

public static class BlockMessage
{
    /// <summary>板块元信息请求帧：40 字节文件名（null 填充）</summary>
    public static Frame FrameMeta(string file)
    {
        var data = new byte[0x2A - 2];
        System.Text.Encoding.ASCII.GetBytes(file).CopyTo(data, 0);
        return new Frame(BlockConsts.TypeBlockMeta, data, Message.Control01);
    }

    /// <summary>板块内容分块请求帧：start(4,LE) + size(4,LE) + 文件名(100 字节)</summary>
    public static Frame FrameInfo(uint start, uint size, string file)
    {
        var data = new byte[8 + 0x6E - 10];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), start);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), size);
        System.Text.Encoding.ASCII.GetBytes(file).CopyTo(data, 8);
        return new Frame(BlockConsts.TypeBlockInfo, data, Message.Control01);
    }

    /// <summary>解析元信息：前 4 字节为文件大小</summary>
    public static BlockMetaResp DecodeMeta(byte[] bs)
    {
        if (bs.Length < 4)
        {
            throw new InvalidDataException("block meta 数据不足");
        }
        return new BlockMetaResp { Size = Endian.ToUInt32(bs.AsSpan(0, 4)) };
    }

    /// <summary>解析分块内容：去掉前 4 字节（块长度），其余为文件内容</summary>
    public static BlockInfoResp DecodeInfo(byte[] bs)
    {
        if (bs.Length < 4)
        {
            return new BlockInfoResp { Data = Array.Empty<byte>() };
        }
        return new BlockInfoResp { Data = bs[4..] };
    }

    /// <summary>
    /// 解析完整板块文件（对应 Go ParseBlockFile，畸形文件抛错不返回部分结果）。
    /// 格式：偏移 384 处 uint16 板块数；每块 = 名称(9,GBK) + 成分数(2) + 类型(2) + 成分区(400×7)，定长 2813。
    /// </summary>
    public static List<Block> ParseBlockFile(byte[] data)
    {
        if (data.Length < 386)
        {
            throw new EndOfStreamException("板块文件数据不足");
        }
        int pos = 384;
        int num = Endian.ToUInt16(data.AsSpan(pos, 2));
        pos += 2;
        if (num > (data.Length - pos) / 2813)
        {
            throw new EndOfStreamException("板块文件数据不足");
        }
        var output = new List<Block>(num);
        for (int i = 0; i < num; i++)
        {
            var name = Endian.GbkToUtf8(data[pos..(pos + 9)]).TrimEnd('\0');
            pos += 9;
            int stockCount = Endian.ToUInt16(data.AsSpan(pos, 2));
            if (stockCount > 400)
            {
                throw new InvalidDataException($"板块 {i} 成分数量 {stockCount} 超过400");
            }
            ushort blockType = Endian.ToUInt16(data.AsSpan(pos + 2, 2));
            pos += 4;
            int begin = pos;
            var codes = new List<string>(stockCount);
            for (int j = 0; j < stockCount; j++)
            {
                var c = System.Text.Encoding.ASCII.GetString(data, pos, 7).TrimEnd('\0');
                if (c != "")
                {
                    codes.Add(c);
                }
                pos += 7;
            }
            pos = begin + 400 * 7; // 每块成分区固定 2800 字节
            output.Add(new Block { Name = name, Type = blockType, Codes = codes });
        }
        return output;
    }

    /// <summary>
    /// 财务信息请求帧（对应 Go finance.Frame）。
    /// market: 0 深、1 沪、2 京（= wire 市场号）。
    /// </summary>
    public static Frame FrameFinance(byte market, string code)
    {
        var data = new byte[9]; // 01 00 + market(1) + code(6)
        data[0] = 0x01;
        data[1] = 0x00;
        data[2] = market;
        System.Text.Encoding.ASCII.GetBytes(code).CopyTo(data, 3);
        return new Frame(BlockConsts.TypeFinance, data, Message.Control01);
    }

    /// <summary>
    /// 解析财务信息响应（对应 Go finance.Decode，最少 145 字节）。
    /// 标准市场尺度：股本 ×1e4（万股→股），金额 ×1e3（千元→元）。
    /// </summary>
    public static FinanceInfo DecodeFinance(byte[] bs)
    {
        if (bs.Length < 145)
        {
            throw new InvalidDataException("finance 数据长度不足");
        }
        int pos = 2; // 跳过 num
        var fi = new FinanceInfo
        {
            Market = bs[pos],
            Code = System.Text.Encoding.ASCII.GetString(bs, pos + 1, 6),
        };
        pos += 7;
        // 标准市场（A股）默认尺度：股本万股、金额千元（对应 Go FinanceScales）
        const double shares = 1e4, amount = 1e3;
        fi.LiuTongGuBen = Endian.ToFloat32(bs.AsSpan(pos, 4)) * shares;
        fi.Province = Endian.ToUInt16(bs.AsSpan(pos + 4, 2));
        fi.Industry = Endian.ToUInt16(bs.AsSpan(pos + 6, 2));
        fi.UpdatedDate = Endian.ToUInt32(bs.AsSpan(pos + 8, 4));
        fi.IpoDate = Endian.ToUInt32(bs.AsSpan(pos + 12, 4));
        pos += 16;
        // 后续 30 个 float32
        double Flt(int i) => Endian.ToFloat32(bs.AsSpan(pos + i * 4, 4));
        fi.ZongGuBen = Flt(0) * shares;
        fi.GuoJiaGu = Flt(1) * shares;
        fi.FaQiRenFaRenGu = Flt(2) * shares;
        fi.FaRenGu = Flt(3) * shares;
        fi.BGu = Flt(4) * shares;
        fi.HGu = Flt(5) * shares;
        fi.ZhiGongGu = Flt(6) * shares;
        fi.ZongZiChan = Flt(7) * amount;
        fi.LiuDongZiChan = Flt(8) * amount;
        fi.GuDingZiChan = Flt(9) * amount;
        fi.WuXingZiChan = Flt(10) * amount;
        fi.GuDongRenShu = Flt(11);
        fi.LiuDongFuZhai = Flt(12) * amount;
        fi.ChangQiFuZhai = Flt(13) * amount;
        fi.ZiBenGongJiJin = Flt(14) * amount;
        fi.JingZiChan = Flt(15) * amount;
        fi.ZhuYingShouRu = Flt(16) * amount;
        fi.ZhuYingLiRun = Flt(17) * amount;
        fi.YingShouZhangKuan = Flt(18) * amount;
        fi.YingYeLiRun = Flt(19) * amount;
        fi.TouZiShouYi = Flt(20) * amount;
        fi.JingYingXianJinLiu = Flt(21) * amount;
        fi.ZongXianJinLiu = Flt(22) * amount;
        fi.CunHuo = Flt(23) * amount;
        fi.LiRunZongHe = Flt(24) * amount;
        fi.ShuiHouLiRun = Flt(25) * amount;
        fi.JingLiRun = Flt(26) * amount;
        fi.WeiFenLiRun = Flt(27) * amount;
        fi.BaoLiu1 = Flt(28);
        fi.BaoLiu2 = Flt(29);
        return fi;
    }
}
