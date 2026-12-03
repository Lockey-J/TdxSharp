using Microsoft.EntityFrameworkCore;
using TdxSharp.Api.Modules.F10Finance.Parse;

namespace TdxSharp.Api.Modules.F10Finance.Storage;

/// <summary>单只股票一次落库的结果明细</summary>
public sealed class F10WriteResult
{
    public string Symbol { get; set; } = "";
    public int ZyZb { get; set; }
    public int ZcFzb { get; set; }
    public int Lyb { get; set; }
    public int XjLlb { get; set; }
    public int GbJg { get; set; }
    public DateOnly? LatestBgDate { get; set; }
    public long ElapsedMs { get; set; }

    public int Total => ZyZb + ZcFzb + Lyb + XjLlb + GbJg;
}

/// <summary>
/// 落库写入器。更新语义 = 先删后插（按 symbol）：报告期数据可能重发更正公告，
/// 全量覆盖该股票所有期最简单且幂等；84 期/表 × 5 表单股 <1 万行，秒级完成。
/// </summary>
public sealed class F10BulkWriter(F10DbContext db, ILogger<F10BulkWriter> log)
{
    public async Task<F10WriteResult> WriteAsync(F10ParsedData p, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var symbol = p.ZyZb.Count > 0 ? p.ZyZb[0].Symbol
                   : p.ZcFzb.Count > 0 ? p.ZcFzb[0].Symbol : "";
        if (string.IsNullOrEmpty(symbol))
            throw new InvalidOperationException("解析结果为空，无 symbol");

        var r = new F10WriteResult { Symbol = symbol };
        // 5 表同事务：先删后插若中途崩溃（历史上服务被 SIGBUS/SIGABRT 杀过多次），
        // 会出现"该股某表中途清空但 zyzb 已更新"的静默空洞——增量探针只看 zyzb 最新期，
        // 之后永远不会再采这只股票。事务保证要么全换、要么原样保留。
        // EnableRetryOnFailure 已开启，用户事务必须走执行策略包裹，否则 EF 直接报错。
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                r.ZyZb = await ReplaceAsync(db.ZyZb, symbol, p.ZyZb, ct);
                r.ZcFzb = await ReplaceAsync(db.ZcFzb, symbol, p.ZcFzb, ct);
                r.Lyb = await ReplaceAsync(db.Lyb, symbol, p.Lyb, ct);
                r.XjLlb = await ReplaceAsync(db.XjLlb, symbol, p.XjLlb, ct);
                r.GbJg = await ReplaceAsync(db.GbJg, symbol, p.GbJg, ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                db.ChangeTracker.Clear();
                try { await tx.RollbackAsync(CancellationToken.None); } catch { /* 连接可能已断，忽略 */ }
                throw;
            }
        });
        r.LatestBgDate = p.LatestBgDate;
        r.ElapsedMs = sw.ElapsedMilliseconds;
        log.LogInformation("F10 落库 {Symbol}: zyzb={A} zcfzb={B} lyb={C} xjllb={D} gbjg={E} 共{Total}行 {Ms}ms",
            symbol, r.ZyZb, r.ZcFzb, r.Lyb, r.XjLlb, r.GbJg, r.Total, r.ElapsedMs);
        return r;
    }

    private async Task<int> ReplaceAsync<T>(DbSet<T> set, string symbol, List<T> rows, CancellationToken ct)
        where T : class
    {
        if (rows.Count == 0) return 0;
        await set.Where(x => EF.Property<string>(x, "Symbol") == symbol).ExecuteDeleteAsync(ct);
        set.AddRange(rows);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear(); // 全市场扫描时控制内存
        return rows.Count;
    }
}
