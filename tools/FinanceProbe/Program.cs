using TdxSharp;
using TdxSharp.Protocol.Models;

// 原始财务帧探测: 拉原始字节逐字段核对, 确认是否有未提取的数据
var conn = await StConn.DialHostsAsync(Hosts.Sh, new ConnectionOptions { Redial = true, TimeoutMs = 10000 });

conn.Connection.Decode = (r, _) => r;

var raw = args.Length > 0 ? args[0] : "600519.SH";
var code = raw.Split('.')[0];
var mkt = (byte)(raw.EndsWith(".SH") ? 1 : raw.EndsWith(".BJ") ? 2 : 0);
Console.WriteLine($"=== {raw} 原始财务帧探测 (market={mkt}) ===");

var f = BlockMessage.FrameFinance(mkt, code);
var resp = (TdxSharp.Protocol.Response)await conn.Connection.SendFrameAsync(f, null);
var data = resp.Data;
Console.WriteLine($"帧数据长度: {data.Length} 字节 (协议解码期望: 148)");

var hex = Convert.ToHexString(data);
for (int i = 0; i < hex.Length; i += 64)
{
    Console.WriteLine($"  {i / 2,4}: {hex.Substring(i, Math.Min(64, hex.Length - i))}");
}

var bs = data;
if (bs.Length < 145) { Console.WriteLine("长度不足 145"); return; }
int pos = 2;
Console.WriteLine($"\nnum: {bs[0]} | bs[1]: {bs[1]}");
Console.WriteLine($"market: {bs[pos]}, code: {System.Text.Encoding.ASCII.GetString(bs, pos + 1, 6)}");
pos += 7;
const double w = 10000.0;
Console.WriteLine($"LiuTongGuBen(原始f32): {BitConverter.ToSingle(bs, pos)} x10000 = {BitConverter.ToSingle(bs, pos) * w:N0}");
// 正确结构: LiuTongGuBen(4) + Province(2) + Industry(2) + UpdatedDate(4) + IPODate(4) = 16 字节在前,
// 30 个 float 从 pos+16 起 (145 = 9头部 + 4股本 + 12日期 + 120floats)
double f32(int i) => BitConverter.ToSingle(bs, pos + 16 + i * 4);
var names = new[] {
    "ZongGuBen 总股本", "GuoJiaGu 国家股", "FaQiRenFaRenGu 发起人法人股", "FaRenGu 法人股",
    "BGu B股", "HGu H股", "ZhiGongGu 职工股", "ZongZiChan 总资产",
    "LiuDongZiChan 流动资产", "GuDingZiChan 固定资产", "WuXingZiChan 无形资产", "GuDongRenShu 股东户数",
    "LiuDongFuZhai 流动负债", "ChangQiFuZhai 长期负债", "ZiBenGongJiJin 资本公积金", "JingZiChan 净资产",
    "ZhuYingShouRu 主营收入", "ZhuYingLiRun 主营利润", "YingShouZhangKuan 应收账款", "YingYeLiRun 营业利润",
    "TouZiShouYi 投资收益", "JingYingXianJinLiu 经营现金流", "ZongXianJinLiu 总现金流", "CunHuo 存货",
    "LiRunZongHe 利润总额", "ShuiHouLiRun 税后利润", "JingLiRun 净利润", "WeiFenLiRun 未分配利润",
    "BaoLiu1 保留1", "BaoLiu2 保留2",
};
Console.WriteLine("\n已提取的 30 个 float (含 x10000 还原):");
for (int i = 0; i < 30 && i < names.Length; i++)
{
    Console.WriteLine($"  [{i,2}] {names[i],-28} = {f32(i) * (i == 11 ? 1 : w):N2}");
}

var extraStart = pos + 16 + 120;
if (bs.Length > extraStart)
{
    var extraLen = bs.Length - extraStart;
    Console.WriteLine($"\n!!! 多余字节: {extraLen} 字节 (位置 {extraStart} 起) — 未提取的数据");
    Console.WriteLine("按 float32 解读多余字段:");
    for (int i = 0; i + 4 <= extraLen; i += 4)
    {
        var v32 = BitConverter.ToSingle(bs, extraStart + i);
        Console.WriteLine($"  [30+{i / 4}] off={extraStart + i} f32={v32:E4}");
    }
}
else
{
    Console.WriteLine("\n无多余字节 (帧长度恰好等于已提取部分)");
}
