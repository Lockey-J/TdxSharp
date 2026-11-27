using TdxSharp;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

Console.WriteLine("=== 标准行情（7709）===");
using var conn = await StConn.DialDefaultAsync(new ConnectionOptions
{
    Redial = false,
    TimeoutMs = 10000,
});
Console.WriteLine($"已连接: {conn.Key}");

var quotes = await conn.GetQuoteAsync("sz000001", "sh600519");
foreach (var q in quotes)
{
    Console.WriteLine($"{q.Exchange.Abbr()}{q.Code}  现价:{q.Kline.Close}  昨收:{q.Kline.Last}  开:{q.Kline.Open}  高:{q.Kline.High}  低:{q.Kline.Low}");
}

var klines = await conn.GetKlineAsync(KlineType.Day, "sh600519", 0, 5);
Console.WriteLine($"sh600519 最近 {klines.Count} 根日线:");
foreach (var k in klines.List)
{
    Console.WriteLine($"{k.Time:yyyy-MM-dd} 开{k.Open} 高{k.High} 低{k.Low} 收{k.Close} 量{k.Volume}");
}

Console.WriteLine($"\n=== 扩展行情（7727 期货/港股/外盘）===");
try
{
    using var ex = await ExConn.DialDefaultAsync(new ConnectionOptions
    {
        Redial = false,
        TimeoutMs = 10000,
    });
    Console.WriteLine($"已连接: {ex.Key}");

    var count = await ex.GetInstrumentsCountAsync();
    Console.WriteLine($"扩展品种总数: {count}");

    var markets = await ex.GetMarketsAsync();
    Console.WriteLine($"市场数: {markets.Count}，前 5 个:");
    foreach (var m in markets.Take(5))
    {
        Console.WriteLine($"  市场{m.Market} 类别{m.Category} {m.Name}({m.ShortName})");
    }

    // 中金所(市场号 8) IF 合约五档
    var q = await ex.GetQuoteAsync(8, "IF2601");
    Console.WriteLine($"IF2601  昨结:{q.PreClose}  开:{q.Open}  高:{q.High}  低:{q.Low}  现价:{q.Price}  持仓:{q.ChiCang}");
}
catch (Exception e)
{
    Console.WriteLine($"扩展行情连接失败（不影响标准行情）: {e.Message}");
}

Console.WriteLine("\n完成");
