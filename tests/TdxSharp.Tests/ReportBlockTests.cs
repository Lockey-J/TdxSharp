using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>报表配置解析测试（对照 Go: model_block.go / model_stat.go / model_xgsg.go / model_spblock.go / model_tdxbk.go）</summary>
public class ReportParserTests
{
    private static byte[] Gbk(string s) => Endian.Gbk.GetBytes(s);

    [Fact]
    public void ParseTdxZs_六段格式()
    {
        var data = Gbk("轮动趋势|880081|5|2|0|轮动趋势\n黑龙江|880201|3|1|0|1\n");
        var zs = ReportParser.ParseTdxZs(data);
        Assert.Equal(2, zs.Count);
        Assert.Equal("轮动趋势", zs[0].Name);
        Assert.Equal("880081", zs[0].Code);
        Assert.Equal((ushort)5, zs[0].Type);
        Assert.Equal((ushort)2, zs[0].SubType);
        Assert.Equal("1", zs[1].Ref);
    }

    [Fact]
    public void ParseTdxBk_简称全称()
    {
        var data = Gbk("1|锂电池|锂电池概念|0\n2|光伏|光伏概念|0\n");
        var bk = ReportParser.ParseTdxBk(data);
        Assert.Equal(2, bk.Count);
        Assert.Equal("锂电池", bk[0].Short);
        Assert.Equal("锂电池概念", bk[0].Full);
    }

    [Fact]
    public void ParseXgsg_新股申购()
    {
        var line = "1|301536|20240105|10.50|0|0|0|0|0|0|0|0|0|0|xx股份|0|0|0";
        var xgsg = ReportParser.ParseXgsg(Gbk(line + "\n"));
        Assert.Single(xgsg);
        Assert.Equal(1, xgsg[0].Market);
        Assert.Equal("301536", xgsg[0].Code);
        Assert.Equal("20240105", xgsg[0].Date);
        Assert.Equal(10.50, xgsg[0].IssuePrice);
        Assert.Equal("xx股份", xgsg[0].Name);
        Assert.Equal(18, xgsg[0].Fields.Length);
    }

    [Fact]
    public void ParseTdxStat_35字段()
    {
        var line = "1|000001|0|8.5|20240102|3|2.5|0|0|9.1|4.2|0|0|0|0|0|0|0|5.5|0|6.5|7.5|0|0|0|0|0|0|1.2|0|2.2|0|0|0|0";
        var stat = ReportParser.ParseTdxStat(Gbk(line + "\n"));
        Assert.Single(stat);
        Assert.Equal("000001", stat[0].Code);
        Assert.Equal("20240102", stat[0].Date);
        Assert.Equal(8.5, stat[0].PeTtm);
        Assert.Equal(3, stat[0].TrendDays);
        Assert.Equal(9.1, stat[0].PeStatic);
        Assert.Equal(4.2, stat[0].DivYield);
        Assert.Equal(1.2, stat[0].Chg5);
        Assert.Equal(5.5, stat[0].Chg20);
    }

    [Fact]
    public void ParseTdxStat2_与板块归属映射()
    {
        var line = "1|000001|20240102|5000|0|4800|0|0|0|0|0|0|0|880301|0|0|15.60|18.20|12.10|0|0";
        var stats = ReportParser.ParseTdxStat2(Gbk(line + "\n"));
        Assert.Single(stats);
        Assert.Equal("880301", stats[0].BlockIndex);
        Assert.Equal(5000, stats[0].Amount);
        Assert.Equal(15.60, stats[0].IpoPrice, 6);
        var m = ReportParser.StockBlockIndex(stats);
        Assert.Equal("880301", m["000001"]);
    }

    [Fact]
    public void ParseTdxHy_行业归属()
    {
        // 注意：tdxhy.cfg 是 ASCII 文本（Go 用 string(data) 不做 GBK 转换）
        var data = System.Text.Encoding.ASCII.GetBytes("1|000001|T410000|||X0\n0|000002|T410000|||X1\n");
        var hy = ReportParser.ParseTdxHy(data);
        Assert.Equal(2, hy.Count);
        Assert.Equal(1, hy[0].Market);
        Assert.Equal("000001", hy[0].Code);
        Assert.Equal("T410000", hy[0].TdxHy);
        Assert.Equal("X0", hy[0].SwHy);
    }

    [Fact]
    public void ParseSpBlock_分段与成分()
    {
        var data = Gbk("#中证2000\r\n0000011\r\n1000001\r\n\r\n#中证1000\r\n0000012\r\n");
        var blocks = ReportParser.ParseSpBlock(data);
        Assert.Equal(2, blocks.Count);
        Assert.Equal("中证2000", blocks[0].Name);
        Assert.Equal(2, blocks[0].Codes.Count);
        Assert.Equal("0000011", blocks[0].Codes[0]);
        Assert.Equal("1000001", blocks[0].Codes[1]);
        Assert.Single(blocks[1].Codes);
        var byName = ReportParser.SpBlockByName(blocks, "中证1000");
        Assert.NotNull(byName);
        Assert.Equal("0000012", byName.Codes[0]);
        Assert.Null(ReportParser.SpBlockByName(blocks, "不存在"));
    }

