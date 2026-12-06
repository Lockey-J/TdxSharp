using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TdxSharp.Api.Modules.F10Finance.Parse;
using TdxSharp.Api.Modules.F10Finance.Storage;
using TdxSharp.Api.Modules.F10Finance.Tqlex;

namespace TdxSharp.Api.Modules.F10Finance;

/// <summary>/api/f10/* 端点（前缀独立，与行情端点零耦合）</summary>
public static class F10Endpoints
{
    public static void MapF10Endpoints(this WebApplication app)
    {
        object Wrap(object data) => new { ok = true, data };
        object WrapError(string msg) => new { ok = false, error = msg };

        // 原始 TQLEX 代理测试（演示页用；不落库，直接看接口返回结构）
        app.MapGet("/api/f10/tqlex", async (string symbol, string table, TqlexClient client, CancellationToken ct) =>
        {
            try
            {
                var raw = await client.FetchAsync(symbol, table, ct);
                return Results.Ok(Wrap(raw.ResultSets.Select((rs, i) => new
                {
                    rs_index = i,
                    rs.ResultSetKey,
                    rows = rs.Content.Count,
                    col_name = rs.ColName,
                    sample_rows = rs.Content.Take(3),
                })));
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        // 单只股票全量采集 5 表并落库（幂等，可反复调用做更正回灌）
        app.MapPost("/api/f10/collect/{symbol}", async (string symbol, [FromServices] F10CollectorService svc, CancellationToken ct) =>
        {
            try
            {
                var r = await svc.CollectOneAsync(symbol, ct);
                return Results.Ok(Wrap(r));
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        // 全市场/区段采集（后台运行）：force=true 无视增量判据全部重采；默认只补落后股票
        app.MapPost("/api/f10/collect-all", async ([FromServices] F10CollectorService svc, CancellationToken ct) =>
        {
            try
            {
                _ = Task.Run(async () =>
                {
                    try { await svc.RunScanAsync("手动全量", force: true, CancellationToken.None); }
                    catch (Exception e) { Console.Error.WriteLine("F10 collect-all: " + e.Message); }
                });
                return Results.Ok(Wrap(new { started = true, note = "后台运行中，进度看 /api/f10/progress" }));
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        // 手动触发一次增量扫描（与每日 21:00 定时同一逻辑，正在运行则报错）
        app.MapPost("/api/f10/scan", async ([FromServices] F10CollectorService svc, CancellationToken ct) =>
        {
            try
            {
                var r = await svc.RunScanAsync("手动增量", force: false, ct);
                return Results.Ok(Wrap(r));
            }
            catch (InvalidOperationException e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 409);
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        // 采集进度/调度状态
        app.MapGet("/api/f10/progress", async (F10CollectorState state, IServiceScopeFactory scopeFactory,
            IOptions<F10Options> opt, CancellationToken ct) =>
        {
            object? coverage = null;
            if (!string.IsNullOrWhiteSpace(opt.Value.ConnStr))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<F10DbContext>();
                    var cnt = await db.Database.SqlQuery<long>($"SELECT COUNT(*) AS `Value` FROM cw_zyzb")
                        .FirstAsync(ct);
                    var syms = await db.Database.SqlQuery<long>(
                            $"SELECT COUNT(DISTINCT symbol) AS `Value` FROM cw_zyzb")
                        .FirstAsync(ct);
                    var latest = await db.ZyZb.MaxAsync(x => (DateOnly?)x.ReportDate, ct);
                    coverage = new { rows_in_db = cnt, symbols_in_db = syms, latest_report_date = latest };
                }
                catch (Exception e)
                {
                    coverage = new { error = e.Message };
                }
            }
            return Results.Ok(Wrap(new
            {
                enabled = opt.Value.Enabled,
                daily_scan_time = opt.Value.DailyScanTime,
                parallelism = opt.Value.Parallelism,
                conn_configured = !string.IsNullOrWhiteSpace(opt.Value.ConnStr),
                is_scanning = state.IsScanning,
                scanning_reason = state.ScanningReason,
                last_scan_start = state.LastScanStart,
                last_scan_end = state.LastScanEnd,
                last_daily_scan = state.LastDailyScan,
                last_error = state.LastError,
                // ValueTuple 字段不被 System.Text.Json 序列化 → 必须转匿名对象
                counters = state.Snapshot() is var s
                    ? new { total = s.total, scanned = s.scanned, updated = s.updated, errors = s.errors }
                    : null,
                coverage,
            }));
        });

        // 解析链调试（不落库）：返回各表行数/首末期 + 样例行，用于与官方 xlsx 比对
        app.MapGet("/api/f10/debug-parse/{symbol}", async (string symbol, TqlexClient client,
            CancellationToken ct) =>
        {
            try
            {
                var code = TqlexClient.ToBareCode(symbol);
                var zyzb = await client.FetchAsync(code, "zyzb", ct);
                var zcfzb = await client.FetchAsync(code, "zcfzb", ct);
                var lyb = await client.FetchAsync(code, "lyb", ct);
                var xjllb = await client.FetchAsync(code, "xjllb", ct);
                var gbjg = await client.FetchAsync(code, "gbjg", ct);
                var p = ResultSetParser.ParseAll(code, zyzb, zcfzb, lyb, xjllb, gbjg);
                return Results.Ok(Wrap(new
                {
                    symbol = code,
                    zyzb_rows = p.ZyZb.Count,
                    zcfzb_rows = p.ZcFzb.Count,
                    lyb_rows = p.Lyb.Count,
                    xjllb_rows = p.XjLlb.Count,
                    gbjg_rows = p.GbJg.Count,
                    earliest = p.EarliestBgDate,
                    latest = p.LatestBgDate,
                    zyzb_latest = p.ZyZb.LastOrDefault(),
                    lyb_latest = p.Lyb.LastOrDefault(),
                    xjllb_latest = p.XjLlb.LastOrDefault(),
                }));
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        // 查询：单股整期（主键前缀）/ 横截面（idx_rd）
        // GET /api/f10/{table}/600519?limit=30   → 该股全部期，报告期降序
        // GET /api/f10/{table}?date=2026-09-30   → 全市场该期横截面
        app.MapGet("/api/f10/{table}/{symbol}", async (string table, string symbol, int? limit,
            IServiceScopeFactory scopeFactory, CancellationToken ct) =>
        {
            try
            {
                var code = TqlexClient.ToBareCode(symbol); // 支持 600519.SH 等形式，库内主键为裸代码
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<F10DbContext>();
                var lim = Math.Clamp(limit ?? 40, 1, 500);
                IQueryable<object> q = table switch
                {
                    "zyzb" => db.ZyZb.Where(x => x.Symbol == code)
                                .OrderByDescending(x => x.ReportDate).Take(lim),
                    "zcfzb" => db.ZcFzb.Where(x => x.Symbol == code)
                                .OrderByDescending(x => x.ReportDate).Take(lim),
                    "lyb" => db.Lyb.Where(x => x.Symbol == code)
                              .OrderByDescending(x => x.ReportDate).Take(lim),
                    "xjllb" => db.XjLlb.Where(x => x.Symbol == code)
                                .OrderByDescending(x => x.ReportDate).Take(lim),
                    "gbjg" => db.GbJg.Where(x => x.Symbol == code)
                               .OrderByDescending(x => x.ReportDate).Take(lim),
                    _ => throw new ArgumentException("table 可选 zyzb/zcfzb/lyb/xjllb/gbjg"),
                };
                var rows = await q.ToListAsync(ct);
                return Results.Ok(Wrap(rows));
            }
            catch (ArgumentException e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 400);
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });

        app.MapGet("/api/f10/{table}", async (string table, DateOnly? date, int? limit,
            IServiceScopeFactory scopeFactory, CancellationToken ct) =>
        {
            try
            {
                if (date == null) throw new ArgumentException("缺少 date 参数（如 2026-09-30）");
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<F10DbContext>();
                var lim = Math.Clamp(limit ?? 5000, 1, 8000);
                IQueryable<object> q = table switch
                {
                    "zyzb" => db.ZyZb.Where(x => x.ReportDate == date).Take(lim),
                    "zcfzb" => db.ZcFzb.Where(x => x.ReportDate == date).Take(lim),
                    "lyb" => db.Lyb.Where(x => x.ReportDate == date).Take(lim),
                    "xjllb" => db.XjLlb.Where(x => x.ReportDate == date).Take(lim),
                    "gbjg" => db.GbJg.Where(x => x.ReportDate == date).Take(lim),
                    _ => throw new ArgumentException("table 可选 zyzb/zcfzb/lyb/xjllb/gbjg"),
                };
                var rows = await q.ToListAsync(ct);
                return Results.Ok(Wrap(rows));
            }
            catch (ArgumentException e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 400);
            }
            catch (Exception e)
            {
                return Results.Json(WrapError(e.Message), statusCode: 502);
            }
        });
    }
}
