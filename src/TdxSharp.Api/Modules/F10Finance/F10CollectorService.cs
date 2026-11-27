using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TdxSharp.Api.Modules.F10Finance.Parse;
using TdxSharp.Api.Modules.F10Finance.Storage;
using TdxSharp.Api.Modules.F10Finance.Tqlex;

namespace TdxSharp.Api.Modules.F10Finance;

/// <summary>股票清单来源（模块只依赖此接口；组合根在 Program.cs 注入具体实现）</summary>
public interface IF10SymbolProvider
{
    /// <summary>返回 6 位裸代码列表（如 600519）</summary>
    Task<List<string>> GetSymbolsAsync(CancellationToken ct);
}

/// <summary>默认来源：查 cw_zyzb 已入库股票（首采为空，需组合根注入全市场清单或用 collect-all 区段补）</summary>
public sealed class DbF10SymbolProvider(IServiceScopeFactory scopeFactory) : IF10SymbolProvider
{
    public async Task<List<string>> GetSymbolsAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<F10DbContext>();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT DISTINCT symbol FROM cw_zyzb ORDER BY symbol";
        if (db.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
            await db.Database.OpenConnectionAsync(ct);
        var list = new List<string>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) list.Add(rd.GetString(0));
        return list;
    }
}

/// <summary>
/// F10 财务采集后台服务：
/// - 每日 DailyScanTime（默认 21:00，盘后披露窗口）自动增量扫描：逐股取 zyzb 比对库内
///   最新 report_date，有新披露期才补采 5 表落库（先删后插该股）；
/// - 启动时若已过当日扫描时刻，10 秒后补跑一次（增量幂等，重跑安全）；
/// - 支持手动触发（/api/f10/scan 增量、/api/f10/collect-all 全量/区段）。
/// </summary>
public sealed class F10CollectorService(
    IServiceScopeFactory scopeFactory,
    IOptions<F10Options> opt,
    IF10SymbolProvider symbols,
    TqlexClient client,
    F10CollectorState state,
    ILogger<F10CollectorService> log) : BackgroundService
{
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var t = opt.Value.DailyScanTime;
        log.LogInformation("F10CollectorService 启动：每日 {Time} 增量扫描披露（Enabled={Enabled}）",
            t, opt.Value.Enabled);

        // 启动补跑：错过当日 21:00（如晚上重启）时增量补一次
        if (opt.Value.Enabled && PastScanTimeToday(t))
        {
            await Task.Delay(10_000, ct);
            try { await RunScanAsync("启动补跑", force: false, ct); }
            catch (Exception e) { log.LogWarning(e, "F10 启动补跑失败"); }
        }

        while (!ct.IsCancellationRequested)
        {
            var next = NextRun(t);
            var delay = next - DateTime.Now;
            if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
            log.LogInformation("F10 下次增量扫描: {Next:yyyy-MM-dd HH:mm:ss}（{Min:F0} 分钟后）",
                next, delay.TotalMinutes);
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { break; }
            if (!opt.Value.Enabled) continue;
            try { await RunScanAsync("每日定时", force: false, ct); }
            catch (Exception e) { log.LogError(e, "F10 每日扫描异常"); state.LastError = e.Message; }
        }
    }

    private static bool PastScanTimeToday(string hhmm)
    {
        var (h, m) = ParseTime(hhmm);
        return DateTime.Now.TimeOfDay >= new TimeSpan(h, m, 0);
    }

    private static (int h, int m) ParseTime(string hhmm)
    {
        var parts = hhmm.Split(':');
        return (int.TryParse(parts.ElementAtOrDefault(0), out var h) ? h : 21,
                int.TryParse(parts.ElementAtOrDefault(1), out var m) ? m : 0);
    }

    private static DateTime NextRun(string hhmm)
    {
        var (h, m) = ParseTime(hhmm);
        var next = DateTime.Today.AddHours(h).AddMinutes(m);
        if (DateTime.Now >= next) next = next.AddDays(1);
        return next;
    }

    /// <summary>增量/全量扫描全市场。force=false 时仅补采库内落后的股票。</summary>
    public async Task<F10ScanSummary> RunScanAsync(string reason, bool force, CancellationToken ct)
    {
        if (!await _scanLock.WaitAsync(0, ct))
            throw new InvalidOperationException($"F10 扫描已在运行（{state.ScanningReason}）");
        try
        {
            state.BeginScan(reason);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var summary = new F10ScanSummary { Reason = reason, Force = force };

            // 清单获取加超时防护: 服务重启预热窗口内触发扫描可能撞上维表构建竞态
            // 而无限等待 → 超时抛出走 finally 释放 _scanLock, 状态可见可重试
            List<string> codes;
            try
            {
                codes = await symbols.GetSymbolsAsync(ct).WaitAsync(TimeSpan.FromSeconds(120), ct);
            }
            catch (TimeoutException)
            {
                state.LastError = "获取股票清单超时(120s, 服务刚重启请稍后重试)";
                throw new TimeoutException("F10 扫描: 获取股票清单超时(120s)");
            }
            summary.Universe = codes.Count;
            state.SetTotal(codes.Count);
            if (codes.Count == 0)
            {
                log.LogWarning("F10 扫描: 股票清单为空（数据库未初始化且未注入全市场 provider），跳过");
                return summary;
            }

            // 库内每只股票的最新报告期（增量判据）
            var existing = new Dictionary<string, DateOnly>();
            if (!force)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<F10DbContext>();
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = "SELECT symbol, MAX(report_date) FROM cw_zyzb GROUP BY symbol";
                if (db.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
                    await db.Database.OpenConnectionAsync(ct);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) existing[rd.GetString(0)] = rd.GetFieldValue<DateOnly>(1);
            }
            log.LogInformation("F10 扫描开始[{Reason}]: {N} 只股票（库内 {K} 只，强制={Force}）",
                reason, codes.Count, existing.Count, force);

            var parallel = Math.Clamp(opt.Value.Parallelism, 1, 32);
            var po = new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct };
            await Parallel.ForEachAsync(codes, po, async (code, c) =>
            {
                state.TickScanned();
                Interlocked.Increment(ref summary._scanned);
                try
                {
                    if (!force && existing.TryGetValue(code, out var ex))
                    {
                        // 先只拉 zyzb 探测最新披露期，没新期直接跳过（省 4 个请求）
                        var zyzb = await client.FetchAsync(code, "zyzb", c);
                        var latest = ProbeLatest(zyzb);
                        if (latest == null || latest <= ex) return;
                    }
                    var r = await CollectOneAsync(code, c);
                    Interlocked.Add(ref summary._rows, r.Total);
                    state.TickUpdated();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    state.TickError();
                    Interlocked.Increment(ref summary._failed);
                    log.LogWarning("F10 采集 {Code} 失败: {Msg}", code, e.Message);
                }
            });

            sw.Stop();
            summary.ElapsedMs = sw.ElapsedMilliseconds;
            state.LastError = summary.Failed > 0 ? $"{summary.Failed} 只采集失败" : null;
            if (reason.StartsWith("每日") || reason.StartsWith("启动"))
                state.LastDailyScan = DateTime.Now;
            log.LogInformation("F10 扫描完成[{Reason}]: 扫描{S} 更新{U} 失败{F} 落库{R}行 {Ms}ms",
                reason, summary.Scanned, summary.Updated, summary.Failed, summary.Rows, sw.ElapsedMilliseconds);
            return summary;
        }
        finally
        {
            state.EndScan();
            _scanLock.Release();
        }
    }

    private static DateOnly? ProbeLatest(TqlexResponse zyzb)
    {
        if (zyzb.ResultSets.Count < 2 || zyzb.ResultSets[1].Content.Count == 0) return null;
        var rs1 = zyzb.ResultSets[1];
        // rq 在首列；取各行最大日期（行序通常降序，稳妥起见全扫）
        DateOnly? max = null;
        foreach (var row in rs1.Content)
        {
            var d = ResultSetParser.ToDate(row[0]);
            if (d != null && (max == null || d > max)) max = d;
        }
        return max;
    }

    /// <summary>单只股票全量采集 5 表并落库（手动端点与扫描共用）</summary>
    public async Task<F10WriteResult> CollectOneAsync(string code, CancellationToken ct)
    {
        var optV = opt.Value;
        if (string.IsNullOrWhiteSpace(optV.ConnStr))
            throw new InvalidOperationException("未配置 F10Finance:ConnStr，无法落库");

        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<TqlexClient>();
        var writer = scope.ServiceProvider.GetRequiredService<F10BulkWriter>();

        var zyzb = await client.FetchAsync(code, "zyzb", ct);
        var zcfzb = await client.FetchAsync(code, "zcfzb", ct);
        var lyb = await client.FetchAsync(code, "lyb", ct);
        var xjllb = await client.FetchAsync(code, "xjllb", ct);
        var gbjg = await client.FetchAsync(code, "gbjg", ct);
        var parsed = ResultSetParser.ParseAll(TqlexClient.ToBareCode(code), zyzb, zcfzb, lyb, xjllb, gbjg);
        return await writer.WriteAsync(parsed, ct);
    }
}

/// <summary>扫描结果摘要（计数与 F10CollectorState 同步累加）</summary>
public sealed class F10ScanSummary
{
    public string Reason { get; set; } = "";
    public bool Force { get; set; }
    public int Universe { get; set; }
    public long _rows, _failed, _scanned, _updated;
    public long Rows => _rows;
    public long Failed => _failed;
    public long Scanned => _scanned;
    public long Updated => _updated;
    public long ElapsedMs { get; set; }
}
