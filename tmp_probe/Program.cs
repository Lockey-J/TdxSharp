using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using TdxSharp;
using TdxSharp.Protocol.Models;

// 32 并发 + 预建长连接（复现落库真实形态）测日K分页延迟阈值
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var json = await http.GetStringAsync("http://192.168.0.22:8090/api/instruments?asset_type=stock");
using var doc = JsonDocument.Parse(json);
var all = doc.RootElement.GetProperty("data").EnumerateArray()
    .Select(e => e.GetProperty("symbol").GetString()!)
    .Where(s => s.EndsWith(".SH") || s.EndsWith(".SZ"))
    .ToList();

const int Conc = 32;
int offset = 0;
foreach (var d in new[] { 0, 30, 60, 120, 250 })
{
    var sample = all.Skip(offset).Take(Conc * 3).ToList();
    offset += Conc * 3;

    // 预建 32 条长连接（低并发建连，避免建连速率限流污染结果）
    var conns = new StConn[Conc];
    for (int i = 0; i < Conc; i++) conns[i] = await StConn.DialDefaultAsync();

    async Task<(int rows, long ms, string? err)> Probe(StConn conn, string code)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            int start = 0, rows = 0;
            while (rows < 2600)
            {
                var r = await conn.GetKlineAsync(KlineType.Day, code, (ushort)start, 800);
                rows += r.List.Count;
                if (r.List.Count < 800) break;
                start += 800;
                if (d > 0) await Task.Delay(d);
            }
            return (rows, sw.ElapsedMilliseconds, null);
        }
        catch (Exception e) { return (0, sw.ElapsedMilliseconds, e.GetType().Name + ": " + e.Message); }
    }

    using var gate = new SemaphoreSlim(Conc);
    var sw = Stopwatch.StartNew();
    var tasks = sample.Select(async (s, idx) =>
    {
        await gate.WaitAsync();
        try { return (s, await Probe(conns[idx % Conc], s)); }
        finally { gate.Release(); }
    });
    var res = await Task.WhenAll(tasks);
    sw.Stop();
    foreach (var c in conns) { try { c.Dispose(); } catch { } }

    var ok = res.Where(r => r.Item2.err is null && r.Item2.rows >= 400).ToList();
    var bad = res.Where(r => r.Item2.err is not null || r.Item2.rows < 400).ToList();
    Console.WriteLine($"delay={d,3}ms 32并发 {sample.Count}只: 正常 {ok.Count}, 异常/失败 {bad.Count}, " +
        $"墙钟 {sw.ElapsedMilliseconds}ms, 单只 avg {res.Average(r => r.Item2.ms):F0}ms");
    foreach (var b in bad.Take(3)) Console.WriteLine($"    {b.s}: {b.Item2.err ?? $"仅{b.Item2.rows}根"}");
}