    [Fact]
    public void FillBlockIndex_含简称二次匹配()
    {
        var blocks = new List<Block>
        {
            new() { Name = "锂电池概念" },  // 直接命中 tdxzs
            new() { Name = "锂电池" },      // 简称 → tdxbk → 全称 → tdxzs
            new() { Name = "无此板块" },
        };
        var zs = ReportParser.ParseTdxZs(Gbk("锂电池概念|880333|5|2|0|锂电池概念\n"));
        var bk = ReportParser.ParseTdxBk(Gbk("1|锂电池|锂电池概念|0\n"));
        var n = ReportParser.FillBlockIndex(blocks, zs, bk);
        Assert.Equal(2, n);
        Assert.Equal("880333", blocks[0].Index);
        Assert.Equal("880333", blocks[1].Index);
        Assert.Equal("", blocks[2].Index);
    }
}

/// <summary>板块二进制文件与财务信息测试（对照 Go: model_block.go / model_finance.go）</summary>
public class BlockFinanceTests
{
    [Fact]
    public void FrameMeta_与FrameInfo_结构()
    {
        var meta = BlockMessage.FrameMeta(BlockConsts.BlockFileGN);
        Assert.Equal(BlockConsts.TypeBlockMeta, meta.Type);
        Assert.Equal(40, meta.Data.Length);
        Assert.StartsWith("block_gn.dat", System.Text.Encoding.ASCII.GetString(meta.Data));

        var info = BlockMessage.FrameInfo(100, 30000, BlockConsts.BlockFileGN);
        Assert.Equal(BlockConsts.TypeBlockInfo, info.Type);
        Assert.Equal(100u, BitConverter.ToUInt32(info.Data, 0));
        Assert.Equal(30000u, BitConverter.ToUInt32(info.Data, 4));
        Assert.StartsWith("block_gn.dat", System.Text.Encoding.ASCII.GetString(info.Data[8..]));
    }

    [Fact]
    public void ParseBlockFile_两板块成分()
    {
        // 头 384 字节 + 板块数(2) + 每板块 2813 字节
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(new byte[384]);
            w.Write((ushort)2);
            // 板块 1：名称"锂电池"（GBK 9 字节区）+ 数量 2 + 类型 5 + 成分 2×7
            var name1 = new byte[9];
            Endian.Gbk.GetBytes("锂电池").CopyTo(name1, 0);
            w.Write(name1);
            w.Write((ushort)2);
            w.Write((ushort)5);
            w.Write(System.Text.Encoding.ASCII.GetBytes("0000011"));
            w.Write(System.Text.Encoding.ASCII.GetBytes("1000002"));
            w.Write(new byte[7 * 398]);
            // 板块 2：空名称 + 0 成分
            w.Write(new byte[9]);
            w.Write((ushort)0);
            w.Write((ushort)1);
            w.Write(new byte[7 * 400]);
        }
        var blocks = BlockMessage.ParseBlockFile(ms.ToArray());
        Assert.Equal(2, blocks.Count);
        Assert.Equal("锂电池", blocks[0].Name);
        Assert.Equal(2, blocks[0].Codes.Count);
        Assert.Equal("0000011", blocks[0].Codes[0]);
        Assert.Equal((ushort)5, blocks[0].Type);
        Assert.Empty(blocks[1].Codes);
    }

    [Fact]
    public void DecodeFinance_关键字段换算()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)1);          // num
            w.Write((byte)0x00);         // 市场 SZ
            w.Write("000001".ToCharArray());
            w.Write(BitConverter.GetBytes(200000f));  // 流通股本 20 万股(×1e4 → 20亿? 直接换算验证)
            w.Write((ushort)7);          // 省
            w.Write((ushort)30);         // 行业
            w.Write(20240102u);          // 更新日
            w.Write(19910403u);          // 上市日
            // 30 个 float32：0=总股本, 11=股东户数, 其余 0
            for (int i = 0; i < 30; i++)
            {
                w.Write(i == 0 ? 500000f : i == 11 ? 500000f : 0f);
            }
        }
        var fi = BlockMessage.DecodeFinance(ms.ToArray());
        Assert.Equal(0x00, fi.Market);
        Assert.Equal("000001", fi.Code);
        Assert.Equal(200000 * 1e4, fi.LiuTongGuBen, 0);  // 万股 → 股
        Assert.Equal(500000 * 1e4, fi.ZongGuBen, 0);
        Assert.Equal(500000, fi.GuDongRenShu, 0);        // 户数不换算
        Assert.Equal(19910403u, fi.IpoDate);
    }

    [Fact]
    public void DecodeFinance_数据不足应报错()
    {
        Assert.Throws<InvalidDataException>(() => BlockMessage.DecodeFinance(new byte[100]));
    }
}
