using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TdxSharp.Api.Modules.F10Finance.Tqlex;

/// <summary>F10Finance 模块配置（appsettings "F10Finance" 节）</summary>
public sealed class F10Options
{
    /// <summary>TQLEX 服务基址</summary>
    public string TqlexBaseUrl { get; set; } = "http://static.tdx.com.cn:7615";

    /// <summary>MariaDB cw_f10 连接串；为空则采集跳过（仅 TQLEX 测试端点可用）</summary>
    public string ConnStr { get; set; } = "";

    /// <summary>增量扫描并发度（TQLEX 实测无限流，4 已经很快）</summary>
    public int Parallelism { get; set; } = 4;

    /// <summary>每日定时扫描时刻（HH:mm，服务器本地时间，默认 21:00 盘后披露窗口）</summary>
    public string DailyScanTime { get; set; } = "21:00";

    /// <summary>启动补跑窗口（小时）：服务在扫描时刻之后该窗口内重启才补跑，默认 12h 跨夜覆盖；0 关闭补跑</summary>
    public int CatchUpWindowHours { get; set; } = 12;

    /// <summary>调度开关（false 时 BackgroundService 空转，仍可手动触发）</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>采集器运行状态（进程内，供 /api/f10/progress）</summary>
public sealed class F10CollectorState
{
    private readonly object _lock = new();
    private string? _scanning;
    private string? _lastError;
    private DateTime? _lastScanStart;
    private DateTime? _lastScanEnd;
    private DateTime? _lastDailyScan;
    private long _scanned, _updated, _errors, _total;

    public bool IsScanning { get { lock (_lock) return _scanning != null; } }
    public string? ScanningReason { get { lock (_lock) return _scanning; } }
    public string? LastError { get { lock (_lock) return _lastError; } set { lock (_lock) _lastError = value; } }
    public DateTime? LastScanStart { get { lock (_lock) return _lastScanStart; } set { lock (_lock) _lastScanStart = value; } }
    public DateTime? LastScanEnd { get { lock (_lock) return _lastScanEnd; } set { lock (_lock) _lastScanEnd = value; } }
    public DateTime? LastDailyScan { get { lock (_lock) return _lastDailyScan; } set { lock (_lock) _lastDailyScan = value; } }

    public void BeginScan(string reason)
    {
        lock (_lock)
        {
            _scanning = reason;
            _scanned = _updated = _errors = _total = 0;
            _lastScanStart = DateTime.Now;
        }
    }
    public void EndScan()
    {
        lock (_lock)
        {
            _scanning = null;
            _lastScanEnd = DateTime.Now;
        }
    }
    public void SetTotal(long n) { lock (_lock) _total = n; }
    public void TickScanned() { Interlocked.Increment(ref _scanned); }
    public void TickUpdated() { Interlocked.Increment(ref _updated); }
    public void TickError() { Interlocked.Increment(ref _errors); }
    public (long total, long scanned, long updated, long errors) Snapshot()
    {
        lock (_lock) return (_total, Interlocked.Read(ref _scanned), Interlocked.Read(ref _updated), Interlocked.Read(ref _errors));
    }
}
