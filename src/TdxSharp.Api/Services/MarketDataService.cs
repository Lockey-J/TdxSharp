using System.Collections.Concurrent;
using System.Text.Json;
using TdxSharp;
using TdxSharp.Api.Modules.F10Finance.Storage;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

namespace TdxSharp.Api.Services;

/// <summary>
/// 共享行情连接管理：标准行情单例复用（带断线重连），
/// 请求经信号量串行化以适配通达信单连接的请求-响应模型。
/// </summary>
public class MarketDataService : IDisposable
{
    // 连接池：多条并行连接摊薄单连接的网络 RTT 开销（服务器出网链路较慢）。
    // 默认 12 条，分散到 12 台不同服务器（Hosts.All 共 41 台），
    // 单服务器策略（2026-11-25 按需求去除多行情服务器轮询）。
    // 请求 round-robin 轮询分发。默认 50 并发连接（2026-11-25 压测验证:
    // 50 连接单服务器 311 req/s = 24902 标的/秒零限流, 实时快照接口容量富余）。
    // 可用环境变量调整: TDX_POOL_SIZE（总连接数, 1~400）、TDX_POOL_PER_HOST（每台上限）。
    // 2026-11-26 按需求改回多台分布: 4 台 x 每台 40 = 160 连接（单台 TDX 登录会话
    // 上限实测约 50, 每台 40 安全; slot 按组映射服务器, DialHostsAsync 保留故障回退）。
    // 2026-12-03 上限 200→400: 支撑 PER_HOST=8 时 40 台 x 8 = 320 连接。
    private static readonly int PoolSize = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_POOL_SIZE"), out var n) && n > 0 ? n : 160,
        1, 400);
    private static readonly int PerHost = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_POOL_PER_HOST"), out var ph) && ph > 0 ? ph : 40,
        1, 45);
    private readonly StConn?[] _pool = new StConn[PoolSize];
    private readonly SemaphoreSlim[] _gates;
    private int _rr;

    // 实时行情专用池 (2026-11-30): realtime 是高频轻量请求, 与 intraday 分钟
    // 批量拉取(TSP 订阅每 7-10s 一轮全市场)共用主池时, per-slot 锁排队会让
    // realtime 卡 20-186s。独立池物理隔离, 互不抢占。
    // 80 槽 (2026-12-03): 全市场快照扫描从主池迁到实时池后，扫描并发 70 + depth5
    // 需要同时落脚；40 槽时扫描 70 批要排两波且与 depth5 互抢（实测 650ms/轮、最差 1s+）。
    private static readonly int RtPoolSize = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_RT_POOL_SIZE"), out var rn) && rn > 0 ? rn : 80,
        1, 120);
    private readonly StConn?[] _rtPool = new StConn[RtPoolSize];
    private readonly SemaphoreSlim[] _rtGates;
    private readonly SemaphoreSlim[] _rtInitGates;

    // 池占用观测（诊断端点 /api/debug/pool 用）：当前占用 + 历史峰值。
    // 只统计"已拿到 slot 闸门"的请求，即真实并发请求数，不含等闸门的排队者。
    private int _poolInUse, _poolPeak, _rtPoolInUse, _rtPoolPeak;

    private void PoolEnter(bool rt)
    {
        if (rt)
        {
            var v = Interlocked.Increment(ref _rtPoolInUse);
            UpdatePeak(ref _rtPoolPeak, v);
        }
        else
        {
            var v = Interlocked.Increment(ref _poolInUse);
            UpdatePeak(ref _poolPeak, v);
        }
    }

    private void PoolExit(bool rt)
    {
        if (rt) Interlocked.Decrement(ref _rtPoolInUse);
        else Interlocked.Decrement(ref _poolInUse);
    }

    private static void UpdatePeak(ref int peak, int v)
    {
        int cur;
        while (v > (cur = Volatile.Read(ref peak)))
        {
            if (Interlocked.CompareExchange(ref peak, v, cur) == cur) break;
        }
    }
    private int _rtRr;
    private DateTime _lastRtKeepAlive = DateTime.MinValue;
    // 实时池节点分配(全节点轮转, 不按区域): Hosts.All 共 41 节点。主池 160 连接
    // PerHost=4 均摊节点 0-39(各 4 会话); 实时池 40 连接错开半圈(offset=20 → 节点
    // 20-29)各 4 会话 — 重叠节点总负载 8 会话, 远低于实测单节点上限 64+
    // (2026-11-30 dial-burst 压测: 顺序拨 80 全成功; 饱和节点拒新会话)。
    // "认节点": 请求超时/踢连接的节点进入 _badHosts 冷却(10 分钟), 拨号时后置;
    // 线路故障漂移兜底不变。
    private static readonly int RtPerHost = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_RT_PER_HOST"), out var rph) && rph > 0 ? rph : 4,
        1, 45);
    private static readonly int RtHostOffset = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_RT_HOST_OFFSET"), out var rho) ? rho : 20,
        0, 40);
    // 每个 slot 独立建连锁: 大池(50 连接)惰性建立时, 全局单锁会让建连串行
    // （50 × ~0.4s ≈ 20 秒, 2026-11-25 实测首次 realtime_all 17.7s 的主因）；
    // per-slot 锁允许多连接并行拨号, 首次请求建连 ~1-2 秒。
    private readonly SemaphoreSlim[] _initGates;
    private readonly ILogger<MarketDataService> _logger;
    private readonly IF10FinanceReader? _f10Reader;

    public MarketDataService(ILogger<MarketDataService> logger, IF10FinanceReader? f10Reader = null)
    {
        _logger = logger;
        _f10Reader = f10Reader;
        _gates = Enumerable.Range(0, PoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        _initGates = Enumerable.Range(0, PoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        _rtGates = Enumerable.Range(0, RtPoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        _rtInitGates = Enumerable.Range(0, RtPoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        _exGates = Enumerable.Range(0, ExPoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        _exInitGates = Enumerable.Range(0, ExPoolSize).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        EnsureFloatSharesAsync(); // 后台 F10 流通股本补全 (24h 刷新)
        EnsureIndexEtfNamesAsync(); // 后台指数/ETF 维表预热 → 名称索引补全
        if (SweepUseRtPool)
        {
            _rtWarm = WarmRtPoolAsync(); // 扫描走 rt 池 → 先慢速拨号，避免首轮 22s 长尾
        }
        StartIntradaySweepLoop(); // 盘中全市场快照扫描 → 分钟线聚合器 (~0.5s 一轮)
    }

    private Task _rtWarm = Task.CompletedTask;

    /// <summary>
    /// 实时池慢速预热：分批 8 条并行拨号。重启后若由扫描首轮一次性拉起 70 批
    /// (≈70 条 TCP 同时 connect 到 21 个节点)，实测首轮要 22s（拨号互相拖 + 失败重试），
    /// TSP 这段时间拿到的 realtime 全是裸拉。分批拨号把长尾摊平到 ~5s。
    /// </summary>
    private async Task WarmRtPoolAsync()
    {
        var t0 = DateTime.Now;
        var ok = 0;
        try
        {
            for (int i = 0; i < RtPoolSize; i += 8)
            {
                var batch = Enumerable.Range(i, Math.Min(8, RtPoolSize - i));
                var results = await Task.WhenAll(batch.Select(async idx =>
                {
                    try { await GetRtConnAsync(idx, CancellationToken.None); return 1; }
                    catch { return 0; }
                }));
                ok += results.Sum();
                await Task.Delay(80);
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "实时池预热异常");
        }
        _logger.LogInformation("实时池预热完成: {Ok}/{N} 槽, {Ms}ms", ok, RtPoolSize,
            (int)(DateTime.Now - t0).TotalMilliseconds);
    }

    private Task<StConn> GetConnAsync(int index, CancellationToken ct)
        => DialPoolConnAsync(_pool, _gates, _initGates, index, PerHost, 0, trackConn0: true, ct);

    private Task<StConn> GetRtConnAsync(int index, CancellationToken ct)
        => DialPoolConnAsync(_rtPool, _rtGates, _rtInitGates, index, RtPerHost, RtHostOffset,
            trackConn0: false, ct);

    private async Task<StConn> DialPoolConnAsync(StConn?[] pool, SemaphoreSlim[] gates,
        SemaphoreSlim[] initGates, int index, int perHost, int hostOffset,
        bool trackConn0, CancellationToken ct)
    {
        var conn = pool[index];
        if (conn != null && conn.Connected && conn.IsAlive())
        {
            return conn;
        }
        var initGate = initGates[index];
        // 健康持有者(拨号 30s 取消 + 8s 超时)最多占用 ~40s, 60s 必然异常。
        // 无界等待曾让后台维表拉取占死 slot 初始化闸门 → instruments gate 连锁
        // 占死 → TSP 指数/ETF 同步永久挂起(2026-12-08 实测)。
        if (!await initGate.WaitAsync(TimeSpan.FromSeconds(60), ct))
        {
            throw new TimeoutException($"连接[{index}]初始化闸门等待超时(拨号阻塞)");
        }
        try
        {
            conn = pool[index];
            if (conn != null && conn.Connected && conn.IsAlive())
            {
                return conn;
            }
            // Socket 级死连接(收盘后闲置被服务器踢, Connected 仍为 true)→ 毒化重建,
            // 避免第一波请求逐个撞死连接等 20s 超时(2026-11-30 晚间卡根因)。
            if (conn != null)
            {
                _badHosts[conn.Key] = DateTime.UtcNow;
                _logger.LogWarning("连接[{Index}]Socket 活性检查失败，强制重建: {Key}", index, conn.Key);
                try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
                conn = null;
                pool[index] = null;
                if (trackConn0 && index == 0) _conn0 = null;
            }
            // 节点分配: slot 按组映射 (index/perHost) + hostOffset —— 两池错开节点段,
            // 避免单节点会话叠加超限(dial-burst 实测单节点上限 64+, 节点饱和后拒新会话)。
            // DialHostsAsync 从映射台开始、保留故障回退（映射台不可用时自动漂移下一台）。
            var hostIdx = ((index / perHost) + hostOffset) % Hosts.All.Length;
            // 请求超时过的节点(半开连接: TCP 连得上但服务无响应)排到拨号序列末尾,
            // 冷却 10 分钟后恢复原优先级——避免重建拨号再次命中坏节点
            var now = DateTime.UtcNow;
            var rotated = Hosts.All.Skip(hostIdx).Concat(Hosts.All.Take(hostIdx))
                .OrderBy(h => _badHosts.TryGetValue(h, out var t) &&
                              now - t < TimeSpan.FromMinutes(10) ? 1 : 0)
                .ToArray();
            // 拨号候选收敛 + 可取消超时（2026-12-02 连接数爆炸根因修复）。
            // 教训: 原实现传全量 41 台 × 10s 超时（最坏 400s），外层却用
            // WaitAsync(60s) 直接抛弃 Task —— 底层拨号仍在跑, 最终建成的 StConn
            // 无人引用但内部心跳定时器持续保活 → 孤儿 socket 永不超时, 实测累积
            // 2214 条 ESTAB 到 7709（40 台 × ~50）。现改为: 首选台 + 3 台备份、
            // 真实 CancellationTokenSource 取消底层拨号, 并对迟到连接强制回收。
            var dialHosts = rotated.Take(4).ToArray();
            using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dialCts.CancelAfter(TimeSpan.FromSeconds(30));
            var dialTask = StConn.DialHostsAsync(dialHosts, new ConnectionOptions
            {
                Redial = true,
                TimeoutMs = 8000,
            }, dialCts.Token);
            try
            {
                conn = await dialTask;
            }
            catch
            {
                // 兜底: 取消信号到达前已建成/正在建成的连接必须销毁, 否则又是孤儿
                _ = dialTask.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        try { t.Result.Dispose(); } catch { /* 忽略回收异常 */ }
                    }
                }, TaskContinuationOptions.ExecuteSynchronously);
                throw;
            }
            conn.Disconnected += key => _logger.LogWarning("行情连接[{Index}]断开: {Key}", index, key);
            conn.Reconnected += key => _logger.LogInformation("行情连接[{Index}]已重连: {Key}", index, key);
            pool[index] = conn;
            if (trackConn0 && index == 0) _conn0 = conn;
            return conn;
        }
        finally
        {
            initGate.Release();
        }
    }

    /// <summary>请求超时过的节点冷却表(半开连接特征: TCP 可建/已建但服务无响应)。重建拨号时后置。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _badHosts = new();

    private void PoisonConnection(StConn?[] pool, int slot, StConn? conn, string reason, object? ctx = null)
    {
        if (conn == null) return;
        // 只摘除"仍是该槽当前连接"的那一个。原实现无条件 pool[slot] = null:
        // 若在毒化之前该槽已被别的线程重连成功换成了新连接, 这行会把**新连接**
        // 从槽里摘掉却不释放 —— 它变成无人引用的孤儿, 内部心跳定时器继续保活,
        // socket 永不超时。2026-12-02 分笔压测实测: 240 并发连续毒化后连接数
        // 从 200 涨到 400(恰好 2 倍) 且空闲状态仍持续增长。
        var cur = Interlocked.CompareExchange(ref pool[slot], null, conn);
        if (!ReferenceEquals(cur, conn))
        {
            // 槽已换新连接: 本次毒化只让旧连接失效, 不动槽位
            _badHosts[conn.Key] = DateTime.UtcNow;
            _logger.LogWarning("连接[{Slot}]{Ctx}{Reason}，旧连接已失效(槽已换新连接): {Key}",
                slot, ctx, reason, conn.Key);
            try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
            return;
        }
        _badHosts[conn.Key] = DateTime.UtcNow;
        _logger.LogWarning("连接[{Slot}]{Ctx}{Reason}，强制重建并冷却节点: {Key}", slot, ctx, reason, conn.Key);
        try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
        if (ReferenceEquals(pool, _pool) && slot == 0) _conn0 = null;
    }

    /// <summary>实时池逐 slot 快照（诊断用）：连接键/活性/状态，不触发拨号。</summary>
    public List<object> RtPoolSnapshot()
    {
        var rows = new List<object>();
        for (int i = 0; i < _rtPool.Length; i++)
        {
            var conn = _rtPool[i];
            rows.Add(new
            {
                slot = i,
                key = conn?.Key,
                connected = conn?.Connected,
                alive = conn?.IsAlive(),
            });
        }
        return rows;
    }

    /// <summary>连接池中各连接的服务器地址（触发惰性建立后返回）</summary>
    public string[] PoolKeys()
    {
        var keys = new string?[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            keys[i] = GetConnAsync(i, CancellationToken.None).GetAwaiter().GetResult().Key;
        }
        return keys.Where(k => k != null).Cast<string>().ToArray();
    }

    /// <summary>调试用原始响应访问（走连接池第一个连接）</summary>
    /// <summary>调试：发送帧并返回原始 Response（临时切直通解码）</summary>
    public async Task<object?> DebugSendAsync(Frame f, CancellationToken ct)
    {
        var conn = await GetConnAsync(0, ct);
        var original = conn.Connection.Decode;
        conn.Connection.Decode = (r, _) => r;
        try
        {
            return await conn.Connection.SendFrameAsync(f, null, ct);
        }
        finally
        {
            conn.Connection.Decode = original;
        }
    }

    private StConn? _conn0;

    /// <summary>轮询取连接执行请求；失败等重连后重试</summary>
    private async Task<T> SendAsync<T>(Func<StConn, Task<T>> action, CancellationToken ct,
        int timeoutSec = 20, int retries = 2, bool useRtPool = false)
    {
        int slot = Interlocked.Increment(ref useRtPool ? ref _rtRr : ref _rr) % (useRtPool ? RtPoolSize : PoolSize);
        var pool = useRtPool ? _rtPool : _pool;
        var gates = useRtPool ? _rtGates : _gates;
        for (int attempt = 0; ; attempt++)
        {
            var conn = useRtPool
                ? await GetRtConnAsync(slot, ct)
                : await GetConnAsync(slot, ct);
            // slot 闸门必须有等待上限（2026-12-03 全市场扫描 rounds 卡死根因）：
            // 一旦某个持有者异常退出没释放/底层请求挂住，无上限 WaitAsync 会让调用方
            // 永久阻塞，扫描轮 WhenAll 再也回不来，而进程看起来一切健康(缓存靠修复轮
            // 续命)，只能靠重启恢复。给到 2 倍请求超时即可判定为池阻塞。
            if (!await gates[slot].WaitAsync(TimeSpan.FromSeconds(Math.Max(5, timeoutSec * 2)), ct))
            {
                throw new TimeoutException($"连接池 slot {slot} 闸门等待超时(池阻塞)");
            }
            PoolEnter(useRtPool);
            try
            {
                return await action(conn).WaitAsync(TimeSpan.FromSeconds(timeoutSec), ct);
            }
            catch (Exception e) when (attempt < retries && !ct.IsCancellationRequested)
            {
                _logger.LogError(e, "请求失败（第 {Attempt} 次），等待重连后重试", attempt + 1);
                // 协议失步（数据长度不足等）：TCP 仍连着但解码流已错位, 之后会静默
                // 返回空帧毒化整个池位。请求超时(TimeoutException): TCP 半开连接
                // (连得上但服务无响应)会永远复用坏连接 → 每次重试再耗满超时。
                // 两者都强制丢弃重建 + 节点冷却, 让拨号取新连接(避开坏节点)。
                if (e is InvalidDataException or TimeoutException or IOException && conn != null)
                {
                    PoisonConnection(pool, slot, conn,
                        e is TimeoutException ? "请求超时(疑似半开连接)"
                        : e is IOException ? "连接被对端断开(节点踢连接)" : "协议失步");
                }
                await Task.Delay(2000, ct);
            }
            finally
            {
                PoolExit(useRtPool);
                gates[slot].Release();
            }
        }
    }

    /// <summary>
    /// 在调用方已持有的连接上执行请求（不再另占池槽）。
    /// 用于 SendParallelAsync 内部需要多步协议调用的场景：外层已占 1 槽，
    /// 内层若再走 SendAsync 会重复占槽（每只 2 槽，chunk 大时自锁）。
    /// 不在此重试——异常向上抛，由外层按批次策略重取连接重试。
    /// </summary>
    private static Task<T> SendOnAsync<T>(StConn conn, Func<StConn, Task<T>> action, int timeoutSec)
        => action(conn).WaitAsync(TimeSpan.FromSeconds(timeoutSec));

    /// <summary>并行执行一批请求（各连接独立），返回 (索引, 结果或异常)</summary>
    /// <param name="timeoutSec">
    /// 单只整体超时。默认 30s 适合单次协议调用；内部含多步调用（如除权因子 = GBBQ + 日K）
    /// 必须放宽，否则内层还没跑完外层就先抛 TimeoutException 并毒化连接。
    /// </param>
    private async Task<List<object>> SendParallelAsync<T>(string[] symbols,
        Func<StConn, string, CancellationToken, Task<T>> action, CancellationToken ct,
        bool useRtPool = false, int timeoutSec = 30)
    {
        int poolSize = useRtPool ? RtPoolSize : PoolSize;
        var pool = useRtPool ? _rtPool : _pool;
        var gates = useRtPool ? _rtGates : _gates;
        var tasks = symbols.Select(async (sym, idx) =>
        {
            int slot = Interlocked.Increment(ref useRtPool ? ref _rtRr : ref _rr) % poolSize;
            for (int attempt = 0; ; attempt++)
            {
                var conn = useRtPool
                    ? await GetRtConnAsync(slot, ct)
                    : await GetConnAsync(slot, ct);
                await gates[slot].WaitAsync(ct);
                PoolEnter(useRtPool);
                try
                {
                    return (Sym: sym, Ok: true, Data: (object?)await action(conn, sym, ct).WaitAsync(TimeSpan.FromSeconds(timeoutSec), ct), Err: (string?)null);
                }
                catch (Exception e)
                {
                    if (attempt >= 1 || ct.IsCancellationRequested)
                    {
                        // 最终失败同样毒化: 超时/失步的半开连接不留在池里
                        if (e is InvalidDataException or TimeoutException or IOException && conn != null)
                        {
                            PoisonConnection(pool, slot, conn,
                                e is TimeoutException ? "请求超时(疑似半开连接)" : e is IOException ? "连接被对端断开(节点踢连接)" : "协议失步",
                                $"({sym})");
                        }
                        return (Sym: sym, Ok: false, Data: null, Err: e.Message);
                    }
                    // 协议失步毒化连接: 同 SendAsync, 强制丢弃重建; 超时同理(半开连接复用会循环耗满超时)
                    if (e is InvalidDataException or TimeoutException or IOException && conn != null)
                    {
                        PoisonConnection(pool, slot, conn,
                            e is TimeoutException ? "请求超时(疑似半开连接)" : e is IOException ? "连接被对端断开(节点踢连接)" : "协议失步",
                            $"({sym})");
                    }
                    await Task.Delay(1500, ct);
                }
                finally
                {
                    PoolExit(useRtPool);
                    gates[slot].Release();
                }
            }
        }).ToArray();
        var results = await Task.WhenAll(tasks);
        var list = new List<object>();
        foreach (var r in results)
        {
            if (r.Ok && r.Data != null)
            {
                if (r.Data is IEnumerable<object> many)
                {
                    list.AddRange(many);
                }
                else
                {
                    list.Add(r.Data);
                }
            }
            else
            {
                _logger.LogWarning("批量请求 {Sym} 失败: {Err}", r.Sym, r.Err);
            }
        }
        return list;
    }

    // ---------- instruments ----------

    // 标的维表缓存: 全市场代码表翻页很重(盘中与修复轮争抢连接可拖到 20 秒),
    // 且并发重建在 _instrumentsGate 上串行——40 个并发批次同时 miss 时会排队
    // 20 秒(2026-11-25 realtime_all 实测)。维表日频变化, 缓存 60 分钟足够。
    private List<object>? _instrumentsStockCache;
    private DateTime _instrumentsStockCacheTime;
    private List<object>? _instrumentsIndexCache;
    private DateTime _instrumentsIndexCacheTime;
    private List<object>? _instrumentsEtfCache;
    private DateTime _instrumentsEtfCacheTime;
    private readonly SemaphoreSlim _instrumentsGate = new(1, 1);

    // 股本/上市日期 enrich 结果(symbol → 信息), 由 EnrichLoop 低频逐股拉 FinanceInfo。
    // TSP 维表契约需要 listing_date/total_shares/float_shares(换手率与市值回退源),
    // 通达信代码表协议不携带, 只能逐股 FinanceInfo 获取(全市场 34 并发约 2-3 分钟)。
    private readonly Dictionary<string, (double? IpoYmd, double? TotalShares, double? FloatShares)>
        _stockShareInfo = new();

    /// <summary>涨跌停限制(百分点)。按号段规则: 科创板/创业板 20%, 北交所 30%, 主板 10%, ST 5%。</summary>
    private static double ComputeLimit(string code, string name, string exchange)
    {
        if (exchange == "BJ") return 30;
        if (code.StartsWith("68")) return 20;   // 科创板(ST 不适用 5% 特例)
        if (code.StartsWith("30")) return 20;   // 创业板注册制
        if (name.Contains("ST") || name.Contains("退")) return 5;
        return 10;
    }

    /// <summary>构建单个维表行(字典形态, 便于 enrich 后填充 ext)。</summary>
    /// tickSize/limitUp/limitDown 为 null 时按代码表 Decimal 与号段规则推导(DB 行则用库值)。
    private Dictionary<string, object?> BuildInstrumentRow(
        string symbol, string name, string code, string exchange, string assetType,
        sbyte decimals, double? ipoYmd = null, double? totalShares = null, double? floatShares = null,
        double? tickSize = null, double? limitUp = null, double? limitDown = null)
    {
        var ext = new Dictionary<string, object?>();
        if (assetType == "stock")
        {
            // tick_size 从代码表 Decimal 推导(2 → 0.01); 涨跌停为百分点数值(10 表示 10%)
            ext["tick_size"] = tickSize ?? (decimals > 0 ? Math.Pow(10, -decimals) : 0.01);
            var limit = limitUp ?? ComputeLimit(code, name, exchange);
            ext["limit_up"] = limit;
            ext["limit_down"] = limitDown ?? limit;
            ext["listing_date"] = FormatYmd(ipoYmd);
            ext["total_shares"] = totalShares;
            ext["float_shares"] = floatShares;
        }
        var row = new Dictionary<string, object?>
        {
            ["symbol"] = symbol,
            ["name"] = name,
            ["code"] = code,
            ["exchange"] = exchange,
            ["region"] = "CN",
            ["type"] = assetType,
            ["asset_type"] = assetType,
            ["source"] = "tdx",
        };
        if (ext.Count > 0)
        {
            row["ext"] = ext;
        }
        return row;
    }

    /// <summary>"yyyy-MM-dd" → yyyyMMdd 数值(备用转换)。</summary>
    private static double? ParseYmdOrNull(string? ymd) =>
        DateOnly.TryParse(ymd, out var d) ? d.Year * 10000 + d.Month * 100 + d.Day : null;

    /// <summary>yyyyMMdd 数值 → "yyyy-MM-dd"(非法/空返回 null)。</summary>
    private static string? FormatYmd(double? ymd)
    {
        if (ymd is not > 19000101)
        {
            return null;
        }
        var v = ymd.Value;
        return $"{(long)v / 10000:D4}-{(long)v / 100 % 100:D2}-{(long)v % 100:D2}";
    }

    /// <summary>维表行(字典)取字符串字段, 兼容旧匿名对象形态。</summary>
    private static string RowStr(object row, string key) =>
        row is Dictionary<string, object?> d && d.TryGetValue(key, out var v)
            ? (string?)v ?? "" : "";

    // 维表行字段双兼容读取: 行已是 Dictionary 形态, dynamic 反射取字段会抛
    // RuntimeBinderException —— 全部改走本 helper (Dictionary 优先, 反射兜底旧匿名对象)。
    private static string? SymOf(object? row) => RowField(row, "symbol");
    private static string? NameOf(object? row) => RowField(row, "name");

    private static string? RowField(object? row, string key) =>
        row switch
        {
            Dictionary<string, object?> d when d.TryGetValue(key, out var v) => v as string,
            null => null,
            _ => row.GetType().GetProperty(key)?.GetValue(row) as string,
        };

    /// <summary>
    /// 股本 enrich 循环: 低频(启动后 90 秒首轮 + 每日 06:40)对全市场股票逐股拉 FinanceInfo,
    /// 补 ext 的 listing_date/total_shares/float_shares, 完成后失效缓存并重建落盘。
    /// 北交所无 FinanceInfo 协议支持, 保持 null(TSP 按契约容忍缺失)。
    /// </summary>
    public async Task StartInstrumentsEnrichLoopAsync(CancellationToken ct)
    {
        _logger.LogInformation("股本 enrich 循环启动(90s 后首轮, 此后每日 06:40)");
        var lastRunDate = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(90), ct);
                var today = DateTime.Today;
                if (lastRunDate == today)
                {
                    var next = today.AddDays(1).AddHours(6).AddMinutes(40);
                    var wait = next - DateTime.Now;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, ct);
                    }
                    today = DateTime.Today;
                }
                lastRunDate = today;
                await EnrichStockShareInfoAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogWarning("股本 enrich 循环异常(忽略): {Msg}", e.Message);
                await Task.Delay(TimeSpan.FromMinutes(10), ct);
            }
        }
    }

    private async Task EnrichStockShareInfoAsync(CancellationToken ct)
    {
        _logger.LogInformation("股本 enrich 开始");
        // 先确保基础维表已建(磁盘缓存命中则秒回)
        var rows = await GetInstrumentsAsync("stock", ct);
        var symbols = rows
            .Select(r => RowStr(r, "symbol"))
            .Where(s => !s.EndsWith(".BJ"))
            .ToList();
        if (symbols.Count == 0)
        {
            _logger.LogWarning("股本 enrich 跳过: 维表为空");
            return;
        }
        _logger.LogInformation("股本 enrich 开始拉取 {Count} 只 FinanceInfo", symbols.Count);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 注意: action 返回集合会被 SendParallelAsync 展开为多项, 故用元组包装单结果
        var enriched = await SendParallelAsync(symbols.ToArray(), async (conn, sym, token) =>
        {
            var (code, _) = ParseSymbol(sym);
            var fi = await conn.GetFinanceInfoAsync(code, token);
            return (Sym: sym, Ipo: (double)fi.IpoDate,
                Total: (double)fi.ZongGuBen, Float: (double)fi.LiuTongGuBen);
        }, ct);
        _logger.LogInformation("股本 enrich 拉取完成: {Got}/{Total}, 耗时 {Sec:F0}s",
            enriched.Count, symbols.Count, sw.Elapsed.TotalSeconds);
        var updated = 0;
        lock (_stockShareInfo)
        {
            foreach (var item in enriched)
            {
                if (item is not (string Sym, double Ipo, double Total, double Float)) continue;
                if (Total is > 0)
                {
                    _stockShareInfo[Sym] = (Ipo is > 19000101 ? Ipo : null, Total, Float);
                    updated++;
                }
            }
        }
        // 就地更新缓存行(不触发代码表重建, 避开 gate 竞争): rows 与内存缓存是同一 List 引用,
        // 直接把股本/上市日期写进行内 ext, 再刷新缓存时间戳并重写磁盘缓存
        foreach (var r in rows)
        {
            if (r is not Dictionary<string, object?> d ||
                !d.TryGetValue("symbol", out var symObj) ||
                !d.TryGetValue("ext", out var extObj) ||
                extObj is not Dictionary<string, object?> ext ||
                !_stockShareInfo.TryGetValue((string)symObj!, out var si))
            {
                continue;
            }
            ext["listing_date"] = FormatYmd(si.IpoYmd);
            ext["total_shares"] = si.TotalShares;
            ext["float_shares"] = si.FloatShares;
        }
        _instrumentsStockCacheTime = DateTime.UtcNow;
        WriteInstrumentsDiskCache(rows);
        _logger.LogInformation(
            "股本 enrich 完成: {Updated}/{Total} 只, 耗时 {Sec:F0}s, 维表已重烘落盘",
            updated, symbols.Count, sw.Elapsed.TotalSeconds);
    }

    public async Task<List<object>> GetInstrumentsAsync(string assetType, CancellationToken ct)
    {
        if (assetType == "stock" && _instrumentsStockCache != null &&
            DateTime.UtcNow - _instrumentsStockCacheTime < TimeSpan.FromHours(24))
        {
            return _instrumentsStockCache;
        }
        if (assetType == "index" && _instrumentsIndexCache != null &&
            DateTime.UtcNow - _instrumentsIndexCacheTime < TimeSpan.FromHours(24))
        {
            return _instrumentsIndexCache;
        }
        if (assetType == "etf" && _instrumentsEtfCache != null &&
            DateTime.UtcNow - _instrumentsEtfCacheTime < TimeSpan.FromHours(24))
        {
            return _instrumentsEtfCache;
        }
        // index/etf: 内存缓存失效先读磁盘缓存(秒回, 网络拉取存在无界等待风险);
        // 只有磁盘缓存也缺失才走网络拉取
        if (assetType is "index" or "etf")
        {
            var diskRows = TryReadInstrumentsDiskCache(assetType);
            if (diskRows is { Count: > 0 })
            {
                if (assetType == "index")
                {
                    _instrumentsIndexCache = diskRows;
                    _instrumentsIndexCacheTime = DateTime.UtcNow;
                }
                else
                {
                    _instrumentsEtfCache = diskRows;
                    _instrumentsEtfCacheTime = DateTime.UtcNow;
                }
                InvalidateNameIndex();
                return diskRows;
            }
        }
        bool acquired = _instrumentsGate.Wait(0);
        _logger.LogInformation("维表拉取 {Type}: gate={Acq}, acquired={Acquired}",
            assetType, acquired ? "直接获取" : "排队等待", acquired);
        try
        {
            if (!acquired)
            {
                await _instrumentsGate.WaitAsync(ct);
                if (assetType == "stock" && _instrumentsStockCache != null &&
                    DateTime.UtcNow - _instrumentsStockCacheTime < TimeSpan.FromHours(24))
                {
                    return _instrumentsStockCache;
                }
                if (assetType == "index" && _instrumentsIndexCache != null &&
                    DateTime.UtcNow - _instrumentsIndexCacheTime < TimeSpan.FromHours(24))
                {
                    return _instrumentsIndexCache;
                }
                if (assetType == "etf" && _instrumentsEtfCache != null &&
                    DateTime.UtcNow - _instrumentsEtfCacheTime < TimeSpan.FromHours(24))
                {
                    return _instrumentsEtfCache;
                }
            }
            var exchanges = assetType switch
            {
                "index" => new[] { Exchange.SH, Exchange.SZ },
                "etf" => new[] { Exchange.SH, Exchange.SZ },
                _ => new[] { Exchange.SH, Exchange.SZ },
            };
        // 北交所不支持标准代码表协议（Go 版注释：北交所使用 zhb 报表来源），
        // 从 zhb.zip 的 tdxbjmore.cfg 获取代码与名称
        var bjList = assetType == "stock" ? await GetBjInstrumentsAsync(ct) : new List<object>();
        var result = new List<object>();
        foreach (var ex in exchanges)
        {
            // 全市场代码表分页多，放宽总超时到 180 秒
            // 全市场代码表分页多，放宽到 180 秒
            _logger.LogInformation("维表拉取 {Type}: {Ex} 代码表开始", assetType, ex);
            var resp = await SendAsync(c => c.GetCodeAllAsync(ex, ct), ct, timeoutSec: 180);
            _logger.LogInformation("维表拉取 {Type}: {Ex} 代码表完成 {Count} 条", assetType, ex, resp.Count);
            var suffix = ex == Exchange.SH ? "SH" : ex == Exchange.SZ ? "SZ" : "BJ";
            foreach (var code in resp.List)
            {
                var full = ex.Abbr() + code.Symbol;   // sh600000 形态, 仅供号段过滤
                var symbol = $"{code.Symbol}.{suffix}"; // 600000.SH 形态, TSP 契约
                var kind = assetType;
                if (assetType == "stock")
                {
                    // 按号段过滤：股票数据集只返回股票
                    if (!Market.IsStock(full))
                    {
                        continue;
                    }
                }
                else if (assetType == "etf")
                {
                    if (!Market.IsETF(full))
                    {
                        continue;
                    }
                }
                else if (assetType == "index")
                {
                    if (!Market.IsIndex(full))
                    {
                        continue;
                    }
                }
                if (_stockShareInfo.TryGetValue(symbol, out var si))
                {
                    result.Add(BuildInstrumentRow(symbol, code.Name, code.Symbol, suffix, kind,
                        code.Decimal, si.IpoYmd, si.TotalShares, si.FloatShares));
                }
                else
                {
                    result.Add(BuildInstrumentRow(symbol, code.Name, code.Symbol, suffix, kind, code.Decimal));
                }
            }
        }
        result.AddRange(bjList);
        if (assetType == "stock")
        {
            _instrumentsStockCache = result;
            _instrumentsStockCacheTime = DateTime.UtcNow;
            // 此日志用于快速判定缺口在 tdxsharp 还是 TSP 同步侧
            static string Ex(object? r) =>
                r is Dictionary<string, object?> d && d.TryGetValue("exchange", out var e)
                    ? (string?)e ?? "" : "";
            _logger.LogInformation(
                "股票维表刷新: 共 {Total} (SH {SH} / SZ {SZ} / BJ {BJ})",
                result.Count,
                result.Count(x => Ex(x) == "SH"),
                result.Count(x => Ex(x) == "SZ"),
                result.Count(x => Ex(x) == "BJ"));
            WriteInstrumentsDiskCache(result);
        }
        else if (assetType == "index")
        {
            _instrumentsIndexCache = result;
            _instrumentsIndexCacheTime = DateTime.UtcNow;
            _logger.LogInformation("指数维表刷新: 共 {Total}", result.Count);
            WriteInstrumentsDiskCache(result, "index");
            InvalidateNameIndex();
        }
        else if (assetType == "etf")
        {
            _instrumentsEtfCache = result;
            _instrumentsEtfCacheTime = DateTime.UtcNow;
            _logger.LogInformation("ETF 维表刷新: 共 {Total}", result.Count);
            WriteInstrumentsDiskCache(result, "etf");
            InvalidateNameIndex();
        }
        return result;
    }
    finally
    {
        if (acquired)
        {
            _instrumentsGate.Release();
        }
    }
    }

    private List<object>? _bjCache;

    // 维表磁盘缓存: tickflow 兼容路由用 (SDK 30s 超时扛不住冷启动 180s 全页拉取,
    // 落盘后 TSP 同步始终秒回; 每次内存缓存成功重建时刷新)
    // 2026-12-08 推广到 index/etf: 指数/ETF 代码表的网络拉取在启动窗口后存在
    // 无界等待(实测占死 instruments gate, TSP 指数同步因此拿不到数据),
    // 与 stock 同样落盘 + 秒回, 网络拉取只在磁盘缓存缺失时发生。
    private static string InstrumentsDiskPath(string assetType) => Path.Combine(
        AppContext.BaseDirectory, "cache", $"instruments_{assetType}.json");

    /// <summary>维表磁盘缓存 JSON(无则 null)。供 tickflow 兼容路由快速返回。</summary>
    public string? TryGetInstrumentsDiskCacheJson(string assetType = "stock")
    {
        try
        {
            var path = InstrumentsDiskPath(assetType);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e)
        {
            _logger.LogWarning("维表磁盘缓存读取失败(忽略): {Type} {Msg}", assetType, e.Message);
            return null;
        }
    }

    /// <summary>读盘并反序列化维表(损坏/缺失返回 null)。
    /// 注意: 必须转回 Dictionary&lt;string, object?&gt; 行结构 —— 直接 Deserialize&lt;List&lt;object&gt;&gt;
    /// 得到的是 JsonElement, SymOf/NameOf 等 `is Dictionary` 模式匹配全部失效。</summary>
    private List<object>? TryReadInstrumentsDiskCache(string assetType)
    {
        var json = TryGetInstrumentsDiskCacheJson(assetType);
        if (json == null) return null;
        try
        {
            var arr = JsonSerializer.Deserialize<List<JsonElement>>(json);
            if (arr == null) return null;
            var rows = new List<object>(arr.Count);
            foreach (var e in arr)
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                rows.Add(JsonElementToRow(e));
            }
            return rows.Count > 0 ? rows : null;
        }
        catch (Exception e)
        {
            _logger.LogWarning("维表磁盘缓存反序列化失败(忽略): {Type} {Msg}", assetType, e.Message);
            return null;
        }
    }

    private static Dictionary<string, object?> JsonElementToRow(JsonElement e)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            d[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Number => p.Value.GetDouble(),
                JsonValueKind.True or JsonValueKind.False => (object?)p.Value.GetBoolean(),
                JsonValueKind.Object => JsonElementToRow(p.Value),      // ext 嵌套对象
                JsonValueKind.Array => JsonSerializer.Deserialize<List<object?>>(p.Value.GetRawText()),
                _ => null,
            };
        }
        return d;
    }

    private void WriteInstrumentsDiskCache(List<object> rows, string assetType = "stock")
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(InstrumentsDiskPath(assetType))!);
            var json = JsonSerializer.Serialize(rows);
            File.WriteAllText(InstrumentsDiskPath(assetType), json);
        }
        catch (Exception e)
        {
            _logger.LogWarning("维表磁盘缓存写入失败(忽略): {Type} {Msg}", assetType, e.Message);
        }
    }

    /// <summary>北交所代码表（来自 zhb.zip 的 tdxbjmore.cfg，缓存）</summary>
    private async Task<List<object>> GetBjInstrumentsAsync(CancellationToken ct)
    {
        if (_bjCache != null)
        {
            return _bjCache;
        }
        var files = await SendAsync(c => c.GetZhbFilesAsync(ct), ct, timeoutSec: 120);
        var bj = ReportParser.ParseTdxBjMore(
            files.GetValueOrDefault(ReportFiles.TdxBjMore, Array.Empty<byte>()));
        var result = bj.Select(c => (object)BuildInstrumentRow(
            $"{c.Symbol}.BJ", c.Name, c.Symbol, "BJ", "stock", 2)).ToList();
        _bjCache = result;
        return result;
    }

    // ---------- daily ----------

    public async Task<List<object>> GetDailyAsync(string symbolsParam, DateTime? start, DateTime? end,
        CancellationToken ct)
    {
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = await SendParallelAsync(symbols,
            (conn, sym, token) => GetDailyViaAsync(conn, sym, start, end, token), ct);
        return results;
    }

    private async Task<List<object>> GetDailyViaAsync(StConn conn, string symbol,
        DateTime? start, DateTime? end, CancellationToken ct)
    {
        var (code, exchange) = ParseSymbol(symbol);
        var total = start == null ? 800 : CountTradingDays(start.Value, end);
        // 页大小按品种自适应（指数/ETF 62/页防差值累加漂移），超时按页数估算
        var pageSize = StConn.KlineDayPageSize(code);
        var timeoutSec = 20 + (total / pageSize + 1) * 15;
        // 空帧防御（对齐 TdxQuant 失败容错语义）: 限流时日 K 返回合法空响应,
        // 重试一次; 仍空则该标的 0 行（TSP 侧单批失败隔离, 不阻断全市场遍历）。
        var t = await conn.GetKlineDayAllAsync(code, total, ct);
        if (t.List.Count == 0)
        {
            await Task.Delay(1000, ct);
            t = await conn.GetKlineDayAllAsync(code, total, ct);
        }
        return FormatDaily(symbol, t, start, end);
    }

    private List<object> FormatDaily(string symbol, KlineResp resp, DateTime? start, DateTime? end)
    {
        var list = new List<object>();
        foreach (var k in resp.List)
        {
            if (start != null && k.Time.Date < start.Value.Date) continue;
            if (end != null && k.Time.Date > end.Value.Date) continue;
            list.Add(new
            {
                symbol,
                date = k.Time.ToString("yyyy-MM-dd"),
                open = k.Open,
                high = k.High,
                low = k.Low,
                close = k.Close,
                volume = k.Volume,
                amount = k.Amount,
                quote_ts = (long?)null,
            });
        }
        return list;
    }

    private static (string Code, Exchange Exchange) ParseSymbolPair(string symbol) => ParseSymbol(symbol);

    /// <summary>粗估交易日数（自然日的 5/7），确保全量拉取覆盖</summary>
    private static int CountTradingDays(DateTime start, DateTime? end)
    {
        var days = (int)((end ?? DateTime.Today) - start).TotalDays + 10;
        return Math.Clamp((int)(days * 5.0 / 7) + 30, 800, 20000);
    }

    // ---------- realtime / depth5 ----------

    // 盘中实时快照缓存: 修复轮每轮 /api/depth5 的 GetQuoteAsync 响应自带完整
    // OHLC/量额, 顺带写入此缓存; realtime_all 盘中直接从缓存组装全市场快照,
    // 零额外请求(修复轮满载 12 连接时主动拉取会被饿死, 2026-11-25 实测)。
    private sealed class IntradayQuoteEntry
    {
        public Quote Q { get; set; } = null!;
        public DateTime Ts { get; set; }
    }
    private readonly Dictionary<string, IntradayQuoteEntry> _intradayQuotes = new();
    private readonly object _intradayQuotesLock = new();

    private List<object>? _realtimeAllCache;
    private DateTime _realtimeAllCacheTime;
    // 盘中最后一次快照抓取时刻(仅由扫描轮更新——扫描循环只在 9:15-15:05 运行)。
    // 非盘中时段行情定格, 所有 timestamp 统一取该时刻: 避免盘外拉取/查询把时间
    // 标成请求时刻(周末拉取标成周末), K线/分时时间轴与实际错位。
    private DateTime _lastIntradayTs = DateTime.MinValue;

    // 当日收盘快照落盘 (2026-12-10): 盘后首次组装成功时把最终快照落盘
    // cache/realtime_closed.json; 周末/开市前的冷启动路径先读盘复用,
    // 不再每次触发 9-14 秒全量同步拉取 (v6 冷启动路径的周末反复拉取隐患)。
    private static readonly string ClosedSnapshotPath = Path.Combine(
        AppContext.BaseDirectory, "cache", "realtime_closed.json");
    private string? _closedSnapshotWrittenDate;
    private int _closedSnapshotWriting = 0;
    private readonly SemaphoreSlim _realtimeAllGate = new(1, 1);

    /// <summary>realtime_all 组装缓存 TTL：跟随扫描周期（≤周期一半），保证客户端拿到的
    /// 每行 quote_ts 年龄 ≤ 周期 + 组装耗时；非盘中行情定格，放宽到 2s 省重排开销。</summary>
    private static TimeSpan RealtimeAllCacheTtl()
        => IsInSession()
            ? TimeSpan.FromMilliseconds(Math.Clamp(SweepIntervalMs / 2, 150, 500))
            : TimeSpan.FromSeconds(2);

    /// <summary>订阅池条目判新窗口：扫描周期 + 250ms 余量（旧值固定 2s，与 0.5s 周期不匹配）</summary>
    private static TimeSpan RealtimeFreshWindow()
        => TimeSpan.FromMilliseconds(Math.Clamp(SweepIntervalMs + 250, 500, 2000));

    /// <summary>
    /// 全市场实时快照（TSP realtime 数据集无参数调用）。
    /// 盘中直接由 0.5s 扫描缓存组装（每行 quote_ts = 抓取时刻，最差年龄 ≈0.6s）；
    /// 非盘中行情定格，走 2s 组装缓存省重排开销。
    /// </summary>
    public Task<CodeResp> DebugCodePageAsync(Exchange ex, ushort start, CancellationToken ct)
        => SendAsync(c => c.GetCodeAsync(ex, start, ct), ct, timeoutSec: 15);

    /// <summary>
    /// 盘后(15:05+)把当日最终快照落盘, 当日只写一次 (后台执行, 不阻塞响应)。
    /// 供 <see cref="TryUseClosedSnapshot"/> 在周末/开市前复用。
    /// </summary>
    private void TryWriteClosedSnapshot(List<object> rows)
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (IsInSession() || DateTime.Now.Hour < 15)
        {
            return; // 只在收盘后落盘(盘中/盘前不写)
        }
        if (_closedSnapshotWrittenDate == today)
        {
            return; // 当日已写
        }
        if (Interlocked.CompareExchange(ref _closedSnapshotWriting, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ClosedSnapshotPath)!);
                var json = JsonSerializer.Serialize(new { date = today, rows });
                File.WriteAllText(ClosedSnapshotPath, json);
                _closedSnapshotWrittenDate = today;
                _logger.LogInformation("当日收盘快照已落盘: {Date} {N} 行", today, rows.Count);
            }
            catch (Exception e)
            {
                _logger.LogWarning("收盘快照落盘失败(忽略): {Msg}", e.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _closedSnapshotWriting, 0);
            }
        });
    }

    /// <summary>
    /// 周末/开市前的收盘快照落盘复用: 读 cache/realtime_closed.json, 日期可用
    /// (开市前→上一交易日; 周末→最近交易日; 盘后→当日)时直接作为 realtime_all
    /// 结果, 跳过冷启动同步全量拉取(v6 原行为: 每次 9-14 秒且 2s TTL 过期反复触发)。
    /// 注意行必须经 <see cref="JsonElementToRow"/> 转回字典——直接反序列化成
    /// JsonElement 会让 SymOf 等 `is Dictionary` 模式匹配失效(与维表盘载同坑)。
    /// </summary>
    private bool TryUseClosedSnapshot()
    {
        try
        {
            if (!File.Exists(ClosedSnapshotPath))
            {
                return false;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(ClosedSnapshotPath));
            var root = doc.RootElement;
            var date = root.GetProperty("date").GetString();
            if (string.IsNullOrEmpty(date))
            {
                return false;
            }
            var now = DateTime.Now;
            var todayStr = now.ToString("yyyy-MM-dd");
            var tod = now.TimeOfDay;
            bool isTradingDay = now.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
            bool usable = isTradingDay
                ? (tod < new TimeSpan(9, 15, 0) && date.CompareTo(todayStr) < 0)      // 开市前: 上一交易日收盘
                  || (tod >= new TimeSpan(15, 5, 0) && date == todayStr)             // 盘后: 当日收盘
                : date.CompareTo(todayStr) < 0;                                      // 周末: 最近交易日收盘
            if (!usable)
            {
                return false;
            }
            var rowsEl = root.GetProperty("rows");
            if (rowsEl.ValueKind != JsonValueKind.Array || rowsEl.GetArrayLength() < 3000)
            {
                return false;
            }
            var rows = new List<object>(rowsEl.GetArrayLength());
            foreach (var e in rowsEl.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object)
                {
                    rows.Add(JsonElementToRow(e));
                }
            }
            if (rows.Count < 3000)
            {
                return false;
            }
            _realtimeAllCache = rows.OrderBy(r => SymOf(r) ?? "").ToList();
            _realtimeAllCacheTime = DateTime.UtcNow;
            _logger.LogInformation("使用收盘快照落盘复用: {Date} {N} 行, 跳过冷启动拉取", date, rows.Count);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogWarning("收盘快照落盘读取失败(忽略, 走冷启动): {Msg}", e.Message);
            return false;
        }
    }

    public async Task<List<object>> GetRealtimeAllAsync(CancellationToken ct)
    {
        // v6 永不阻塞架构 (2026-11-26): 全市场主动拉取实测 9-14s, 与 2s 轮询
        // 天然冲突——堆叠请求会引发拉取风暴并卡死 (gate 泄漏只是表象)。
        // 新结构: 响应立即返回(订阅池新鲜 + 池外兜底合并, 毫秒级组装),
        // 全市场主动拉取后台化(fire-and-forget, 完成后刷新缓存)。
        // 数据年龄: 盘中 <= 扫描周期+一轮耗时(实测最差 0.64s)；池外靠后台拉取兜底。

        // 1. 后台拉取产物直接命中（TTL 跟随扫描周期，盘中 ≈250ms）
        if (_realtimeAllCache != null &&
            DateTime.UtcNow - _realtimeAllCacheTime < RealtimeAllCacheTtl())
        {
            return _realtimeAllCache;
        }

        // 2. 组装当前可用: 修复轮顺带缓存(订阅池, 3s 刷新)覆盖池外旧数据
        List<KeyValuePair<string, IntradayQuoteEntry>> cached;
        DateTime lastWrite;
        lock (_intradayQuotesLock)
        {
            cached = _intradayQuotes.Select(kv => kv).ToList();
            lastWrite = cached.Count > 0 ? cached.Max(kv => kv.Value.Ts) : DateTime.MinValue;
        }
        var nowLocal = DateTime.Now;
        var isTradingDay = nowLocal.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
        var cacheIsTodaySession = isTradingDay
            && lastWrite.Date == nowLocal.Date
            && (lastWrite.Hour * 60 + lastWrite.Minute) >= 555;

        if (cacheIsTodaySession && cached.Count > 0)
        {
            var merged = new Dictionary<string, object>();
            if (_realtimeAllCache != null)
            {
                foreach (object row in _realtimeAllCache)
                {
                    try { merged[SymOf(row) ?? ""] = row; } catch { }
                }
            }
            foreach (var kv in cached)
            {
                // 只收规范形态(600519.SH)：/api/realtime 允许裸码/带前缀(sh600519)查询，
                // 那些别名也会进 _intradayQuotes，若不过滤就会在全市场快照里出现重复标的
                // (实测 realtime_all 曾混入 'sh600519' 与 '600519' 两条贵州茅台)。
                if (!IsCanonicalSymbol(kv.Key)) continue;
                merged[kv.Key] = FormatRealtimeRow(kv.Key, kv.Value.Q, null,
                    new DateTimeOffset(kv.Value.Ts).ToUnixTimeMilliseconds());
            }
            if (merged.Count >= 3000)
            {
                // 固定按 symbol 排序返回 (2026-11-26 按需求, 下游展示/比对顺序稳定)
                var mergedList = merged.Values
                    .OrderBy(r => SymOf(r) ?? "")
                    .ToList();
                _realtimeAllCache = mergedList;
                _realtimeAllCacheTime = DateTime.UtcNow;
                TryWriteClosedSnapshot(mergedList);
                // 后台拉取触发: 缓存已标 2s TTL, 过期后下一次调用会用后台新数据
                TryStartBackgroundRealtimePull();
                return mergedList;
            }
        }

        // 2.5 周末/开市前: 当日(或上一交易日)收盘快照落盘复用, 跳过 9-14s 冷启动拉取
        if (TryUseClosedSnapshot())
        {
            return _realtimeAllCache!;
        }

        // 3. 冷启动(无订阅池缓存/非交易日) → 同步拉取(gate 保护, 原逻辑)
        bool gateHeld = _realtimeAllGate.Wait(0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!gateHeld)
            {
                await _realtimeAllGate.WaitAsync(ct);
                gateHeld = true;
                if (_realtimeAllCache != null &&
                    DateTime.UtcNow - _realtimeAllCacheTime < RealtimeAllCacheTtl())
                {
                    return _realtimeAllCache;
                }
            }
            var symbols = await GetInstrumentsAsync("stock", ct);
            var codes = symbols.Select(x => RowStr(x, "symbol")).ToList();
            codes.AddRange(IndexSweepCodes());
            var list = new List<object>();
            const int batch = 80;
            const int parallelBatches = 50;
            var failedBatches = 0;
            var failedSymbols = 0;
            var batchGate = new SemaphoreSlim(parallelBatches, parallelBatches);
            var tasks = new List<Task>();
            var budget = TimeSpan.FromSeconds(90);
            var totalBatches = (codes.Count + batch - 1) / batch;
            var doneBatches = 0;
            for (int i = 0; i < codes.Count; i += batch)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.Elapsed > budget) break;
                var chunk = codes.Skip(i).Take(batch).ToArray();
                var batchIndex = i / batch;
                await batchGate.WaitAsync(ct);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var rows = await GetRealtimeAsync(chunk, ct);
                        lock (list) { list.AddRange(rows); }
                    }
                    catch (Exception e)
                    {
                        Interlocked.Increment(ref failedBatches);
                        Interlocked.Add(ref failedSymbols, chunk.Length);
                        _logger.LogWarning("realtime_all 批次 {I} 失败跳过({Count} 只): {Msg}",
                            batchIndex, chunk.Length, e.Message);
                    }
                    finally
                    {
                        var doneNow = Interlocked.Increment(ref doneBatches);
                        if (doneNow % 10 == 0 || doneNow == totalBatches)
                        {
                            _logger.LogInformation("realtime_all 进度: {Done}/{Total} 批, 耗时 {Ms}ms",
                                doneNow, totalBatches, sw.ElapsedMilliseconds);
                        }
                        batchGate.Release();
                    }
                }, CancellationToken.None));
            }
            await Task.WhenAll(tasks);
            _logger.LogInformation(
                "realtime_all 冷启动全市场快照: {Rows} 行/{Total} 只, 失败 {FailedBatches} 批, 耗时 {Elapsed}s",
                list.Count, codes.Count, failedBatches, sw.Elapsed.TotalSeconds.ToString("F1"));
            if (list.Count < codes.Count / 2)
            {
                throw new TimeoutException(
                    $"realtime_all 冷启动仅完成 {list.Count}/{codes.Count} 只, 请稍后重试");
            }
            // 固定按 symbol 排序返回
            _realtimeAllCacheTime = DateTime.UtcNow;
            var sorted = list.OrderBy(r => SymOf(r) ?? "").ToList();
            TryWriteClosedSnapshot(sorted); // 冷启动产物也落盘(合并路径只在有订阅池缓存时走)
            return sorted;
        }
        finally
        {
            if (gateHeld)
            {
                _realtimeAllGate.Release();
            }
        }
    }

    private int _bgRealtimePullRunning = 0;

    /// <summary>
    /// 指数扫描池 (2026-12-08): realtime_all 的行全部来自本服务快照缓存, 而缓存
    /// 只被股票池扫描填充 —— 指数行只有在被显式请求后才进缓存, TSP 全市场轮询
    /// 永远拿不到指数, 指数卡片退到日K兜底(深证成指官方 3 位小数, 日K/快照两
    /// 链路恒差 0.03, 卡片 10768.207 与通达信行情页 10768.18 不一致)。
    /// 把指数并入扫描轮/后台修复轮/冷启动的标的池: 指数维表内存缓存就绪时
    /// (启动时由磁盘缓存填充)返回交易所官方指数代码; 未就绪返回空(不触发网络拉取)。
    /// (2026-12-10) 只保留交易所官方指数(SH 000xxx / SZ 399xxx / BJ 899xxx):
    /// 指数维表含 1119 个通达信板块指数(880/881/882)与 999999.SH(上证指数
    /// 通达信别名), 它们混进 realtime_all 后污染 TSP 个股行情统计(看板个股
    /// 总数 5586→6692), TSP 侧仅按前缀过滤 000.SH/399.SZ 拦不住 880 开头。
    /// </summary>
    private List<string> IndexSweepCodes()
    {
        var idx = _instrumentsIndexCache;
        if (idx == null || idx.Count == 0)
        {
            return new List<string>();
        }
        var codes = new List<string>(554);
        foreach (var row in idx)
        {
            var sym = RowStr(row, "symbol");
            if (string.IsNullOrWhiteSpace(sym))
            {
                continue;
            }
            var dot = sym.IndexOf('.');
            if (dot <= 0)
            {
                continue;
            }
            var code = sym[..dot];
            var ex = sym[(dot + 1)..];
            var isOfficialIndex =
                (ex == "SH" && code.StartsWith("000")) ||
                (ex == "SZ" && code.StartsWith("399")) ||
                (ex == "BJ" && code.StartsWith("899"));
            if (isOfficialIndex)
            {
                codes.Add(sym);
            }
        }
        return codes;
    }

    /// <summary>后台全市场拉取 (fire-and-forget): 完成后刷新 _realtimeAllCache,
    /// 使下一次调用的合并数据获得新鲜池外标的。失败静默 (下次再触发)。</summary>
    private void TryStartBackgroundRealtimePull()
    {
        // 时段守卫 (2026-11-26 按需求): 仅 9:00-16:00 执行后台拉取,
        // 其他时间行情不变(收盘价定格)无需持续拉取。
        var now = DateTime.Now;
        var m = now.Hour * 60 + now.Minute;
        if (m < 540 || m > 960)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _bgRealtimePullRunning, 1, 0) != 0)
        {
            return; // 已有后台拉取在跑
        }
        // 扫描循环已覆盖全市场(条目齐全且最老一条不超过 3 个周期)时不必再拉：
        // 否则 realtime_all 每次缓存过期都会触发一轮 5585 只的全市场拉取，等于
        // 在扫描之外再叠一份 70-140 req/s 的重复流量，白占连接还可能挤掉扫描 slot。
        var (sweepOldest, _, sweepEntries, _) = SweepCacheAge();
        if (sweepEntries >= 3000 && sweepOldest >= 0 && sweepOldest <= SweepIntervalMs * 3)
        {
            Interlocked.Exchange(ref _bgRealtimePullRunning, 0);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var symbols = await GetInstrumentsAsync("stock", CancellationToken.None);
                var codes = symbols.Select(x => RowStr(x, "symbol")).ToList();
                codes.AddRange(IndexSweepCodes());
                var list = new List<object>();
                const int batch = 80;
                var batchGate = new SemaphoreSlim(50, 50);
                var tasks = new List<Task>();
                for (int i = 0; i < codes.Count; i += batch)
                {
                    var chunk = codes.Skip(i).Take(batch).ToArray();
                    await batchGate.WaitAsync(CancellationToken.None);
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var rows = await GetRealtimeAsync(chunk, CancellationToken.None);
                            lock (list) { list.AddRange(rows); }
                        }
                        catch { }
                        finally { batchGate.Release(); }
                    }, CancellationToken.None));
                }
                await Task.WhenAll(tasks);
                if (list.Count >= codes.Count / 2)
                {
                    _realtimeAllCache = list.OrderBy(r => SymOf(r) ?? "").ToList();
                    _realtimeAllCacheTime = DateTime.UtcNow;
                    _logger.LogInformation(
                        "realtime_all 后台拉取完成: {Rows} 行, 耗时见前后日志", list.Count);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning("realtime_all 后台拉取失败: {Msg}", e.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _bgRealtimePullRunning, 0);
            }
        });
    }

    public async Task<List<object>> GetRealtimeAsync(string[] symbols, CancellationToken ct)
    {
        var ts = TimestampForQuote();
        // v2 快照缓存优先 (2026-11-30): depth5 修复轮与 realtime_all 后台拉取顺带
        // 缓存全市场行情(3s 内新鲜), 命中直接组装——零连接请求, 避开与 intraday
        // 分钟批量拉取抢 slot 的排队(卡 111-186s 的根因)。未命中/过期走实时专用池兜底。
        var list = new List<object>();
        var pending = new List<string>();
        lock (_intradayQuotesLock)
        {
            // v5 心跳节奏 2 分钟 (2026-12-01): 非盘中行情定格, 缓存直供 2 分钟 →
            // 过期兜底(心跳)写回缓存 → 再 2 分钟直供——兜底节奏放缓到 2 分钟/次,
            // 连接活性由保活心跳(2 分钟)维持, 避免每 2s 一波兜底过于频繁。
            // 盘中仍 2s(行情在变)。
            var fresh = IsInSession()
                ? DateTime.Now - RealtimeFreshWindow()
                : DateTime.Now.AddMinutes(-2);
            foreach (var s in symbols)
            {
                if (_intradayQuotes.TryGetValue(s, out var e) && e.Ts >= fresh && e.Q != null)
                {
                    list.Add(FormatRealtimeRow(s, e.Q, null, ts));
                }
                else
                {
                    pending.Add(s);
                }
            }
        }
        if (pending.Count == 0)
        {
            return list;
        }
        // 兜底走实时专用池(与主池物理隔离, 不被分钟批量拉取抢占)。
        // 传完整 symbol(000001.SH)而非裸代码: Quote 帧内 Parse 对裸 6 位按前缀规则
        // 推断市场(00→SZ), 00 开头的沪市指数(上证/科创综指)会错位成深市代码。
        var quotes = await SendAsync(c => c.GetQuoteAsync(pending.ToArray()), ct, useRtPool: true);
        // 行情时间戳（毫秒，北京墙钟）：TSP 契约字段 quote_ts 的来源，
        // 用于自选列表"更新时间"显示与新鲜度判定。通达信报价帧的 ServerTime
        // 为未解析保留字段（格式不可靠），用拉取时刻代替。
        // 名称由 FormatRealtimeRow 统一从 _nameIndex 解析(与缓存路径同一口径)，
        // 不再每次兜底都重建一份 5500 条字典。
        for (int i = 0; i < quotes.Count && i < pending.Count; i++)
        {
            list.Add(FormatRealtimeRow(pending[i], quotes[i], null, ts));
            // 兜底结果写回快照缓存: 非交易时段缓存超期后由兜底重建,
            // 重新获得 2h 直供窗口(深夜/早盘不再逐波拨号)。
            if (quotes[i] != null)
            {
                lock (_intradayQuotesLock)
                {
                    _intradayQuotes[pending[i]] = new IntradayQuoteEntry
                    {
                        Q = quotes[i],
                        Ts = DateTime.Now,
                    };
                }
            }
        }
        return list;
    }

    // 流通股本字典 (2026-11-26): F10 财务接口渐进补全, 供实时换手率计算。
    // 后台线程启动后延迟 5 分钟一次性拉全市场 F10 (~5584 x 0.15s ≈ 14 分钟),
    // 此后 FormatRealtimeRow 命中字典计算 turnover_rate, 未命中仍为 null。
    private readonly Dictionary<string, double> _floatShares = new();
    private readonly object _floatSharesLock = new();
    private int _floatSharesBootstrapped = 0;
    private DateTime _floatSharesLastRefresh = DateTime.MinValue;

    private int _idxNamesBootstrapped;

    /// <summary>
    /// 后台预热指数/ETF 维表: BuildNameIndex 只有拿到对应维表才能解析出
    /// 000001.SH(上证指数)/399001.SZ(深证成指)/510300.SH(沪深300ETF) 的名称。
    /// 只读磁盘缓存, 绝不在后台发起网络拉取 —— 后台拉取(ct=None)曾发生无界
    /// 静默挂起并占死 instruments gate(2026-12-08 实测, TSP 指数同步因此拿不到
    /// 数据); 磁盘缓存由 HTTP 驱动的首次请求(index/etf 接口)拉取落盘。
    /// 完成后使名称索引失效, 下次 LookupName 重建时即包含指数/ETF 名称。
    /// </summary>
    private void EnsureIndexEtfNamesAsync()
    {
        if (Interlocked.CompareExchange(ref _idxNamesBootstrapped, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                // 等股票维表就绪(内存缓存由启动预热/磁盘缓存填充)
                for (var i = 0; i < 120 && _instrumentsStockCache == null; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
                var idx = TryReadInstrumentsDiskCache("index");
                if (idx is { Count: > 0 })
                {
                    _instrumentsIndexCache = idx;
                    _instrumentsIndexCacheTime = DateTime.UtcNow;
                }
                var etf = TryReadInstrumentsDiskCache("etf");
                if (etf is { Count: > 0 })
                {
                    _instrumentsEtfCache = etf;
                    _instrumentsEtfCacheTime = DateTime.UtcNow;
                }
                InvalidateNameIndex();
                _logger.LogInformation("指数/ETF 名称索引预热完成: index={I}, etf={E}",
                    _instrumentsIndexCache?.Count ?? 0, _instrumentsEtfCache?.Count ?? 0);
            }
            catch (Exception e)
            {
                _logger.LogWarning("指数/ETF 名称索引预热失败(忽略): {Msg}", e.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _idxNamesBootstrapped, 0);
            }
        });
    }

    /// <summary>后台 F10 流通股本补全: 每 24 小时刷新一次 (股本随送转变动低频)。</summary>
    private void EnsureFloatSharesAsync()
    {        if (Interlocked.CompareExchange(ref _floatSharesBootstrapped, 1, 0) != 0)
        {
            return; // 已有补全在跑
        }
        if (DateTime.UtcNow - _floatSharesLastRefresh < TimeSpan.FromHours(24))
        {
            Interlocked.Exchange(ref _floatSharesBootstrapped, 0);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5)); // 避开启动预热窗口
                var symbols = await GetInstrumentsAsync("stock", CancellationToken.None);
                var codes = symbols.Select(x => RowStr(x, "symbol")).ToList();
                var done = 0;
                var fetched = 0;
                foreach (var sym in codes)
                {
                    try
                    {
                        var (code, _) = ParseSymbol(sym);
                        var fi = await SendAsync(c => c.GetFinanceInfoAsync(code, CancellationToken.None),
                            CancellationToken.None, timeoutSec: 15);
                        if (fi.LiuTongGuBen > 0)
                        {
                            lock (_floatSharesLock)
                            {
                                _floatShares[sym] = fi.LiuTongGuBen;
                            }
                            fetched++;
                        }
                        done++;
                        if (done % 500 == 0)
                        {
                            _logger.LogInformation(
                                "F10 流通股本补全: {Done}/{Total} (命中 {Fetched})",
                                done, codes.Count, fetched);
                        }
                    }
                    catch
                    {
                        done++;
                    }
                }
                _floatSharesLastRefresh = DateTime.UtcNow;
                _logger.LogInformation(
                    "F10 流通股本补全完成: {Fetched}/{Total} 只, 24h 后刷新",
                    fetched, codes.Count);
            }
            catch (Exception e)
            {
                _logger.LogWarning("F10 流通股本补全失败: {Msg}", e.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _floatSharesBootstrapped, 0);
            }
        });
    }

    private double? GetFloatShares(string symbol)
    {
        lock (_floatSharesLock)
        {
            return _floatShares.TryGetValue(symbol, out var v) && v > 0 ? v : null;
        }
    }

    // 名称索引 (2026-12-03): realtime / realtime_all 原先只在"上游现拉"那条分支查维表，
    // 命中盘中缓存的路径一律 `FormatRealtimeRow(..., null, ...)` → 第一次请求有 name，
    // 之后全部变 null（用户实测现象）。名称源自 instruments（启动预热 + 24h 缓存，
    // 本身不再打上游），这里做一层符号→名称的惰性索引，缓存路径也能给出 name。
    private Dictionary<string, string>? _nameIndex;
    /// <summary>6 位代码 → 名称。网页调试常传裸码/带前缀(sh600519)，与维表键(600519.SH)不同形态。</summary>
    private Dictionary<string, string>? _nameIndexByCode;
    private DateTime _nameIndexTime = DateTime.MinValue;
    private readonly object _nameIndexLock = new();

    /// <summary>使名称索引立即失效(时间戳一并清零): 指数/ETF 维表装载后,
    /// 已重建的名称索引靠 6 分钟 staleness 判定不会自动重build, 必须强制。</summary>
    private void InvalidateNameIndex()
    {
        lock (_nameIndexLock)
        {
            _nameIndex = null;
            _nameIndexTime = DateTime.MinValue;
        }
    }

    private Dictionary<string, string>? BuildNameIndex()
    {
        // 名称索引覆盖股票 + 指数 + ETF 三个维表: 指数/ETF 规范代码(000001.SH/399001.SZ/
        // 510300.SH)只在各自维表里, 只用股票维表会导致指数/ETF 查不到名称。
        // 规范键(symbol)跨类型不冲突(同交易所同代码即同一标的, 号段过滤互斥)。
        var srcs = new[] { _instrumentsStockCache, _instrumentsIndexCache, _instrumentsEtfCache }
            .Where(x => x != null).Cast<List<object>>().ToList();
        if (srcs.Count == 0) return null;
        var idx = new Dictionary<string, string>(srcs.Sum(x => x.Count), StringComparer.Ordinal);
        var byCode = new Dictionary<string, string>(srcs.Sum(x => x.Count), StringComparer.Ordinal);
        foreach (var src in srcs)
        {
            foreach (var x in src)
            {
                var sym = SymOf(x);
                var nm = NameOf(x);
                if (!string.IsNullOrEmpty(sym) && !string.IsNullOrEmpty(nm))
                {
                    idx[sym] = nm;
                    var digits = new string(sym.Where(char.IsDigit).ToArray());
                    if (digits.Length >= 6)
                    {
                        byCode.TryAdd(digits[^6..], nm);
                    }
                }
            }
        }
        _nameIndex = idx;
        _nameIndexByCode = byCode;
        _nameIndexTime = DateTime.UtcNow;
        return idx;
    }

    /// <summary>取标的名称（缓存路径同样要能给出 name）；维表未就绪返回 null。</summary>
    private string? LookupName(string symbol)
    {
        if (string.IsNullOrEmpty(symbol)) return null;
        var stale = DateTime.UtcNow - _nameIndexTime > TimeSpan.FromMinutes(6);
        var idx = _nameIndex;
        if (idx == null || stale)
        {
            lock (_nameIndexLock)
            {
                if (_nameIndex == null || DateTime.UtcNow - _nameIndexTime > TimeSpan.FromMinutes(6))
                {
                    idx = BuildNameIndex();
                }
                else
                {
                    idx = _nameIndex;
                }
            }
        }
        if (idx == null) return null;
        if (idx.TryGetValue(symbol, out var nm)) return nm;
        // 规范后缀形态(600519.SH)禁止裸码兜底: 裸码字典跨市场无序,
        // 000001.SH(上证指数)会错配到 000001.SZ(平安银行) — 宁可 null 不给错名。
        if (IsCanonicalSymbol(symbol)) return null;
        // 裸码 / 带前缀形态：退化成 6 位代码查找
        var d = new string(symbol.Where(char.IsDigit).ToArray());
        var byCode = _nameIndexByCode;
        return d.Length >= 6 && byCode != null && byCode.TryGetValue(d[^6..], out var nm2) ? nm2 : null;
    }

    /// <summary>是否规范标的形态（600519.SH / 000001.SZ / 920992.BJ），用于过滤别名。</summary>
    private static bool IsCanonicalSymbol(string? s)
    {
        if (s is null || s.Length != 9 || s[6] != '.') return false;
        for (var i = 0; i < 6; i++)
        {
            if (!char.IsDigit(s[i])) return false;
        }
        return (s[7] is 'S' && s[8] is 'H') || (s[7] is 'S' && s[8] is 'Z')
            || (s[7] is 'B' && s[8] is 'J');
    }

    // realtime 契约行构造（realtime/realtime_all/盘中缓存路径共用）
    private object FormatRealtimeRow(string symbol, Quote q, string? nm, long ts)
    {
        var k = q.Kline;
        nm ??= LookupName(symbol);
        var changePct = k.Last != 0 ? (k.Close - k.Last) / k.Last : 0;
        var amplitude = k.Last != 0 ? (k.High - k.Low) / k.Last : 0;
        // 换手率 (2026-11-26): 成交股数/流通股本, 小数制 (TSP 契约, fuyao 同口径)。
        // volume 单位手 -> 股 = volume x 100; 股本未补全的标的仍为 null (不伪造)。
        var fs = GetFloatShares(symbol);
        var turnoverRate = fs > 0 ? Math.Round(k.Volume * 100.0 / fs.Value, 4) : (double?)null;
        return new
        {
            symbol,
            name = nm,
            last_price = k.Close,
            prev_close = k.Last,
            open = k.Open,
            high = k.High,
            low = k.Low,
            volume = k.Volume,
            amount = k.Amount,
            change_pct = Math.Round(changePct, 4),
            change_amount = Math.Round(k.Close - k.Last, 4),
            amplitude = Math.Round(amplitude, 4),
            turnover_rate = turnoverRate,
            session = (string?)null,
            timestamp = ts,
        };
    }

    /// <summary>
    /// 分时报价对齐获取: 服务器会跳过无报价标的（新股上市前/长期停牌/退市整理）,
    /// 响应数可能少于请求数且顺序对不上 — 数量不等时二分拆分递归,
    /// 定位并剔除被跳过的标的, 返回 (报价序列, 对齐的标的序列)。
    /// </summary>
    private async Task<(List<Quote> Quotes, List<string> Matched)> SendQuoteAlignedAsync(
        string[] codes, CancellationToken ct, int depth = 0)
    {
        if (codes.Length == 0)
        {
            return (new List<Quote>(), new List<string>());
        }
        var resp = await SendAsync(c => c.GetQuoteFlexAsync(codes), ct, useRtPool: true);
        if (resp.Count == codes.Length)
        {
            return (resp, codes.ToList());
        }
        // 单只无报价 → 显式跳过; 层级过深也放弃(防御)
        if (codes.Length == 1 || depth > 7)
        {
            _logger.LogWarning("报价对齐: {Codes} 无服务器报价, 跳过", string.Join(",", codes));
            return (new List<Quote>(), new List<string>());
        }
        var mid = codes.Length / 2;
        var left = await SendQuoteAlignedAsync(codes[..mid], ct, depth + 1);
        var right = await SendQuoteAlignedAsync(codes[mid..], ct, depth + 1);
        left.Quotes.AddRange(right.Quotes);
        left.Matched.AddRange(right.Matched);
        return (left.Quotes, left.Matched);
    }

    public async Task<List<object>> GetDepth5Async(string[] symbols, CancellationToken ct)
    {
        // 完整 symbol 直传(裸 6 位对 00 开头的沪市指数会错位市场, 同 GetRealtimeAsync)
        // 服务器跳过无报价标的时二分递归对齐(GetQuoteFlexAsync)
        var (quotes, matched) = await SendQuoteAlignedAsync(symbols, ct);
        var quoteByCode = new Dictionary<string, Quote>();
        for (int i = 0; i < matched.Count && i < quotes.Count; i++)
        {
            quoteByCode[matched[i]] = quotes[i];
        }
        // TSP depth5 契约: 数量单位手, 1 档→5 档排列, timestamp 毫秒 Unix 时间戳
        // (YAML 源层 _normalize_depth_levels 消费 asks/bids 数组对, timestamp 备用)
        var depthTs = TimestampForQuote();
        var list = new List<object>();
        foreach (var kv in quoteByCode)
        {
            var sym = kv.Key;
            var q = kv.Value;
            // 顺带写入盘中实时快照缓存（realtime_all 盘中复用, 见其缓存路径）
            lock (_intradayQuotesLock)
            {
                _intradayQuotes[sym] = new IntradayQuoteEntry
                {
                    Q = q,
                    Ts = DateTime.Now,
                };
            }
            var askPairs = q.SellLevel.Levels
                .Where(v => v.Price > 0)
                .Select(v => new[] { v.Price, (long)v.Number }).ToArray();
            var bidPairs = q.BuyLevel.Levels
                .Where(v => v.Price > 0)
                .Select(v => new[] { v.Price, (long)v.Number }).ToArray();
            list.Add(new
            {
                symbol = sym,
                // YAML 源契约: asks/bids 数组对 (TSP _normalize_depth_levels 消费)
                asks = askPairs,
                bids = bidPairs,
                // 插件契约形状: 分列结构 (对齐 TdxQuant get_depth_batch 输出)
                ask_prices = askPairs.Select(v => v[0]).ToArray(),
                ask_volumes = askPairs.Select(v => v[1]).ToArray(),
                bid_prices = bidPairs.Select(v => v[0]).ToArray(),
                bid_volumes = bidPairs.Select(v => v[1]).ToArray(),
                timestamp = depthTs,
            });
        }
        return list;
    }

    // ---------- minute ----------

    /// <param name="count">
    /// 每只股票只返回末尾 N 根(按时间升序的尾部), null/&lt;=0 表示全部。
    /// 供 TSP 的 get_intraday_latest 增量轮使用: 当日窗口仍按全天取数并写缓存,
    /// 只是响应裁剪到末尾 N 根, 传输/落盘量降两个数量级(240 行 → 3 行)。
    /// </param>
    public async Task<List<object>> GetMinuteAsync(string symbolsParam, DateTime? date,
        DateTime? startTime, DateTime? endTime, CancellationToken ct, int? count = null)
    {
        var list = new List<object>();
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (symbols.Length == 0)
        {
            return list;
        }
        // 逐只串行是 TSP full_minute 单请求 10-30s 的根因 (batch 40 = 40 次上游往返)。
        // 行情服务器无限速 (2026-12-03 压测 880 req/s 零失败), 改有界并行:
        // 单批 40 只约 0.3-0.9s, 受 MinuteFanout(TDX_MINUTE_FANOUT, 默认 16) 约束。
        var results = new (List<object> Rows, bool FromCache)[symbols.Length];
        var gate = new SemaphoreSlim(Math.Min(symbols.Length, MinuteFanout));
        // 增量轮(count>0, 只要尾 N 根)不参与"聚合器前段回填": 全市场 5400 只
        // 走增量轮时若逐只补前段, 会瞬间打出 5400 次分笔请求。
        var wantFullDay = count is null or <= 0;
        await Task.WhenAll(symbols.Select(async (symbol, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                results[i] = await GetMinuteOneAsync(symbol, date, startTime, endTime, ct, wantFullDay);
            }
            finally
            {
                gate.Release();
            }
        }));
        var allFromCache = true;
        // count: 每只取末尾 N 根(非全局截断), 增量轮 240 行 → count 行
        var tail = count is > 0 ? count.Value : 0;
        foreach (var r in results)
        {
            if (r.Rows is { Count: > 0 })
            {
                if (tail > 0 && r.Rows.Count > tail)
                {
                    list.AddRange(r.Rows.Skip(r.Rows.Count - tail));
                }
                else
                {
                    list.AddRange(r.Rows);
                }
            }
            allFromCache &= r.FromCache;
        }

        // 修复轮顺带写盘中实时缓存(2026-11-27 修正): 整次调用只发 **1 次**批量 quote。
        // 原实现误放在逐股循环内(每股 1 次 GetQuoteAsync ~0.4s, 10 只 = 10 次 ≈4s),
        // 是 /api/minute 高耗时的第二根因。全部命中分钟缓存且快照 10s 内已刷新时
        // 完全跳过——修复轮热路径零额外请求(realtime_all 也可由 depth5 轮/后台
        // 拉取喂饱, 此处只是顺带补位)。
        var nowCn = DateTime.Now;
        if (symbols.Length > 0 && symbols.Length <= 100 &&
            nowCn.Hour * 60 + nowCn.Minute is >= 555 and <= 905 &&
            nowCn.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
        {
            if (!allFromCache || QuotesStale(symbols, staleSecs: 10))
            {
                try
                {
                    var quoteCodes = symbols.Distinct().ToArray();
                    // 弹性模式：服务器会跳过无报价标的（停牌/新股/退市整理），strict 下
                    // 一只无报价就整批抛"预期100个，实际80个"，这 100 只实时缓存全写不进
                    // （2026-12-03 盘中每 2s 刷一条）。数量对不上时直接跳过——扫描循环
                    // 0.5s 就覆盖全市场，这里只是顺带补位，不值得为对齐做十几次请求。
                    var quotes = await SendAsync(c => c.GetQuoteFlexAsync(quoteCodes), ct, timeoutSec: 20);
                    if (quotes.Count == quoteCodes.Length)
                    {
                        var nowTs = DateTime.Now;
                        for (int qi = 0; qi < quotes.Count; qi++)
                        {
                            if (quotes[qi] == null) continue;
                            lock (_intradayQuotesLock)
                            {
                                _intradayQuotes[quoteCodes[qi].Trim()] = new IntradayQuoteEntry
                                {
                                    Q = quotes[qi],
                                    Ts = nowTs,
                                };
                            }
                        }
                    }
                    else
                    {
                        _logger.LogDebug("修复轮快照跳过: 请求 {Want} 只, 服务器返回 {Got} 只(含无报价标的)",
                            quoteCodes.Length, quotes.Count);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogDebug("修复轮顺带实时缓存写入失败(忽略): {Msg}", e.Message);
                }
            }
        }
        return list;
    }

    /// <summary>指定股票的盘中 quote 快照是否缺失或已超过 staleSecs 秒未刷新</summary>
    private bool QuotesStale(string[] symbols, int staleSecs)
    {
        var cutoff = DateTime.Now.AddSeconds(-staleSecs);
        lock (_intradayQuotesLock)
        {
            foreach (var s in symbols)
            {
                if (!_intradayQuotes.TryGetValue(s.Trim(), out var e) || e.Ts < cutoff)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // ---------- 常驻全市场快照扫描 ----------
    private DateTime? _postCloseBackfillDay;
    private int _sweepStarted;

    /// <summary>
    /// 常驻扫描循环: 盘中(9:15-15:05)每 SweepIntervalMs(默认 500ms)起一轮全市场
    /// 批量 quote(80 股/批 × 70 批 × 并发 SweepParallelism=34 ≈ 116ms/轮 实测),
    /// 快照喂分钟聚合器 + _intradayQuotes(realtime_all 组装源, 顺带取代修复轮
    /// 逐调用 piggyback——QuotesStale 守卫下 piggyback 自动跳过)。
    /// 收盘后 16:05 触发一次性当日全市场分时图回填(幂等)。
    /// </summary>
    private void StartIntradaySweepLoop()
    {
        if (Interlocked.Exchange(ref _sweepStarted, 1) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            _logger.LogInformation("全市场快照扫描循环启动: 间隔 {Ms}ms, 并发 {P}, 批 {B}, 强制 {Force}, 池 {Pool}",
                SweepIntervalMs, SweepParallelism, SweepBatch, SweepForce, SweepUseRtPool ? "rt" : "main");
            // 走 rt 池时等预热落地再起首轮：否则首轮 70 批并发拨号会把这一轮拖到 20s+
            // （_sweepMaxMs 里那个 22079 就是它），期间 realtime 全线裸拉。
            if (SweepUseRtPool && !_rtWarm.IsCompleted)
            {
                await Task.WhenAny(_rtWarm, Task.Delay(15_000));
            }
            while (true)
            {
                try
                {
                    var now = DateTime.Now;
                    var m = now.Hour * 60 + now.Minute;
                    var weekday = now.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
                    if (!SweepForce && (!weekday || m < 555 || m > 905))
                    {
                        // 收盘后 16:05-18:30 触发一次性当日分时图回填
                        if (weekday && m is >= 966 and <= 1110 && _postCloseBackfillDay != now.Date)
                        {
                            var ok = await PostCloseBackfillAsync(CancellationToken.None);
                            if (ok)
                            {
                                _postCloseBackfillDay = now.Date;
                            }
                            else
                            {
                                _postCloseBackfillDay = null; // 下个 30s tick 重试
                            }
                        }
                        // 收盘时段实时池保活(每 2 个 tick ≈60s): 通达信服务器踢空闲会话,
                        // 长时间闲置后实时池全死, 晚间第一波 realtime 兜底要经历
                        // "撞死连接→毒化→重拨"的慢循环(实测 54-117s) — 主动心跳防死。
                        // 窗口限定 16:00 ~ 次日 08:30(跨午夜): 盘中有扫描循环+兜底流量
                        // 天然维持; 15:05-16:00 与 08:30-09:15 的短闲置(<1h)不会触发
                        // 服务器踢会话, 无需保活(用户指定窗口)。
                        var km = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
                        var keepAliveWindow = km >= 960 || km < 555;
                        if (keepAliveWindow && (int)(DateTime.UtcNow - _lastRtKeepAlive).TotalSeconds >= 120)
                        {
                            _lastRtKeepAlive = DateTime.UtcNow;
                            _ = Task.Run(async () =>
                            {
                                // 死连接清理后【立即重拨】: 只清理不重建会让早晨第一波
                                // 全量重拨(40 连接并发拨号+失败重试, 实测 10s+ 预热)。
                                for (int i = 0; i < _rtPool.Length; i++)
                                {
                                    var conn = _rtPool[i];
                                    if (conn != null && conn.IsAlive())
                                    {
                                        try { await conn.GetQuoteAsync(new[] { "600519" }); } catch { }
                                        continue;
                                    }
                                    if (conn != null)
                                    {
                                        try { conn.Dispose(); } catch { }
                                    }
                                    try
                                    {
                                        await DialPoolConnAsync(_rtPool, _rtGates, _rtInitGates,
                                            i, RtPerHost, RtHostOffset, trackConn0: false,
                                            CancellationToken.None);
                                    }
                                    catch { /* 单 slot 拨号失败不影响其他 slot */
                                    }
                                }
                            });
                        }
                        await Task.Delay(30_000);
                        continue;
                    }
                    var t0 = DateTime.Now;
                    var symbols = await GetInstrumentsAsync("stock", CancellationToken.None);
                    var codes = symbols.Select(x => RowStr(x, "symbol")).ToList();
                    codes.AddRange(IndexSweepCodes());
                    var chunks = new List<string[]>();
                    for (int i = 0; i < codes.Count; i += SweepBatch)
                    {
                        chunks.Add(codes.Skip(i).Take(SweepBatch).ToArray());
                    }
                    var gate = new SemaphoreSlim(SweepParallelism, SweepParallelism);
                    var written = 0;
                    var tasks = chunks.Select(chunk => Task.Run(async () =>
                    {
                        await gate.WaitAsync(CancellationToken.None);
                        try
                        {
                            // 完整 symbol 直传(裸 6 位对 00 开头沪市指数错位市场)
                            // timeout 收紧到 3s: 单批卡死不该拖垮整轮(原来 10s×重试 ≈ 19s 一轮)
                            var quotes = await SendAsync(
                                c => c.GetQuoteAsync(chunk), CancellationToken.None,
                                timeoutSec: 3, retries: 1, useRtPool: SweepUseRtPool);
                            var ts = DateTime.Now;
                            // 关键: 批内先在本地累积, 最后各拿一次锁。原实现逐只
                            // lock(_aggLock) + lock(_intradayQuotesLock), 45 批并发下每轮
                            // 3600×2 次锁争用，单轮 400-900ms 全耗在排队上（同批 80 只的
                            // 裸请求实测只有 25ms）。
                            var aggItems = new List<(string, double, double, double)>(quotes.Count);
                            var quoteItems = new List<(string, Quote)>(quotes.Count);
                            for (int i = 0; i < quotes.Count && i < chunk.Length; i++)
                            {
                                var q = quotes[i];
                                if (q?.Kline == null) continue;
                                var aggKey = AggKey(chunk[i]);
                                if (aggKey == null) continue;
                                aggItems.Add((aggKey,
                                    q.Kline.Close, q.Kline.Volume, q.Kline.Amount));
                                quoteItems.Add((chunk[i].Trim(), q));
                            }
                            if (aggItems.Count > 0)
                            {
                                FeedAggBatch(aggItems, ts);
                                _lastIntradayTs = ts; // 盘中最后快照时刻(供盘外 timestamp 复用)
                                lock (_intradayQuotesLock)
                                {
                                    foreach (var (sym, q) in quoteItems)
                                    {
                                        _intradayQuotes[sym] = new IntradayQuoteEntry { Q = q, Ts = ts };
                                    }
                                }
                            }
                            Interlocked.Add(ref written, quoteItems.Count);
                        }
                        catch { /* 单批失败不影响整轮 */ }
                        finally { gate.Release(); }
                    })).ToList();
                    // 整轮护栏：正常一轮 0.15-0.6s，给到 6 个周期。某一批挂住时不再无限
                    // 等待（2026-12-03 实测 rounds 永久停在 0，只能靠重启恢复），
                    // 迟到批自行结束并写缓存，轮次照常推进。
                    var roundAll = Task.WhenAll(tasks);
                    var capMs = Math.Max(3000, SweepIntervalMs * 6);
                    var finished = await Task.WhenAny(roundAll, Task.Delay(capMs));
                    if (finished != roundAll)
                    {
                        _logger.LogWarning("快照扫描单轮 {Cap}ms 未收齐，放弃等待进入下一轮（已收到的批次已写入缓存）", capMs);
                    }
                    var elapsed = (int)(DateTime.Now - t0).TotalMilliseconds;
                    Interlocked.Increment(ref _sweepRounds);
                    Interlocked.Exchange(ref _sweepLastMs, elapsed);
                    Interlocked.Exchange(ref _sweepLastCount, written);
                    _sweepLastRoundAt = DateTime.Now;
                    if (elapsed > Interlocked.Read(ref _sweepMaxMs))
                        Interlocked.Exchange(ref _sweepMaxMs, elapsed);
                    if (elapsed > SweepIntervalMs)
                    {
                        var ov = Interlocked.Increment(ref _sweepOverruns);
                        // 周期跑不完(上游变慢/连接抖动)时节流告警: 时效必然退化
                        if (ov % 20 == 1)
                            _logger.LogWarning("快照扫描超周期: 本轮 {Ms}ms > 周期 {P}ms（累计 {N} 次），时效已退化",
                                elapsed, SweepIntervalMs, ov);
                    }
                    var rest = SweepIntervalMs - elapsed;
                    if (rest > 0)
                    {
                        await Task.Delay(rest);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogWarning("快照扫描轮失败: {Msg}", e.Message);
                    await Task.Delay(5000);
                }
            }
        });
    }

    /// <summary>
    /// 收盘后一次性回填: 全市场当日分时图(1 请求/股, 当日不受 HistTickGate 限制,
    /// 并发 100 ≈ 20s), 写 _minuteCache(DataDate=今日 → 收盘后 24h TTL)。
    /// 返回是否达到半数以上成功。
    /// </summary>
    private async Task<bool> PostCloseBackfillAsync(CancellationToken ct)
    {
        try
        {
            var symbols = await GetInstrumentsAsync("stock", ct);
            var list = symbols.Select(x => SymOf(x) ?? "").ToList();
            var t0 = DateTime.Now;
            var gate = new SemaphoreSlim(100, 100);
            var filled = 0;
            var tasks = new List<Task>();
            foreach (var sym in list)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        var (code, _) = ParseSymbol(sym);
                        var rows = await GetMinuteForDay(sym, code, DateTime.Today, ct);
                        if (rows.Count > 0 && MinuteCacheEnabled)
                        {
                            lock (_minuteCacheLock)
                            {
                                _minuteCache[$"minute:{sym}:{DateTime.Today:yyyyMMdd}"] = new MinuteCacheEntry
                                {
                                    Rows = ToObjects(rows),
                                    Ts = DateTime.Now,
                                    DataDate = DateTime.Today,
                                };
                            }
                            Interlocked.Increment(ref filled);
                        }
                    }
                    catch { /* 单股失败不阻断 */ }
                    finally { gate.Release(); }
                }, ct));
            }
            await Task.WhenAll(tasks);
            var ok = filled >= list.Count / 2;
            _logger.LogInformation("盘后当日分时图回填: {Filled}/{Total} 股, 耗时 {Ms}ms, {Result}",
                filled, list.Count, (long)(DateTime.Now - t0).TotalMilliseconds, ok ? "成功" : "未过半");
            return ok;
        }
        catch (Exception e)
        {
            _logger.LogWarning("盘后分时图回填失败: {Msg}", e.Message);
            return false;
        }
    }

    // 分钟 K 缓存 (2026-11-26, 2026-11-27 修正): TSP 修复轮轮询当日窗口(/api/minute date=今日),
    // 分笔合成单请求 0.3-0.77s——当日 TTL 必须**大于**修复轮间隔才可能命中(2.5s < 3s 曾致
    // 100% 冷取, 这是 /api/minute 800ms 的第一根因); 历史 24h(数据不变, 补齐编排重跑秒过)。
    private sealed class MinuteCacheEntry
    {
        public List<object> Rows { get; set; } = null!;
        public DateTime Ts { get; set; }
        public DateTime DataDate { get; set; }
        /// <summary>写入时的交易时段阶段(见 MinutePhase)。阶段切换(午休→下午)后该条目必须作废。</summary>
        public int Phase { get; set; }
    }
    private readonly Dictionary<string, MinuteCacheEntry> _minuteCache = new();
    private readonly object _minuteCacheLock = new();
    /// <summary>
    /// 分钟缓存容量, 默认 8000(全市场 5400 + 历史窗口)。
    /// 曾固定 3000 且按 Ts 淘汰: 当日条目正好是全市场热集, 一轮全市场扫描就能把正在被
    /// TSP 轮询的当日条目挤掉 → 下一轮 100% 冷取, 表现为"缓存好像完全没生效, 每请求
    /// 300ms+"(2026-12-03 实测 10 只里 4 只二次请求仍 400ms)。env TDX_MINUTE_CACHE_MAX 可调。
    /// </summary>
    private static readonly int MinuteCacheMax = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_MINUTE_CACHE_MAX"), out var mcm) && mcm > 0
            ? mcm : 8000,
        512, 40000);

    // 缓存命中/未命中计数, 供 /api/debug/minutecache 观察(TSP 轮询下命中率应 >95%)
    private long _minuteCacheHit, _minuteCacheMiss, _minuteCacheEvict;

    /// <summary>
    /// 最近交易日解析缓存: 无 date / 单日窗口都要先知道"哪天", 原先每次请求打一次日 K
    /// (60ms 级 RTT)。交易日一天只变一次, 盘中 60s 缓存足够。
    /// </summary>
    private readonly Dictionary<string, (DateTime Day, DateTime Ts)> _latestDayCache = new();
    private readonly object _latestDayLock = new();
    /// <summary>
    /// 分钟缓存总开关: TDX_MINUTE_CACHE=0 时完全绕过(不读不写), 用于压测测真实上游吞吐。
    /// 默认开启。关闭后 GetMinuteOneAsync 的 cacheable 恒 false, 也不会污染缓存。
    /// </summary>
    private static readonly bool MinuteCacheEnabled =
        !string.Equals(Environment.GetEnvironmentVariable("TDX_MINUTE_CACHE"), "0", StringComparison.Ordinal);

    /// <summary>
    /// /api/minute 单次请求内的标的并发上限。TSP 的 minute/full_minute 数据集一次传
    /// 多只(symbol 逗号串), 原实现逐只串行 → batch 40 等于 40 次上游往返(10-30s)。
    /// 行情服务器无限速(2026-12-03 实测 880 req/s 零失败), 改为有界并行。
    /// </summary>
    private static readonly int MinuteFanout = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_MINUTE_FANOUT"), out var mf) && mf > 0 ? mf : 64,
        1, 160);
    /// <summary>当日分钟缓存 TTL(ms), 默认 8s(>修复轮 3s/7.5s 间隔); env TDX_MINUTE_TODAY_TTL_MS 可调, 下限 1000</summary>
    private static readonly int _minuteTodayTtlMs =
        int.TryParse(Environment.GetEnvironmentVariable("TDX_MINUTE_TODAY_TTL_MS"), out var ttlMs) && ttlMs >= 1000
            ? ttlMs : 8000;

    private static bool IsInSession()
    {
        var n = DateTime.Now;
        return n.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday
            && n.Hour * 60 + n.Minute is >= 555 and <= 905; // 9:15-15:05
    }

    /// <summary>
    /// 行情 timestamp 生成规则 (2026-12-10): 盘中(9:15-15:05)用当前抓取时刻;
    /// 非盘中用盘中最后一次快照时刻——内存值在(服务跨盘外运行)时精确到秒,
    /// 重启后丢失则确定性推算最近交易时段收盘时刻 15:00:00(周末/节假日取
    /// 上一交易日)。行情盘外定格, timestamp 标成请求时刻会让 K线/分时的
    /// 时间轴与实际行情时间不符(周末拉取会标成周末)。
    /// </summary>
    private long TimestampForQuote()
    {
        DateTime t;
        if (IsInSession())
        {
            t = DateTime.Now;
        }
        else if (_lastIntradayTs != DateTime.MinValue)
        {
            t = _lastIntradayTs;
        }
        else
        {
            t = LastClosedSessionTs();
        }
        return new DateTimeOffset(t).ToUnixTimeMilliseconds();
    }

    /// <summary>最近一个已完结交易时段的收盘时刻(15:00:00): 今天为交易日且
    /// 已过收盘 → 今天; 否则向前找最近的工作日。周末/节假日取节前交易日,
    /// 行情定格于节前收盘, 语义一致。</summary>
    private static DateTime LastClosedSessionTs()
    {
        var now = DateTime.Now;
        var d = now.Date;
        if (!(d.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday) || now.TimeOfDay < new TimeSpan(15, 5, 0))
        {
            // 今天非交易日或未收盘: 向前找最近的工作日
            d = d.AddDays(-1);
            while (d.DayOfWeek is < DayOfWeek.Monday or > DayOfWeek.Friday)
            {
                d = d.AddDays(-1);
            }
        }
        return d.AddHours(15);
    }

    /// <summary>
    /// 当日分钟线所处阶段: 0 盘前 / 1 上午 / 2 午休 / 3 下午 / 4 收盘后 / 5 非交易日。
    /// 午休与收盘后数据已定格(不会再变), 缓存可以给 24h; 交易中只能给 8s。
    /// </summary>
    private static int MinutePhase()
    {
        var n = DateTime.Now;
        if (n.DayOfWeek is < DayOfWeek.Monday or > DayOfWeek.Friday) return 5;
        var m = n.Hour * 60 + n.Minute;
        if (m < 555) return 0;
        if (m <= 690) return 1;   // 9:15-11:30
        if (m < 780) return 2;    // 11:31-12:59 午休
        if (m < 900) return 3;    // 13:00-14:59
        return 4;                 // 15:00 之后
    }

    /// <summary>该阶段当日分钟线是否已定格(午休/收盘后/非交易日不再变化)</summary>
    private static bool MinuteFrozenIn(int phase) => phase is 2 or 4 or 5;

    /// <summary>最近交易日解析(带缓存): 无 date 形态的请求不再每次都打一次日 K。</summary>
    private async Task<DateTime> ResolveLatestTradeDay(string code, CancellationToken ct)
    {
        var ttl = MinuteFrozenIn(MinutePhase()) ? TimeSpan.FromHours(24) : TimeSpan.FromSeconds(60);
        lock (_latestDayLock)
        {
            if (_latestDayCache.TryGetValue(code, out var ent) && DateTime.Now - ent.Ts < ttl)
            {
                return ent.Day;
            }
        }
        var day = await GetLatestTradeDay(code, ct);
        lock (_latestDayLock)
        {
            if (_latestDayCache.Count > 12000) _latestDayCache.Clear();
            _latestDayCache[code] = (day, DateTime.Now);
        }
        return day;
    }

    // ---------- 盘中全市场快照扫描 → 分钟线聚合器 (2026-11-27) ----------
    //
    // 目标: TSP 3s 修复轮拉 /api/minute?date=今日 时, 全市场数据 ≤扫描周期新鲜。
    // 分笔翻页合成单股 0.3-0.77s(活跃股多页 +250ms 页间隔), 5400 股逐股分笔在
    // 2s 内物理不可能; 但批量 quote(80 股/请求)一轮全市场仅 68 请求 × 0.35s /
    // 并发 34 ≈ 0.7-2s —— 用快照流按分钟聚合分时线:
    //   OHLC: 分钟内采样价 first/max/min/last (2-3s 采样密度, 高低近极值,
    //         开收可能偏 1-2 tick; 盘后分时图补齐为交易所口径)
    //   volume/amount: 当日累计值差分, 精确
    // 盘后 16:05 一次性全市场分时图(1 请求/股, 当日无限速, ~20s)回填 24h 缓存。
    private sealed class AggBar
    {
        public DateTime Minute;
        public double Open, High, Low, Close, Volume, Amount;
    }

    /// <summary>
    /// 分钟行（内部强类型）。原先各路径直接产匿名对象，导致"聚合器尾段 + 兜底整日"
    /// 无法合并/回填。对外投影仍是 symbol/datetime/open/high/low/close/volume/amount。
    /// </summary>
    private readonly record struct MinuteRow(
        string Symbol, DateTime Time,
        double Open, double High, double Low, double Close,
        double Volume, double Amount);

    private static List<object> ToObjects(List<MinuteRow> rows)
    {
        var list = new List<object>(rows.Count);
        foreach (var r in rows)
        {
            list.Add(new
            {
                symbol = r.Symbol,
                datetime = r.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                open = r.Open,
                high = r.High,
                low = r.Low,
                close = r.Close,
                volume = r.Volume,
                amount = Math.Round(r.Amount, 2),
            });
        }
        return list;
    }

    private sealed class AggState
    {
        public DateTime Day;
        public List<AggBar> Bars = new();
        public AggBar? Cur;
        public double LastCumVol = -1, LastCumAmt = -1;
    }
    private readonly Dictionary<string, AggState> _agg = new(); // key: 裸 6 位代码
    private readonly object _aggLock = new();
    /// <summary>全市场快照扫描周期(ms)：默认 500，env TDX_SWEEP_INTERVAL_MS 可调（下限 300）。
    /// 一轮 70 批 × 并发 70 实测 p50 148ms / p99 601ms（rt 池），故 500ms 周期下
    /// 客户端最差时效 ≈ 0.7s。</summary>
    private static readonly int SweepIntervalMs =
        int.TryParse(Environment.GetEnvironmentVariable("TDX_SWEEP_INTERVAL_MS"), out var si) && si >= 300 ? si : 500;
    // 并发 45（实测最优档）：70 批分两波，每波 45 并发落到 rt 池 21 台节点(≈2.1 并发/台)。
    // 试过 70(一批一波)：单批并发过高，每台节点同时吃 3-4 个请求被串行化，max 反而更差(877 vs 576)。
    private static readonly int SweepParallelism =
        Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("TDX_SWEEP_PARALLELISM"), out var sp) && sp >= 1 ? sp : 45, 1, 200);
    // 每批股数（env TDX_SWEEP_BATCH，默认 80 = 通达信批量报价单帧上限）：
    // 单帧 80 只实测 130-300ms，是单轮延迟的主要来源；降到 40 请求变快但数量翻倍，
    // 用于"小批 + 高并发"换低延迟的实验开关。
    private static readonly int SweepBatch =
        Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("TDX_SWEEP_BATCH"), out var sb) && sb >= 10 ? sb : 80, 10, 80);
    /// <summary>测试开关：非盘中强制跑扫描（验证时效/压测用，生产不要开）</summary>
    private static readonly bool SweepForce =
        Environment.GetEnvironmentVariable("TDX_SWEEP_FORCE") == "1";
    /// <summary>扫描用池：rt=实时池(80 槽，与分钟批量拉取物理隔离) / main=主池(160 槽)。
    /// 2026-12-03 盘中实测(500ms 周期 / 并发 70)：主池被 TSP full_minute 的 56 路并发挤占，
    /// 每轮 p50 151ms 但 p90 808ms、max 1547ms、41% 超周期；rt 池 p50 148ms、max 601ms、
    /// 仅 8% 超周期。长尾差异来自分钟轮抢 slot，故默认走 rt 池。</summary>
    private static readonly bool SweepUseRtPool =
        (Environment.GetEnvironmentVariable("TDX_SWEEP_POOL") ?? "rt").Trim().ToLowerInvariant() != "main";

    // ---- 时效统计（/api/debug/sweep 暴露）----
    private long _sweepRounds, _sweepOverruns, _sweepLastMs, _sweepMaxMs, _sweepLastCount;
    private DateTime _sweepLastRoundAt = DateTime.MinValue;

    /// <summary>
    /// 当前快照缓存中"最老一条"的年龄(ms)：即客户端能拿到的最差时效。
    /// 注意排除 staleSecs 之前就没再更新过的条目（停牌/退市/无报价标的：扫描会对
    /// quote.Kline==null 的股票 continue，这类条目年龄会无限增长，若不剔除会让
    /// 指标常驻几十秒，与真实时效完全脱钩）。stale 计数单独返回。
    /// </summary>
    public (long oldestAgeMs, long newestAgeMs, int entries, int stale) SweepCacheAge(int staleSecs = 600)
    {
        DateTime nowLocal = DateTime.Now;
        var staleCutoff = (long)staleSecs * 1000;
        lock (_intradayQuotesLock)
        {
            if (_intradayQuotes.Count == 0) return (-1, -1, 0, 0);
            long oldest = long.MinValue, newest = long.MaxValue;
            var stale = 0;
            foreach (var e in _intradayQuotes.Values)
            {
                var age = (long)(nowLocal - e.Ts).TotalMilliseconds;
                if (age < newest) newest = age;
                if (age > staleCutoff) { stale++; continue; }
                if (age > oldest) oldest = age;
            }
            if (oldest == long.MinValue) oldest = -1;
            return (oldest, newest, _intradayQuotes.Count, stale);
        }
    }

    public Dictionary<string, object?> SweepStats()
    {
        var (oldest, newest, entries, stale) = SweepCacheAge();
        return new Dictionary<string, object?>
        {
            ["interval_ms"] = SweepIntervalMs,
            ["parallelism"] = SweepParallelism,
            ["batch"] = SweepBatch,
            ["force"] = SweepForce,
            ["pool"] = SweepUseRtPool ? "rt" : "main",
            ["rounds"] = Interlocked.Read(ref _sweepRounds),
            ["overruns"] = Interlocked.Read(ref _sweepOverruns),
            ["last_ms"] = Interlocked.Read(ref _sweepLastMs),
            ["max_ms"] = Interlocked.Read(ref _sweepMaxMs),
            ["last_count"] = Interlocked.Read(ref _sweepLastCount),
            ["last_round_at"] = _sweepLastRoundAt.ToString("HH:mm:ss.fff"),
            ["cache_oldest_age_ms"] = oldest,
            ["cache_newest_age_ms"] = newest,
            ["cache_entries"] = entries,
            ["cache_stale"] = stale,
            ["p50_bound_ms"] = SweepIntervalMs + Interlocked.Read(ref _sweepLastMs),
        };
    }

    /// <summary>
    /// 连接池运行态: 当前占用与历史峰值。峰值接近池上限说明有路径重复占槽
    /// （外层 SendParallelAsync + 内层 SendAsync 各占 1 槽），或批次过大需要拆小。
    /// </summary>
    public Dictionary<string, object?> PoolStats() => new()
    {
        ["pool_size"] = PoolSize,
        ["pool_in_use"] = Volatile.Read(ref _poolInUse),
        ["pool_peak"] = Volatile.Read(ref _poolPeak),
        ["pool_usage"] = $"{Volatile.Read(ref _poolPeak) * 100.0 / PoolSize:F0}%",
        ["rt_pool_size"] = RtPoolSize,
        ["rt_in_use"] = Volatile.Read(ref _rtPoolInUse),
        ["rt_peak"] = Volatile.Read(ref _rtPoolPeak),
    };

    /// <summary>重置池峰值（压测前后取区间峰值用）。</summary>
    public void ResetPoolPeak()
    {
        Interlocked.Exchange(ref _poolPeak, Volatile.Read(ref _poolInUse));
        Interlocked.Exchange(ref _rtPoolPeak, Volatile.Read(ref _rtPoolInUse));
    }

    /// <summary>分钟缓存运行态: 命中率低/淘汰多说明容量不够或 key 口径不一。</summary>
    public Dictionary<string, object?> MinuteCacheStats()
    {
        var hit = Interlocked.Read(ref _minuteCacheHit);
        var miss = Interlocked.Read(ref _minuteCacheMiss);
        var total = hit + miss;
        int entries, todayEntries;
        lock (_minuteCacheLock)
        {
            entries = _minuteCache.Count;
            todayEntries = _minuteCache.Count(x => x.Value.DataDate == DateTime.Today);
        }
        return new Dictionary<string, object?>
        {
            ["enabled"] = MinuteCacheEnabled,
            ["max"] = MinuteCacheMax,
            ["entries"] = entries,
            ["today_entries"] = todayEntries,
            ["hit"] = hit,
            ["miss"] = miss,
            ["hit_rate"] = total == 0 ? "-" : $"{(double)hit / total:P1}",
            ["evicted"] = Interlocked.Read(ref _minuteCacheEvict),
            ["today_ttl_ms"] = _minuteTodayTtlMs,
            ["phase"] = MinutePhase(),
            ["frozen"] = MinuteFrozenIn(MinutePhase()),
            ["in_session"] = IsInSession(),
            ["latest_day_cached"] = _latestDayCache.Count,
        };
    }

    private void FeedAgg(string code, double price, double cumVol, double cumAmt, DateTime ts)
    {
        lock (_aggLock)
        {
            ApplyAgg(code, price, cumVol, cumAmt, ts);
        }
    }

    /// <summary>
    /// 整批喂入聚合器：一把锁处理 80 只。原实现逐只 lock(_aggLock)，
    /// 扫描 45 批并发时每轮 3600 次锁争用——这才是单轮 400-900ms 的真凶
    /// （同批 80 只的重点是裸请求只要 25ms，说明时间全耗在锁排队上）。
    /// </summary>
    private void FeedAggBatch(List<(string Code, double Price, double CumVol, double CumAmt)> items, DateTime ts)
    {
        lock (_aggLock)
        {
            foreach (var it in items)
            {
                ApplyAgg(it.Code, it.Price, it.CumVol, it.CumAmt, ts);
            }
        }
    }

    /// <summary>聚合器单条更新（调用方必须已持有 _aggLock）</summary>
    private void ApplyAgg(string code, double price, double cumVol, double cumAmt, DateTime ts)
    {
        if (!_agg.TryGetValue(code, out var st))
        {
            _agg[code] = st = new AggState();
        }
        if (st.Day != ts.Date) // 跨日重置
        {
            st.Day = ts.Date;
            st.Bars.Clear();
            st.Cur = null;
            st.LastCumVol = -1;
            st.LastCumAmt = -1;
        }
        if (price <= 0) return; // 停牌/异常帧
        // 只在交易时段建根：扫描循环跑 9:15-15:05，午休(11:31-12:59)与收盘后
        // (15:01-15:05) 虽无成交但快照仍在推，会把整段午休建成 volume=0 的分钟线
        // （实测 11:36/11:37 就是这种午休假根），与历史 240 根口径冲突。
        var mod = ts.Hour * 60 + ts.Minute;
        if (mod < 555 || (mod > 690 && mod < 780) || mod > 900)
        {
            return;
        }
        var minute = new DateTime(ts.Year, ts.Month, ts.Day, ts.Hour, ts.Minute, 0);
        if (st.Cur == null || st.Cur.Minute != minute)
        {
            if (st.Cur != null && st.Cur.Minute < minute)
            {
                st.Bars.Add(st.Cur); // 分钟翻转: 归档上一根
                // 补齐跳过的分钟（扫描轮偶发失败/连接踢线会跳过整分钟）。
                // 用上一根收盘价填 O/H/L/C、量 0，与上游历史分钟的口径一致；
                // 必须按**交易所分钟网格**推进：11:30 的下一根是 13:01，不是 11:31，
                // 直接 +1 分钟会在午休补出 11:31-12:59 共 89 根垃圾 bar。
                var gap = NextSessionMinute(st.Cur.Minute);
                for (var i = 0; gap.HasValue && gap.Value < minute && i < 240; i++)
                {
                    st.Bars.Add(new AggBar
                    {
                        Minute = gap.Value,
                        Open = st.Cur.Close, High = st.Cur.Close,
                        Low = st.Cur.Close, Close = st.Cur.Close,
                    });
                    gap = NextSessionMinute(gap.Value);
                }
            }
            st.Cur = new AggBar
            {
                Minute = minute,
                Open = price, High = price, Low = price, Close = price,
            };
        }
        var c = st.Cur;
        if (price > c.High) c.High = price;
        if (price < c.Low) c.Low = price;
        c.Close = price;
        if (st.LastCumVol >= 0 && cumVol >= st.LastCumVol) c.Volume += cumVol - st.LastCumVol;
        if (st.LastCumAmt >= 0 && cumAmt >= st.LastCumAmt) c.Amount += cumAmt - st.LastCumAmt;
        st.LastCumVol = cumVol;
        st.LastCumAmt = cumAmt;
    }

    /// <summary>
    /// 下一个连续竞价分钟（A 股分钟 K 网格：09:31-11:30 + 13:01-15:00，共 240 根）。
    /// 11:30 的下一根是 13:01；越过 15:00 返回 null（不再补）。
    /// 零成交分钟补空必须用它推进，否则午休会被填上 11:31-12:59 的假 bar。
    /// </summary>
    private static DateTime? NextSessionMinute(DateTime m)
    {
        var t = m.TimeOfDay;
        if (t >= new TimeSpan(11, 30, 0) && t < new TimeSpan(13, 1, 0))
        {
            return m.Date.AddHours(13).AddMinutes(1);
        }
        if (t >= new TimeSpan(15, 0, 0))
        {
            return null;
        }
        return m.AddMinutes(1);
    }

    /// <summary>
    /// 当日"聚合器覆盖是否从开盘起"的判定边界。聚合器从启动时刻开始累积，
    /// 首根晚于 09:31 即说明进程是盘中启动/重启的（09:15-09:25 集合竞价期间
    /// 扫描也会建根，故边界取 09:31 而非 09:30）。
    /// </summary>
    private static DateTime OpenBoundary(DateTime day) => day.Date.AddHours(9).AddMinutes(31);

    /// <summary>
    /// 合并"兜底整日"与"聚合器尾段"：以兜底为底，聚合器同分钟覆盖（聚合器更新、
    /// 量是累计值差分更准），聚合器多出的尾根追加。合并后按时间升序。
    /// </summary>
    private static List<MinuteRow> MergeMinuteRows(List<MinuteRow> baseRows, List<MinuteRow> overrides)
    {
        var map = new Dictionary<DateTime, MinuteRow>(baseRows.Count + overrides.Count);
        foreach (var r in baseRows)
        {
            map[r.Time] = r;
        }
        foreach (var r in overrides)
        {
            map[r.Time] = r;
        }
        return map.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
    }

    /// <summary>
    /// 聚合器键：统一裸 6 位代码。
    /// ParseSymbol 对 "600519.SH" 原样返回全串、对裸 "600519" 返回带前缀的 "sh600519"，
    /// 两种写法互不命中——写入方(扫描, instruments 给的是带后缀形态)与读取方(请求参数)
    /// 只要形态不同，聚合器就整个绕过，退到上游分时接口：多一次 RTT，且当日分时接口
    /// 不返回零成交分钟，低流动性股照样缺根（2026-12-03 实测裸码请求即如此）。
    /// </summary>
    private static string? AggKey(string symbol)
    {
        string code;
        try { code = ParseSymbol(symbol).Item1; } catch { return null; }
        var digits = new string(code.Where(char.IsDigit).ToArray());
        return digits.Length >= 6 ? digits[^6..] : digits;
    }

    /// <summary>聚合器分钟线快照(盘中当日路径); 该股无数据返回 null</summary>
    private List<MinuteRow>? TryGetAggRows(string symbol)
    {
        var code = AggKey(symbol);
        if (code == null) return null;
        lock (_aggLock)
        {
            if (!_agg.TryGetValue(code, out var st) || (st.Cur == null && st.Bars.Count == 0))
            {
                return null;
            }
            var list = new List<MinuteRow>(st.Bars.Count + 1);
            // 零成交分钟必须照常输出(volume=0, 价格=上一根收盘)：
            // 原来这里 `if (b.Volume > 0)` 过滤，把低流动性股票大量分钟吞掉——
            // 002694 盘中只回 50/107 根、002327 缺 6 根、600519 每分钟都有成交所以完整。
            // 上游历史分钟接口对零成交分钟是给 bar 的(12-02 的 240 根里 16 根量 0)，
            // 盘中口径必须一致，否则 TSP 体检按 240 根判缺口、且这些根永远补不回来。
            foreach (var b in st.Bars)
            {
                list.Add(new MinuteRow(symbol, b.Minute,
                    b.Open, b.High, b.Low, b.Close, b.Volume, b.Amount));
            }
            if (st.Cur != null)
            {
                list.Add(new MinuteRow(symbol, st.Cur.Minute,
                    st.Cur.Open, st.Cur.High, st.Cur.Low, st.Cur.Close,
                    st.Cur.Volume, st.Cur.Amount));
            }
            return list;
        }
    }

    /// <summary>
    /// 聚合器里没有该股状态时，用兜底路径刚拿到的"当日整段"直接种进去。
    /// 盘中重启(或 13:01 午后开盘)后聚合器是空的，若不种，每只股票的首个整日请求
    /// 都要走一次分笔合成(0.3-0.4s: 每页 250ms 间隔)，全市场 5400 只就是一次
    /// 5400×0.4s/64 ≈ 34s 的上游冲击。种进去之后 Clear 后续请求直接零 RTT。
    /// 只在该股确实无状态时种，不覆盖扫描线程已经写好的数据；
    /// 且要求数据新鲜(尾根在 3 分钟内)，避免把陈旧快照当成当前状态。
    /// </summary>
    private void SeedAggState(string code, List<MinuteRow> rows)
    {
        if (rows.Count == 0) return;
        var last = rows[^1];
        if (last.Time < DateTime.Now.AddMinutes(-3)) return;
        lock (_aggLock)
        {
            if (_agg.TryGetValue(code, out var exist) && (exist.Cur != null || exist.Bars.Count > 0))
            {
                return;
            }
            var st = new AggState { Day = last.Time.Date };
            for (var i = 0; i < rows.Count - 1; i++)
            {
                var r = rows[i];
                st.Bars.Add(new AggBar
                {
                    Minute = r.Time,
                    Open = r.Open, High = r.High, Low = r.Low, Close = r.Close,
                    Volume = r.Volume, Amount = r.Amount,
                });
            }
            st.Cur = new AggBar
            {
                Minute = last.Time,
                Open = last.Open, High = last.High, Low = last.Low, Close = last.Close,
                Volume = last.Volume, Amount = last.Amount,
            };
            // LastCumVol/Amt 保持 -1：下一次快照到达时只建立累计量基线、不加差额，
            // 该分钟的量只损失"种入时刻→下一快照"这一小段(<1s)，不影响后续分钟。
            _agg[code] = st;
        }
    }

    /// <summary>
    /// 把兜底路径拿到的"当日开盘至今"整段数据回填进聚合器前段。
    /// 盘中重启后聚合器从重启时刻才开始累积，若不回填，当日请求只能拿到尾段
    /// （2026-12-03 11:25 重启后 /api/minute?date=今日 只回 7 根 11:25-11:31）。
    /// 只插到聚合器现有首根之前，不碰 Cur / LastCumVol（那套是累计量差分状态）。
    /// </summary>
    private void SeedAggPrefix(string code, List<MinuteRow> rows, DateTime firstAggMinute)
    {
        var prefix = new List<AggBar>();
        foreach (var r in rows)
        {
            if (r.Time >= firstAggMinute) break;
            prefix.Add(new AggBar
            {
                Minute = r.Time,
                Open = r.Open, High = r.High, Low = r.Low, Close = r.Close,
                Volume = r.Volume, Amount = r.Amount,
            });
        }
        if (prefix.Count == 0) return;
        lock (_aggLock)
        {
            if (!_agg.TryGetValue(code, out var st))
            {
                return; // 聚合器没该股(停牌/扫描未覆盖): 交给扫描线程自行建立, 不硬塞
            }
            var boundary = st.Bars.Count > 0 ? st.Bars[0].Minute
                : st.Cur?.Minute ?? DateTime.MaxValue;
            // 并发下可能已被别的请求回填过，按现有首根重新裁剪，避免重复插入
            var insert = prefix.Where(b => b.Minute < boundary).ToList();
            if (insert.Count == 0) return;
            st.Bars.InsertRange(0, insert);
            _logger.LogInformation("聚合器前段回填 {Code}: +{N} 根 ({From:HH:mm}-{To:HH:mm})",
                code, insert.Count, insert[0].Minute, insert[^1].Minute);
        }
    }

    private async Task<(List<object> Rows, bool FromCache)> GetMinuteOneAsync(string symbol, DateTime? date,
        DateTime? startTime, DateTime? endTime, CancellationToken ct, bool wantFullDay = true)
    {
        // 入参归一化: 对外有三种形态, 缓存键必须有统一口径。
        // 1) 不传 date/窗口 = 最近交易日（网页调试与 TSP 某些轮次都是这个形态）——
        //    原先完全不能缓存, 每次都要一次日 K(取哪天) + 一次分时/分笔 RTT, 实测 61-68ms
        //    且随上游抖动到 400ms。
        // 2) start==end 的单日窗口 = 单日（TSP minute 数据集透传的就是窗口形态,
        //    原先 cacheable 恒 false → 每个请求必然冷取）。
        if (!date.HasValue && !startTime.HasValue && !endTime.HasValue)
        {
            var (c0, _) = ParseSymbol(symbol);
            date = await ResolveLatestTradeDay(c0, ct);
        }
        else if (!date.HasValue && startTime.HasValue && endTime.HasValue
                 && startTime.Value.Date == endTime.Value.Date)
        {
            date = startTime.Value.Date;
            startTime = null;
            endTime = null;
        }

        // 缓存时机: 当日 TTL 必须**大于** TSP 修复轮轮询间隔(depth5 轮 3s / minute 轮 7.5s),
        // 否则下一轮到达时条目必然过期、缓存永不命中——曾因 TTL 2.5s < 3s 导致修复轮
        // 100% 冷取(~800ms/次, 2026-11-27 修正)。分钟 K 本身 60s 一根, 默认 8s 数据年龄
        // 无影响; env TDX_MINUTE_TODAY_TTL_MS 可调。午休/收盘后已定格 → 24h。
        // 历史 24h(数据不变)。
        var phase = MinutePhase();
        string? key = null;
        if (MinuteCacheEnabled)
        {
            if (date.HasValue && !startTime.HasValue && !endTime.HasValue)
            {
                key = $"minute:{symbol}:{date:yyyyMMdd}";
            }
            else
            {
                var ws = (startTime ?? endTime)?.Date;
                var we = (endTime ?? startTime)?.Date;
                if (ws.HasValue || we.HasValue)
                {
                    key = $"minute:{symbol}:{(ws ?? we):yyyyMMdd}-{(we ?? ws):yyyyMMdd}";
                }
            }
        }
        // 盘中当日: 快照扫描聚合器优先(数据年龄 ≤ 扫描周期 ~0.5s, 零 RTT)——
        // TSP 3s 修复轮直接命中, 全市场 2s 级覆盖; 聚合器无该股(停牌/扫描失败)
        // 才回退缓存/分笔合成路径。
        // 注意多日窗口形态 date 为 null(窗口未归一化成单日), 不能直接 date!.Value。
        if (key != null && date.HasValue && date.Value.Date == DateTime.Today && IsInSession())
        {
            var agg = TryGetAggRows(symbol);
            if (agg is { Count: > 0 } && agg[0].Time <= OpenBoundary(DateTime.Today))
            {
                Interlocked.Increment(ref _minuteCacheHit);
                return (ToObjects(agg), true);
            }
            if (agg is { Count: > 0 })
            {
                // 聚合器只覆盖尾段 = 进程是盘中启动/重启的（2026-12-03 11:25 重启后
                // /api/minute?date=今日 只回 7 根）。整日请求时用兜底补齐前段并回填
                // 聚合器，后续请求恢复零 RTT；只要尾 N 根(count)的增量轮不参与，
                // 否则 5400 只全市场增量轮会被打成 5400 次分笔。
                if (wantFullDay)
                {
                    var full = await GetMinuteOneAsyncCore(symbol, date, startTime, endTime, ct);
                    if (full.Count > 0)
                    {
                        var code = AggKey(symbol);
                        if (code != null)
                        {
                            SeedAggPrefix(code, full, agg[0].Time);
                        }
                        return (ToObjects(MergeMinuteRows(full, agg)), false);
                    }
                }
                return (ToObjects(agg), true);
            }
        }
        if (key != null)
        {
            lock (_minuteCacheLock)
            {
                if (_minuteCache.TryGetValue(key, out var ent))
                {
                    // 当日: 时段未变 → 交易中短 TTL / 定格段(午休、收盘后) 24h;
                    // 时段已切换(如 11:30 写入的条目被 13:00 读到) → 直接作废,
                    // 否则午休定格的 121 根会被下午继续命中。
                    if (ent.DataDate == DateTime.Today)
                    {
                        if (ent.Phase == phase)
                        {
                            var ttl = MinuteFrozenIn(phase)
                                ? TimeSpan.FromHours(24)
                                : TimeSpan.FromMilliseconds(_minuteTodayTtlMs);
                            if (DateTime.Now - ent.Ts < ttl)
                            {
                                Interlocked.Increment(ref _minuteCacheHit);
                                return (ent.Rows, true);
                            }
                        }
                    }
                    else if (DateTime.Now - ent.Ts < TimeSpan.FromHours(24))
                    {
                        Interlocked.Increment(ref _minuteCacheHit);
                        return (ent.Rows, true);
                    }
                }
            }
        }
        Interlocked.Increment(ref _minuteCacheMiss);
        var typed = await GetMinuteOneAsyncCore(symbol, date, startTime, endTime, ct);
        var rows = ToObjects(typed);
        // 当日盘中: 顺手把整段种进聚合器，重启后不必逐只再补一次(见 SeedAggState)。
        if (typed.Count > 0 && date.HasValue && date.Value.Date == DateTime.Today && IsInSession())
        {
            var code = AggKey(symbol);
            if (code != null)
            {
                SeedAggState(code, typed);
            }
        }
        if (key != null && rows.Count > 0)
        {
            lock (_minuteCacheLock)
            {
                _minuteCache[key] = new MinuteCacheEntry
                {
                    Rows = rows,
                    Ts = DateTime.Now,
                    DataDate = (date ?? (endTime ?? startTime)?.Date) ?? DateTime.Today,
                    Phase = phase,
                };
                if (_minuteCache.Count > MinuteCacheMax)
                {
                    // 容量控制: 优先淘汰**历史**条目。当日条目是全市场热集(5400 只),
                    // 按 Ts 一刀切会把正在被 TSP 轮询的当日条目挤掉 → 下一轮必然冷取
                    // (2026-12-03 实测 10 只里 4 只二次请求仍 400ms)。
                    var victims = _minuteCache.Where(x => x.Value.DataDate != DateTime.Today)
                        .OrderBy(x => x.Value.Ts).Take(Math.Max(_minuteCache.Count / 4, 1))
                        .Select(x => x.Key).ToList();
                    if (victims.Count == 0)
                    {
                        victims = _minuteCache.OrderBy(x => x.Value.Ts)
                            .Take(Math.Max(_minuteCache.Count / 4, 1)).Select(x => x.Key).ToList();
                    }
                    foreach (var k in victims)
                    {
                        _minuteCache.Remove(k);
                        Interlocked.Increment(ref _minuteCacheEvict);
                    }
                }
            }
        }
        return (rows, false);
    }

    private async Task<List<MinuteRow>> GetMinuteOneAsyncCore(string symbol, DateTime? date,
        DateTime? startTime, DateTime? endTime, CancellationToken ct)
    {
        // 三种模式：
        // 1) date 单日（兼容旧参数）
        // 2) start_time/end_time 多日窗口（TSP 分钟同步透传窗口，内部逐交易日合成）
        // 3) 都不传 = 最近交易日
        List<DateTime> days;
        if (startTime.HasValue || endTime.HasValue)
        {
            var s = (startTime ?? endTime)!.Value.Date;
            var e = (endTime ?? startTime)!.Value.Date;
            if (s > e)
            {
                (s, e) = (e, s);
            }
            days = await ResolveTradeDates(symbol, s, e, ct);
            if (days.Count == 0)
            {
                return new List<MinuteRow>();
            }

            // 历史/窗口统一走分时图接口（GetHistoryMinuteAsync, GetMinuteForDay 历史分支）:
            // 240 条/日恒定、深度一年+（用户实测 2025-04-02 有数据）。
            // 曾在此用 1m K 直取(7 天深度、真 OHLC), 但稀疏成交股的服务器 1m K 同样
            // 稀疏(920160 仅 43 根) → 根数不可控、与 TSP 240 根契约冲突 → 移除。
        }
        else
        {
            var (code0, _) = ParseSymbol(symbol);
            var lastDay = date?.Date ?? await GetLatestTradeDay(code0, ct);
            days = new List<DateTime> { lastDay };
        }

        var (code, _) = ParseSymbol(symbol);
        // 各交易日并行拉取，但限制并发（通达信对高频请求会返回空帧/踢线）；
        // 单日失败降级为空数据，不让整批 502
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = days.Select(d => GetMinuteForDaySafe(symbol, code, d, gate, ct));
        var results = await Task.WhenAll(tasks);
        return results.SelectMany(r => r).ToList();
    }

    // 窗口内交易日：拉窗口日 K，日 K 的日期即交易日（自动跳过节假日）
    private async Task<List<DateTime>> ResolveTradeDates(string symbol, DateTime start, DateTime end,
        CancellationToken ct)
    {
        var (code, _) = ParseSymbol(symbol);
        var result = new List<DateTime>();
        // 日 K 拉取失败**或空帧**（限流时服务器返回合法空响应, 2026-11-25 实测）
        // 都退化为工作日序列（非交易日请求分笔返回空分钟线, 无害）——
        // 此前空帧不触发退化, 窗口直接解析为空导致整批 0 行。
        try
        {
            // 多拉 15 根余量覆盖节假日占位
            var span = (int)(end - start).TotalDays + 16;
            var k = await SendAsync(c => c.GetKlineAsync(KlineType.Day, code, 0,
                (ushort)Math.Min(span, 800), ct), ct);
            if (k.List.Count == 0)
            {
                throw new InvalidDataException("日 K 空帧（疑似限流）");
            }
            foreach (var bar in k.List)
            {
                var d = bar.Time.Date;
                if (d >= start && d <= end)
                {
                    result.Add(d);
                }
            }
            result.Sort();
            if (result.Count == 0)
            {
                throw new InvalidDataException("窗口内无交易日（疑似空帧/数据缺失）");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(
                "{Symbol} 窗口日 K 拉取失败/空帧({Msg}), 退化为工作日序列", symbol, e.Message);
            // 日 K 失败退化为工作日序列（非交易日返回空分钟线，无害）
            for (var d = start; d <= end; d = d.AddDays(1))
            {
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                {
                    result.Add(d);
                }
            }
        }
        return result;
    }

    /// <summary>最近交易日（诊断端点用）：日 K 末根日期，取不到退回今天。</summary>
    public Task<DateTime> GetLatestTradeDayAsync(string symbol, CancellationToken ct)
        => GetLatestTradeDay(ParseSymbol(symbol).Code, ct);

    private async Task<DateTime> GetLatestTradeDay(string code, CancellationToken ct)
    {
        try
        {
            var k = await SendAsync(c => c.GetKlineAsync(KlineType.Day, code, 0, 1, ct), ct);
            if (k.List.Count > 0)
            {
                return k.List[^1].Time.Date;
            }
        }
        catch
        {
            // 取不到日 K 时退回今天
        }
        return DateTime.Today;
    }

    // 1m K 翻页直取窗口（对齐 TdxQuant count 模式）。解码层 Volume 已转手、
    // Amount 为元；返回 null = 窗口内无任何 bar（调用方回退分笔合成）。
    private async Task<List<object>?> GetMinuteKlineWindowAsync(string symbol, string code,
        DateTime startDate, DateTime endDate, CancellationToken ct)
    {
        const ushort pageSize = 800;
        // 窗口交易日×240 + 两日余量, 封顶 8000 根（≈33 个交易日）
        var spanDays = Math.Max(1, (endDate.Date - startDate.Date).Days);
        var total = Math.Min(8000, Math.Max(240, (int)(spanDays * 5.0 / 7 * 240) + 480));
        var raws = new List<Kline>();
        ushort start = 0;
        while (raws.Count < total)
        {
            var page = (ushort)Math.Min(pageSize, total - raws.Count);
            var resp = await SendAsync(c => c.GetKlineAsync(KlineType.Minute, code, start, page, ct), ct, timeoutSec: 30);
            if (resp.List.Count == 0)
            {
                break;
            }
            raws.InsertRange(0, resp.List); // start=0 为最新一页, 往前插
            if (resp.List.Count < page)
            {
                break;
            }
            start += page;
        }
        raws.Sort((a, b) => a.Time.CompareTo(b.Time));
        var list = new List<object>();
        foreach (var k in raws)
        {
            var t = k.Time;
            if (t.Date < startDate || t.Date > endDate)
            {
                continue;
            }
            if (k.Volume <= 0)
            {
                continue; // 无成交分钟, 与分笔合成口径一致
            }
            list.Add(new
            {
                symbol,
                datetime = t.ToString("yyyy-MM-dd HH:mm:ss"),
                open = k.Open,
                high = k.High,
                low = k.Low,
                close = k.Close,
                volume = k.Volume,
                amount = k.Amount,
            });
        }
        return list.Count > 0 ? list : null;
    }

    // 历史分笔全局节流阀：通达信服务器对分笔历史请求有持续速率限制，
    // 超过阈值（实测 ~10+ req/s）后返回合法空帧（批量补齐曾整批被限流）。
    // 仅对历史日期生效；当日分笔（修复轮高频路径）不节流。
    // 并发 4 路(2026-12-01): 大窗口同步(21 日 x 5600 股 = 8.4 万分时请求)在
    // 1 路串行 + 60ms 间隔下吞吐仅 2.2 日/s, 全市场需 10+ 小时; 4 路并发 +
    // 60ms 间隔 ≈ 8-10 req/s, 配合分时接口 1.5s 空帧重试防御, 全市场 ~2.5h。
    private static readonly int HistTickConcurrency = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_HIST_GATE_CONC"), out var hc) && hc >= 1 ? hc : 4,
        1, 16);
    private static readonly SemaphoreSlim HistTickGate = new(HistTickConcurrency, HistTickConcurrency);
    // 历史分时/分笔节流间隔: TDX_HIST_GATE_MS 环境变量可调 (0 = 完全放开并发,
    // 用于压测分时图接口的限流特性; 默认 150ms 防通达信分笔历史限流)。
    private static readonly int HistTickIntervalMs =
        int.TryParse(Environment.GetEnvironmentVariable("TDX_HIST_GATE_MS"), out var gateMs) && gateMs >= 0
            ? gateMs
            : 150;

    // 单日失败重试 + 降级：与 TSP 分钟修复轮并发时连接池争用会产生空帧
    // （InvalidDataException），延迟重试一次，仍失败则记日志返回空
    private async Task<List<MinuteRow>> GetMinuteForDaySafe(string symbol, string code, DateTime day,
        SemaphoreSlim gate, CancellationToken ct)
    {
        var isToday = day.Date == DateTime.Today;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (!isToday && HistTickIntervalMs > 0)
                {
                    await HistTickGate.WaitAsync(ct);
                    try
                    {
                        await Task.Delay(HistTickIntervalMs, ct);
                    }
                    finally
                    {
                        HistTickGate.Release();
                    }
                }
                // HistTickIntervalMs == 0: 完全放开（压测分时图限流特性用）
                await gate.WaitAsync(ct);
                try
                {
                    var rows = await GetMinuteForDay(symbol, code, day, ct);
                    // 限流空帧防御: 服务器限流时返回"合法空帧"（无异常可捕获）。
                    // 历史日非当日——当日必有数据（收盘后）, 空帧大概率是限流,
                    // 延迟重试一次; 停牌股的代价是多一次空请求（可接受）。
                    if (rows.Count == 0 && !isToday && attempt == 1)
                    {
                        _logger.LogWarning(
                            "{Symbol} {Day} 分笔返回空帧（疑似限流），1.5 秒后重试",
                            symbol, day.ToString("yyyyMMdd"));
                        await Task.Delay(1500, ct);
                        var retried = await GetMinuteForDay(symbol, code, day, ct);
                        return retried;
                    }
                    return rows;
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (attempt == 1)
            {
                _logger.LogWarning("{Symbol} {Day} 分笔拉取失败，1.2 秒后重试: {Msg}",
                    symbol, day.ToString("yyyyMMdd"), e.Message);
                await Task.Delay(1200, ct);
            }
            catch (Exception e)
            {
                _logger.LogWarning("{Symbol} {Day} 分钟合成失败（重试后仍失败，跳过）: {Msg}",
                    symbol, day.ToString("yyyyMMdd"), e.Message);
                return new List<MinuteRow>();
            }
        }
    }

    // 单日分笔翻页 → 1 分钟 OHLC。分笔翻页对齐 Go GetMinuteTradeAll：
    // start 为距最新的偏移，start=0 是最新一页，start 递增往回翻，新页插到前面；
    // 页间 250ms 防踢线。非交易日/无数据时通达信返回畸形响应，按空数据处理而非报错。
    private async Task<List<MinuteRow>> GetMinuteForDay(string symbol, string code, DateTime day,
        CancellationToken ct)
    {
        var dateStr = day.ToString("yyyyMMdd");
        var isToday = dateStr == DateTime.Today.ToString("yyyyMMdd");
        var now = DateTime.Now;
        var minutesOfDay = now.Hour * 60 + now.Minute;
        // 盘中窗口: 交易日 9:15-15:05（含集合竞价与收盘）
        var inSession = now.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday
            && minutesOfDay is >= 555 and <= 905;

        if (isToday && inSession)
        {
            // 盘中当日: 分笔合成真 OHLC（GetTradeAsync 实时翻页, 分钟随成交实时出现,
            // 盘中分时图接口的数据不完整故不用）。
            var trades = new List<Trade>();
            try
            {
                const ushort pageSize = 1800;
                ushort start = 0;
                while (true)
                {
                    var resp = await SendAsync(c => c.GetTradeAsync(code, start, pageSize, ct), ct);
                    trades.InsertRange(0, resp.List);
                    if (resp.List.Count < pageSize || start >= 60000)
                    {
                        break;
                    }
                    start += pageSize;
                    await Task.Delay(250, ct);
                }
            }
            catch (InvalidDataException) when (trades.Count == 0)
            {
                return new List<MinuteRow>(); // 非交易日等场景：空分钟线
            }
            var klines = TradeMessage.MergeKlines(trades);
            // 零成交分钟同样要出 bar：分笔合成天生只覆盖**有成交**的分钟
            // (002694 盘中只 54/110 根、002327 缺 7 根, 全是零成交分钟), 而历史
            // 分时是 240 根恒定(12-02 的 240 根里 002694 有 121 根量 0)。两条路径
            // 口径必须一致, 否则 TSP 体检按 240 根判缺口, 这些根永远补不回来。
            // 补法: 按交易所分钟网格推进, 缺口用上一根收盘价 + 量 0。
            var list = new List<MinuteRow>(klines.Count + 8);
            DateTime? lastMinute = null;
            var prevClose = 0.0;
            // 补空上限：只能是"已经发生过"的分钟。分笔序列里带收盘占位记录
            // (时间戳 15:00) 时，若不封顶会把 11:25-14:59 的**未来**分钟全填成
            // 0 量假根(实测 600519 盘中返回 241 根里 125 根假根)。
            var cap = DateTime.Now;
            cap = new DateTime(cap.Year, cap.Month, cap.Day, cap.Hour, cap.Minute, 0);
            foreach (var k in klines)
            {
                var minute = new DateTime(k.Time.Year, k.Time.Month, k.Time.Day, k.Time.Hour, k.Time.Minute, 0);
                if (minute > cap)
                {
                    continue; // 收盘/盘后占位记录，当日尚未发生
                }
                if (lastMinute.HasValue)
                {
                    var gap = NextSessionMinute(lastMinute.Value);
                    for (var i = 0; gap.HasValue && gap.Value < minute && gap.Value <= cap && i < 240; i++)
                    {
                        list.Add(new MinuteRow(symbol, gap.Value,
                            prevClose, prevClose, prevClose, prevClose, 0, 0));
                        gap = NextSessionMinute(gap.Value);
                    }
                }
                list.Add(new MinuteRow(symbol, k.Time,
                    k.Open, k.High, k.Low, k.Close, k.Volume, k.Amount));
                lastMinute = minute;
                prevClose = k.Close;
            }
            return list;
        }

        // 其余全部走分时图接口 GetHistoryMinuteAsync（2026-11-25 按用户要求两态化）:
        //   - 历史日期: 240 条/日恒定、深度一年+（实测 2025-04-02 有数据）;
        //   - 当日收盘后: 分时图返回完整 240 条（盘中分笔合成的稀疏成交股仅
        //     40-206 根, TSP 体检按 240 根判缺口且无法补齐 → 收盘后分时图补齐）。
        // 上游 TSP custom provider 日期解析为"自动推断命中即返回"缺陷版:
// 无秒格式会被 polars 自动推断全 null 吞掉 → 分钟 datetime 统一输出带秒,
// 新(择优)旧(命中即返回)解析器均兼容
// 口径说明: 分时图每分钟仅单价 Price（无高低开收）→ OHLC 同值
        // （1 分钟粒度高低≈收盘, 通达信桌面端 1 分钟图同源）；volume=Number(手)；
        // amount 为估算（Price×量×100, 分时图协议无成交额字段）。
        var hResp = await SendAsync(c => c.GetHistoryMinuteAsync(dateStr, code, ct), ct);
        var hist = new List<MinuteRow>(hResp.List.Count);
        foreach (var pn in hResp.List)
        {
            var t = DateTime.TryParse($"{day:yyyy-MM-dd} {pn.Time}:00", out var parsed)
                ? parsed
                : day;
            hist.Add(new MinuteRow(symbol, t,
                pn.Price, pn.Price, pn.Price, pn.Price,
                pn.Number, Math.Round(pn.Price * pn.Number * 100.0, 2)));
        }
        return hist;
    }

    /// <summary>
    /// 分笔翻页压测: 逐字复刻 GetMinuteForDay 盘中当日分支的分页逻辑
    /// (GetTradeAsync 1800 笔/页 + 页间间隔), 用于量化该路径的真实吞吐与限流边界。
    /// 仅供 /api/debug/trade_stress 调用; 不进任何业务链路。
    /// </summary>
    public async Task<object> StressTradeAsync(string[] symbols, int intervalMs, int maxPages,
        CancellationToken ct)
    {
        var results = await Task.WhenAll(symbols.Select(async sym =>
        {
            var (code, _) = ParseSymbol(sym);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int pages = 0, rows = 0;
            string? err = null;
            try
            {
                const ushort pageSize = 1800;
                ushort start = 0;
                while (true)
                {
                    var resp = await SendAsync(c => c.GetTradeAsync(code, start, pageSize, ct), ct);
                    rows += resp.List.Count;
                    pages++;
                    // 与生产分支同条件: 不满一页 / 偏移到底 / 压测上限
                    if (resp.List.Count < pageSize || start >= 60000 || pages >= maxPages)
                    {
                        break;
                    }
                    start += pageSize;
                    if (intervalMs > 0)
                    {
                        await Task.Delay(intervalMs, ct);
                    }
                }
            }
            catch (Exception e)
            {
                err = $"{e.GetType().Name}: {e.Message}";
            }
            sw.Stop();
            return new
            {
                symbol = sym,
                pages,
                rows,
                ms = (int)sw.ElapsedMilliseconds,
                error = err,
            };
        }));
        return new
        {
            interval_ms = intervalMs,
            symbols = symbols.Length,
            total_pages = results.Sum(r => r.pages),
            total_rows = results.Sum(r => r.rows),
            failed = results.Count(r => r.error != null),
            slowest_ms = results.Length > 0 ? results.Max(r => r.ms) : 0,
            detail = results,
        };
    }

    // ---------- financial ----------

    /// <summary>
    /// 财务数据（按 TSP 五张表契约输出：metrics/income/balance_sheet/cash_flow/shares）。
    /// F10 库全期序列优先: 库有该股数据时输出**全部历史报告期**(每股多行, TSP 历史累积),
    /// 衍生指标逐期跨表组合计算; 库无该股时回退通达信协议快照(仅最新一期)。
    /// </summary>
    public async Task<List<object>> GetFinancialAsync(string[] symbols, string table,
        CancellationToken ct)
    {
        var results = await SendParallelAsync(symbols, async (conn, sym, token) =>
        {
            var (code, _) = ParseSymbol(sym);
            var rows = await BuildDbPeriodRowsAsync(sym, code, table, token);
            if (rows.Count > 0)
            {
                return rows; // List<object> → SendParallelAsync AddRange 展开为多行
            }
            var fi = await conn.GetFinanceInfoAsync(code, token);
            var row = FormatFinancialRow(sym, fi, table);
            await EnrichFinancialRowAsync(row, code, table, token);
            return new List<object> { row };
        }, ct);
        return results;
    }

    private static double? PctDiv(double? a, double? b) =>
        a.HasValue && b is > 0 ? Math.Round(a.Value / b.Value * 100, 4) : null;

    /// <summary>
    /// F10 库全期序列 → TSP canonical 行（每股多行, 按报告期升序）。
    /// 各表驱动序列: metrics/income/balance_sheet/cash_flow/shares,
    /// 同报告期跨表组合计算衍生指标(负债率/净利率/周转率等)。
    /// 库无该股返回空列表(调用方回退协议快照)。
    /// </summary>
    private async Task<List<object>> BuildDbPeriodRowsAsync(string sym, string code,
        string table, CancellationToken ct)
    {
        if (_f10Reader == null)
        {
            return new List<object>();
        }
        var zy = await _f10Reader.GetAllPeriodsAsync(code, "zyzb", ct);
        var ly = await _f10Reader.GetAllPeriodsAsync(code, "lyb", ct);
        var zc = await _f10Reader.GetAllPeriodsAsync(code, "zcfzb", ct);
        var xj = await _f10Reader.GetAllPeriodsAsync(code, "xjllb", ct);
        var gb = await _f10Reader.GetAllPeriodsAsync(code, "gbjg", ct);

        var driver = table switch
        {
            "income" => ly,
            "balance_sheet" => zc,
            "cash_flow" => xj,
            "shares" => gb,
            _ => zy,
        };
        if (driver == null || driver.Count == 0)
        {
            return new List<object>();
        }
        static Dictionary<string, Dictionary<string, double?>> Index(List<F10PeriodRow>? rows) =>
            rows == null
                ? new Dictionary<string, Dictionary<string, double?>>()
                : rows.ToDictionary(r => r.ReportDate.ToString("yyyy-MM-dd"), r => r.Row);
        var zyI = Index(zy);
        var lyI = Index(ly);
        var zcI = Index(zc);
        var xjI = Index(xj);

        var rows = new List<object>();
        for (int i = 0; i < driver.Count; i++)
        {
            var d = driver[i].ReportDate.ToString("yyyy-MM-dd");
            var zy_ = zyI.GetValueOrDefault(d);
            var ly_ = lyI.GetValueOrDefault(d);
            var zc_ = zcI.GetValueOrDefault(d);
            var xj_ = xjI.GetValueOrDefault(d);
            var gb_ = driver[i].Row;

            var row = new Dictionary<string, object?>
            {
                ["symbol"] = sym,
                ["period_end"] = d,
                ["announce_date"] = d, // 库无独立披露日, 用报告期(TSP 容忍缺省)
                ["table"] = table,
            };
            switch (table)
            {
                case "metrics":
                    SetDbFirst(row, "eps_basic", D(zy_, "zyzb_mgsy"));
                    SetDbFirst(row, "eps_diluted", D(zy_, "zyzb_tbmgsy"));
                    SetDbFirst(row, "bps", D(zy_, "zyzb_mgjzc"));
                    SetDbFirst(row, "ocfps", D(zy_, "zyzb_mgxjll"));
                    SetDbFirst(row, "roe", D(zy_, "zyzb_pjjzcsyl"));
                    SetDbFirst(row, "roe_diluted", D(zy_, "zyzb_jzzsyl"));
                    SetDbFirst(row, "gross_margin", D(zy_, "zyzb_xsmll"));
                    SetDbFirst(row, "revenue_yoy", D(zy_, "zyzb_yysrtb"));
                    SetDbFirst(row, "net_income_yoy", D(zy_, "zyzb_jlrtbzzl"));
                    SetDbFirst(row, "revenue", D(ly_, "lyb_yyyzsr"));
                    SetDbFirst(row, "net_income", D(ly_, "lyb_wjlr"));
                    SetDbFirst(row, "total_assets", D(zc_, "zcfzb_zczj"));
                    SetDbFirst(row, "total_equity", D(zc_, "zcfzb_syzqyhgdqyhj"));
                    var ld = D(zc_, "zcfzb_ldfzhj");
                    var fld = D(zc_, "zcfzb_fldfzhj");
                    if (ld.HasValue && fld.HasValue)
                    {
                        SetDbFirst(row, "debt_to_asset_ratio",
                            PctDiv(ld.Value + fld.Value, D(zc_, "zcfzb_zczj")));
                    }
                    SetDbFirst(row, "roa", PctDiv(D(ly_, "lyb_wjlr"), D(zc_, "zcfzb_zczj")));
                    SetDbFirst(row, "net_margin", PctDiv(D(ly_, "lyb_wjlr"), D(ly_, "lyb_yyyzsr")));
                    SetDbFirst(row, "operating_cash_to_revenue",
                        PctDiv(D(xj_, "xjllb_jyhdcsdxjllje"), D(ly_, "lyb_yyyzsr")));
                    // 存货周转率 = 营业成本 / 平均存货(上一报告期, 期初无则单期)
                    var inv = D(zc_, "zcfzb_chje");
                    var invPrev = i > 0 ? D(zcI.GetValueOrDefault(
                        driver[i - 1].ReportDate.ToString("yyyy-MM-dd")), "zcfzb_chje") : null;
                    var cost = D(ly_, "lyb_qzyycb");
                    if (cost is > 0 && inv is > 0)
                    {
                        var avg = invPrev is > 0 ? (inv.Value + invPrev.Value) / 2 : inv.Value;
                        SetDbFirst(row, "inventory_turnover", Math.Round(cost.Value / avg, 4));
                    }
                    break;
                case "income":
                    SetDbFirst(row, "revenue", D(ly_, "lyb_yyyzsr"));
                    SetDbFirst(row, "operating_cost", D(ly_, "lyb_qzyycb"));
                    SetDbFirst(row, "operating_profit", D(ly_, "lyb_syylr"));
                    SetDbFirst(row, "selling_expense", D(ly_, "lyb_xsfy"));
                    SetDbFirst(row, "admin_expense", D(ly_, "lyb_glfy"));
                    SetDbFirst(row, "rd_expense", D(ly_, "lyb_yffy"));
                    SetDbFirst(row, "financial_expense", D(ly_, "lyb_cwfy"));
                    SetDbFirst(row, "non_operating_income", D(ly_, "lyb_jyywsr"));
                    SetDbFirst(row, "non_operating_expense", D(ly_, "lyb_jyywzc"));
                    SetDbFirst(row, "total_profit", D(ly_, "lyb_slrze"));
                    SetDbFirst(row, "income_tax", D(ly_, "lyb_jsds"));
                    SetDbFirst(row, "net_income", D(ly_, "lyb_wjlr"));
                    SetDbFirst(row, "net_income_attributable", D(ly_, "lyb_gsymgsgddjlr"));
                    SetDbFirst(row, "net_income_deducted", D(zy_, "zyzb_kfjlr"));
                    SetDbFirst(row, "basic_eps", D(zy_, "zyzb_mgsy"));
                    SetDbFirst(row, "diluted_eps", D(zy_, "zyzb_tbmgsy"));
                    break;
                case "balance_sheet":
                    SetDbFirst(row, "total_assets", D(zc_, "zcfzb_zczj"));
                    SetDbFirst(row, "total_current_assets", D(zc_, "zcfzb_ldzchj"));
                    SetDbFirst(row, "total_non_current_assets", D(zc_, "zcfzb_fldzchj"));
                    SetDbFirst(row, "cash_and_equivalents", D(zc_, "zcfzb_hbzj"));
                    SetDbFirst(row, "accounts_receivable", D(zc_, "zcfzb_yszk"));
                    SetDbFirst(row, "inventory", D(zc_, "zcfzb_chje"));
                    SetDbFirst(row, "fixed_assets", D(zc_, "zcfzb_gdzcje"));
                    SetDbFirst(row, "intangible_assets", D(zc_, "zcfzb_wxzc"));
                    SetDbFirst(row, "goodwill", D(zc_, "zcfzb_sy"));
                    SetDbFirst(row, "total_current_liabilities", D(zc_, "zcfzb_ldfzhj"));
                    SetDbFirst(row, "total_non_current_liabilities", D(zc_, "zcfzb_fldfzhj"));
                    var ld2 = D(zc_, "zcfzb_ldfzhj");
                    var fld2 = D(zc_, "zcfzb_fldfzhj");
                    if (ld2.HasValue && fld2.HasValue)
                    {
                        SetDbFirst(row, "total_liabilities", ld2.Value + fld2.Value);
                    }
                    SetDbFirst(row, "short_term_borrowing", D(zc_, "zcfzb_dqjk"));
                    SetDbFirst(row, "long_term_borrowing", D(zc_, "zcfzb_cqjk"));
                    SetDbFirst(row, "accounts_payable", D(zc_, "zcfzb_yfzk_2"));
                    SetDbFirst(row, "total_equity", D(zc_, "zcfzb_syzqyhgdqyhj"));
                    SetDbFirst(row, "equity_attributable", D(zc_, "zcfzb_gsymgssyzqyhj"));
                    SetDbFirst(row, "retained_earnings", D(zc_, "zcfzb_wfplr"));
                    SetDbFirst(row, "minority_interest", D(zc_, "zcfzb_ssgdqy"));
                    break;
                case "cash_flow":
                    SetDbFirst(row, "net_operating_cash_flow", D(xj_, "xjllb_jyhdcsdxjllje"));
                    SetDbFirst(row, "net_investing_cash_flow", D(xj_, "xjllb_tzhdcsdxjllje"));
                    SetDbFirst(row, "net_financing_cash_flow", D(xj_, "xjllb_czhdcsdxjllje"));
                    SetDbFirst(row, "capex", D(xj_, "xjllb_gjgdzcwxzchqtcqzczfdxj"));
                    SetDbFirst(row, "net_cash_change", D(xj_, "xjllb_wxjjxjdjwjzje"));
                    break;
                case "shares":
                    // gbjg 的 report_date 是股本变动日而非报告期, 规范化到上一个季末;
                    // 原始变动日保留在 announce_date(换手率按公告日取股本更精确)
                    var qd = DateOnly.TryParse(d, out var dd)
                        ? FormatQuarterEnd((uint)(dd.Year * 10000 + dd.Month * 100 + dd.Day))
                        : d;
                    row["period_end"] = qd;
                    row["announce_date"] = d;
                    SetDbFirst(row, "total_shares", D(gb_, "gbjg_zgb"));
                    SetDbFirst(row, "float_shares", D(gb_, "gbjg_ltag"));
                    break;
            }
            rows.Add(row);
        }
        return rows;
    }

    // ---------- financial F10 库补齐 (2026-11-27) ----------
    //
    // 通达信 FinanceInfo 快照缺大量契约列(毛利率/同比/费用明细/借款/权益拆分/现金流
    // 三净额等)——从 F10 财务库(cw_zyzb/cw_lyb/cw_zcfzb/cw_xjllb)最新报告期补齐。
    // 规则: 只填 null/缺失键, 不覆盖协议已有值; period_end 用库内真实报告期(协议的
    // UpdatedDate 是更新日近似)。库未采集该股/不可用时静默保持原样。

    private static double? D(Dictionary<string, double?>? dict, string col) =>
        dict != null && dict.TryGetValue(col, out var v) ? v : null;

    private static void SetIfAbsent(Dictionary<string, object?> row, string key, double? v)
    {
        if (v.HasValue && (!row.ContainsKey(key) || row[key] is null))
        {
            row[key] = v.Value;
        }
    }

    /// <summary>DB 值优先：库有值直接覆盖协议快照（本地库为第一数据源, 协议仅兜底）。</summary>
    private static void SetDbFirst(Dictionary<string, object?> row, string key, double? v)
    {
        if (v.HasValue)
        {
            row[key] = v.Value;
        }
    }

    private async Task EnrichFinancialRowAsync(Dictionary<string, object?> row, string code,
        string table, CancellationToken ct)
    {
        if (_f10Reader == null)
        {
            return;
        }
        try
        {
            // 本地库优先(DB-first): 库有值的字段直接覆盖协议快照; 协议值兜底库缺列。
            switch (table)
            {
                case "metrics":
                {
                    var z = await _f10Reader.GetLatestAsync(code, "zyzb", ct);
                    if (z == null) return;
                    row["period_end"] = z.ReportDate.ToString("yyyy-MM-dd");
                    row["announce_date"] = row["period_end"];
                    SetDbFirst(row, "eps_basic", D(z.Latest, "zyzb_mgsy"));             // 基本每股收益
                    SetDbFirst(row, "eps_diluted", D(z.Latest, "zyzb_tbmgsy"));         // 摊薄每股收益
                    SetDbFirst(row, "bps", D(z.Latest, "zyzb_mgjzc"));                  // 每股净资产
                    SetDbFirst(row, "ocfps", D(z.Latest, "zyzb_mgxjll"));               // 每股经营现金流
                    SetDbFirst(row, "roe", D(z.Latest, "zyzb_pjjzcsyl"));               // 平均净资产收益率%
                    SetDbFirst(row, "roe_diluted", D(z.Latest, "zyzb_jzzsyl"));         // 摊薄净资产收益率%
                    SetDbFirst(row, "gross_margin", D(z.Latest, "zyzb_xsmll"));         // 销售毛利率%
                    SetDbFirst(row, "revenue_yoy", D(z.Latest, "zyzb_yysrtb"));         // 营收同比%
                    SetDbFirst(row, "net_income_yoy", D(z.Latest, "zyzb_jlrtbzzl"));    // 净利同比%
                    // 资产负债率 = 负债合计/资产总计(zcfzb)
                    var zc0 = await _f10Reader.GetLatestAsync(code, "zcfzb", ct);
                    if (zc0 != null)
                    {
                        SetDbFirst(row, "total_assets", D(zc0.Latest, "zcfzb_zczj"));
                        var debt = D(zc0.Latest, "zcfzb_ldfzhj");
                        var ndebt = D(zc0.Latest, "zcfzb_fldfzhj");
                        var assets = D(zc0.Latest, "zcfzb_zczj");
                        if (debt.HasValue && ndebt.HasValue && assets is > 0)
                        {
                            SetDbFirst(row, "debt_to_asset_ratio",
                                Math.Round((debt.Value + ndebt.Value) / assets.Value * 100, 4));
                        }
                    }
                    // 净利率 = 净利润/营业收入(lyb)
                    var l0 = await _f10Reader.GetLatestAsync(code, "lyb", ct);
                    if (l0 != null)
                    {
                        var ni = D(l0.Latest, "lyb_wjlr");
                        var rev = D(l0.Latest, "lyb_yyyzsr");
                        if (ni.HasValue && rev is > 0)
                        {
                            SetDbFirst(row, "net_margin", Math.Round(ni.Value / rev.Value * 100, 4));
                        }
                        SetDbFirst(row, "net_income", ni);
                        SetDbFirst(row, "revenue", rev);
                    }
                    // 经营现金/营收 = 经营净额/营业收入(xjllb/lyb)
                    var x0 = await _f10Reader.GetLatestAsync(code, "xjllb", ct);
                    if (x0 != null && l0 != null)
                    {
                        var ocf = D(x0.Latest, "xjllb_jyhdcsdxjllje");
                        var rev = D(l0.Latest, "lyb_yyyzsr");
                        if (ocf.HasValue && rev is > 0)
                        {
                            SetDbFirst(row, "operating_cash_to_revenue",
                                Math.Round(ocf.Value / rev.Value * 100, 4));
                        }
                    }
                    // 存货周转率 = 营业成本/平均存货(上一报告期均值, 期初无则单期)
                    var zc = zc0 ?? await _f10Reader.GetLatestAsync(code, "zcfzb", ct);
                    var cost = D(l0?.Latest, "lyb_qzyycb");
                    var inv = D(zc?.Latest, "zcfzb_chje");
                    var invPrev = D(zc?.PrevPeriod, "zcfzb_chje");
                    if (cost is > 0 && inv is > 0)
                    {
                        var avg = invPrev is > 0 ? (inv + invPrev) / 2 : inv;
                        SetDbFirst(row, "inventory_turnover", Math.Round(cost.Value / avg.Value, 4));
                    }
                    break;
                }
                case "income":
                {
                    var l = await _f10Reader.GetLatestAsync(code, "lyb", ct);
                    if (l == null) return;
                    row["period_end"] = l.ReportDate.ToString("yyyy-MM-dd");
                    row["announce_date"] = row["period_end"];
                    SetDbFirst(row, "revenue", D(l.Latest, "lyb_yyyzsr"));              // 营业收入
                    SetDbFirst(row, "operating_cost", D(l.Latest, "lyb_qzyycb"));       // 其中:营业成本
                    SetDbFirst(row, "operating_profit", D(l.Latest, "lyb_syylr"));      // 营业利润
                    SetDbFirst(row, "selling_expense", D(l.Latest, "lyb_xsfy"));
                    SetDbFirst(row, "admin_expense", D(l.Latest, "lyb_glfy"));
                    SetDbFirst(row, "rd_expense", D(l.Latest, "lyb_yffy"));
                    SetDbFirst(row, "financial_expense", D(l.Latest, "lyb_cwfy"));
                    SetDbFirst(row, "non_operating_income", D(l.Latest, "lyb_jyywsr"));     // 加:营业外收入
                    SetDbFirst(row, "non_operating_expense", D(l.Latest, "lyb_jyywzc"));    // 减:营业外支出
                    SetDbFirst(row, "total_profit", D(l.Latest, "lyb_slrze"));          // 利润总额
                    SetDbFirst(row, "income_tax", D(l.Latest, "lyb_jsds"));
                    SetDbFirst(row, "net_income", D(l.Latest, "lyb_wjlr"));             // 净利润
                    SetDbFirst(row, "net_income_attributable", D(l.Latest, "lyb_gsymgsgddjlr"));
                    var z1 = await _f10Reader.GetLatestAsync(code, "zyzb", ct);
                    SetDbFirst(row, "net_income_deducted", D(z1?.Latest, "zyzb_kfjlr"));    // 扣非净利
                    SetDbFirst(row, "basic_eps", D(z1?.Latest, "zyzb_mgsy"));
                    SetDbFirst(row, "diluted_eps", D(z1?.Latest, "zyzb_tbmgsy"));
                    break;
                }
                case "balance_sheet":
                {
                    var zc = await _f10Reader.GetLatestAsync(code, "zcfzb", ct);
                    if (zc == null) return;
                    row["period_end"] = zc.ReportDate.ToString("yyyy-MM-dd");
                    row["announce_date"] = row["period_end"];
                    SetDbFirst(row, "total_assets", D(zc.Latest, "zcfzb_zczj"));
                    SetDbFirst(row, "total_current_assets", D(zc.Latest, "zcfzb_ldzchj"));
                    SetDbFirst(row, "total_non_current_assets", D(zc.Latest, "zcfzb_fldzchj"));
                    SetDbFirst(row, "cash_and_equivalents", D(zc.Latest, "zcfzb_hbzj"));       // 货币资金
                    SetDbFirst(row, "accounts_receivable", D(zc.Latest, "zcfzb_yszk"));        // 资产侧应收账款
                    SetDbFirst(row, "inventory", D(zc.Latest, "zcfzb_chje"));
                    SetDbFirst(row, "fixed_assets", D(zc.Latest, "zcfzb_gdzcje"));
                    SetDbFirst(row, "intangible_assets", D(zc.Latest, "zcfzb_wxzc"));
                    SetDbFirst(row, "goodwill", D(zc.Latest, "zcfzb_sy"));
                    // 负债合计 = 流动负债合计 + 非流动负债合计
                    var ld = D(zc.Latest, "zcfzb_ldfzhj");
                    var fld = D(zc.Latest, "zcfzb_fldfzhj");
                    SetDbFirst(row, "total_current_liabilities", ld);
                    SetDbFirst(row, "total_non_current_liabilities", fld);
                    if (ld.HasValue && fld.HasValue)
                    {
                        SetDbFirst(row, "total_liabilities", ld.Value + fld.Value);
                    }
                    SetDbFirst(row, "short_term_borrowing", D(zc.Latest, "zcfzb_dqjk"));
                    SetDbFirst(row, "long_term_borrowing", D(zc.Latest, "zcfzb_cqjk"));
                    SetDbFirst(row, "accounts_payable", D(zc.Latest, "zcfzb_yfzk_2"));         // 负债侧应付账款
                    SetDbFirst(row, "total_equity", D(zc.Latest, "zcfzb_syzqyhgdqyhj"));       // 所有者权益合计
                    SetDbFirst(row, "equity_attributable", D(zc.Latest, "zcfzb_gsymgssyzqyhj"));
                    SetDbFirst(row, "retained_earnings", D(zc.Latest, "zcfzb_wfplr"));         // 未分配利润
                    SetDbFirst(row, "minority_interest", D(zc.Latest, "zcfzb_ssgdqy"));
                    break;
                }
                case "cash_flow":
                {
                    var x = await _f10Reader.GetLatestAsync(code, "xjllb", ct);
                    if (x == null) return;
                    row["period_end"] = x.ReportDate.ToString("yyyy-MM-dd");
                    row["announce_date"] = row["period_end"];
                    SetDbFirst(row, "net_operating_cash_flow", D(x.Latest, "xjllb_jyhdcsdxjllje"));
                    SetDbFirst(row, "net_investing_cash_flow", D(x.Latest, "xjllb_tzhdcsdxjllje"));
                    SetDbFirst(row, "net_financing_cash_flow", D(x.Latest, "xjllb_czhdcsdxjllje"));
                    SetDbFirst(row, "capex", D(x.Latest, "xjllb_gjgdzcwxzchqtcqzczfdxj"));
                    SetDbFirst(row, "net_cash_change", D(x.Latest, "xjllb_wxjjxjdjwjzje"));    // 五、现金净增加额
                    break;
                }
                case "shares":
                {
                    var g = await _f10Reader.GetLatestAsync(code, "gbjg", ct);
                    if (g == null) return;
                    row["period_end"] = g.ReportDate.ToString("yyyy-MM-dd");
                    row["announce_date"] = row["period_end"];
                    SetDbFirst(row, "total_shares", D(g.Latest, "gbjg_zgb"));           // 总股本(股)
                    SetDbFirst(row, "float_shares", D(g.Latest, "gbjg_ltag"));          // 流通A股(股)
                    break;
                }
            }
        }
        catch (Exception e)
        {
            _logger.LogDebug("financial {Table}/{Code} F10 补齐失败(忽略): {Msg}", table, code, e.Message);
        }
    }

    // 匿名对象 → 字典(属性声明序=JSON 序), 供 EnrichFinancialRowAsync 按 null 键补齐
    private static Dictionary<string, object?> ToDict(object anon) =>
        anon.GetType().GetProperties()
            .ToDictionary(p => p.Name, p => (object?)p.GetValue(anon));

    /// <summary>yyyyMMdd → 上一个已结束季末(1-3月→上年1231, 4-6月→0331, 7-9月→0630, 10-12月→0930)。
    /// 更新日所在季度对应的"最近已披露报告期"。</summary>
    private static string FormatQuarterEnd(uint ymdRaw)
    {
        var ymd = (int)ymdRaw;
        var y = ymd / 10000;
        var m = ymd / 100 % 100;
        return m switch
        {
            <= 3 => $"{y - 1:D4}-12-31",
            <= 6 => $"{y:D4}-03-31",
            <= 9 => $"{y:D4}-06-30",
            _ => $"{y:D4}-09-30",
        };
    }

    private static Dictionary<string, object?> FormatFinancialRow(string symbol, FinanceInfo fi, string table)
    {
        // 通达信协议仅提供 UpdatedDate（最新财报的更新日期），无独立报告期/披露日。
        // TSP 契约必需 period_end（报告期，报告期合并键）——**规范化到最近季末**，
        // 否则每股更新日不同会产生 2026-10-28 这类"日频假报告期"污染 TSP 合并键。
        var periodEnd = fi.UpdatedDate > 0
            ? FormatQuarterEnd(fi.UpdatedDate)
            : null;
        var ipoDate = fi.IpoDate > 0
            ? $"{fi.IpoDate / 10000:D4}-{fi.IpoDate / 100 % 100:D2}-{fi.IpoDate % 100:D2}"
            : null;
        double SafeDiv(double a, double b) => b != 0 ? Math.Round(a / b, 4) : 0;
        // 百分比列契约口径：百分点（12.3 表示 12.3%），与 realtime 小数制不同
        double Pct(double a, double b) => b != 0 ? Math.Round(a / b * 100, 4) : 0;

        // 公共指标（原始快照值）。canonical 列名见 docs/custom-data-source.md
        var metricsRow = new
        {
            symbol,
            period_end = periodEnd,
            announce_date = periodEnd,
            // TSP metrics canonical 列
            eps_basic = SafeDiv(fi.ShuiHouLiRun, fi.ZongGuBen),               // 每股收益（累计）
            bps = SafeDiv(fi.JingZiChan, fi.ZongGuBen),                       // 每股净资产
            ocfps = SafeDiv(fi.JingYingXianJinLiu, fi.ZongGuBen),             // 每股经营现金流
            roe = Pct(fi.ShuiHouLiRun, fi.JingZiChan),                        // ROE（百分点）
            roa = Pct(fi.ShuiHouLiRun, fi.ZongZiChan),                        // ROA（百分点）
            operating_cash_to_revenue = Pct(fi.JingYingXianJinLiu, fi.ZhuYingShouRu), // 经营现金/营收（百分点, 可推导）
            gross_margin = (double?)null,                                     // 协议无营业成本
            net_margin = Pct(fi.JingLiRun, fi.ZhuYingShouRu),                 // 净利率（百分点）
            debt_to_asset_ratio = Pct(fi.LiuDongFuZhai + fi.ChangQiFuZhai, fi.ZongZiChan),
            revenue_yoy = (double?)null,                                      // 协议无历史期
            net_income_yoy = (double?)null,
            // 金额补充（元）
            net_income = fi.JingLiRun,
            revenue = fi.ZhuYingShouRu,
            total_assets = fi.ZongZiChan,
            total_equity = fi.JingZiChan,
            holder_count = fi.GuDongRenShu,
            table = "metrics",
        };

        return table switch
        {
            "income" => ToDict(new
            {
                symbol, period_end = periodEnd, announce_date = periodEnd, table = "income",
                revenue = fi.ZhuYingShouRu,          // 主营收入（元）
                main_profit = fi.ZhuYingLiRun,       // 主营利润
                operating_profit = fi.YingYeLiRun,   // 营业利润
                total_profit = fi.LiRunZongHe,       // 利润总额
                net_income = fi.JingLiRun,           // 净利润（canonical）
                net_income_after_tax = fi.ShuiHouLiRun,
                investment_income = fi.TouZiShouYi,
                basic_eps = SafeDiv(fi.ShuiHouLiRun, fi.ZongGuBen),
            }),
            "balance_sheet" => ToDict(new
            {
                symbol, period_end = periodEnd, announce_date = periodEnd, table = "balance_sheet",
                total_assets = fi.ZongZiChan,
                total_current_assets = fi.LiuDongZiChan,
                total_non_current_assets = fi.ZongZiChan - fi.LiuDongZiChan, // 可推导: 资产总计 - 流动资产
                fixed_assets = fi.GuDingZiChan,
                intangible_assets = fi.WuXingZiChan,
                total_current_liabilities = fi.LiuDongFuZhai,
                long_term_borrowing = (double?)null,
                total_liabilities = fi.LiuDongFuZhai + fi.ChangQiFuZhai,
                total_equity = fi.JingZiChan,
                retained_earnings = fi.WeiFenLiRun,
                inventory = fi.CunHuo,
                accounts_receivable = fi.YingShouZhangKuan,
                capital_reserve = fi.ZiBenGongJiJin,
            }),
            "cash_flow" => ToDict(new
            {
                symbol, period_end = periodEnd, announce_date = periodEnd, table = "cash_flow",
                net_operating_cash_flow = fi.JingYingXianJinLiu,
                net_cash_change = fi.ZongXianJinLiu,  // 通达信"总现金流"，语义近似
            }),
            "shares" => ToDict(new
            {
                symbol, period_end = periodEnd, announce_date = periodEnd,
                ipo_date = ipoDate, table = "shares",
                total_shares = fi.ZongGuBen,          // 股
                float_shares = fi.LiuTongGuBen,       // 股
                // 非流通股字段在股改后多为历史遗留值，对全流通股协议可能返回
                // 超过总股本的垃圾值——超出总股本时置 null（契约：不启发式伪造）
                state_share = fi.GuoJiaGu <= fi.ZongGuBen ? (double?)fi.GuoJiaGu : null,
                sponsor_share = fi.FaQiRenFaRenGu <= fi.ZongGuBen ? (double?)fi.FaQiRenFaRenGu : null,
                legal_person_share = fi.FaRenGu <= fi.ZongGuBen ? (double?)fi.FaRenGu : null,
                b_share = fi.BGu <= fi.ZongGuBen ? (double?)fi.BGu : null,
                h_share = fi.HGu <= fi.ZongGuBen ? (double?)fi.HGu : null,
                employee_share = fi.ZhiGongGu <= fi.ZongGuBen ? (double?)fi.ZhiGongGu : null,
                holder_count = fi.GuDongRenShu,
            }),
            _ => ToDict(metricsRow),
        };
    }

    // ---------- adj_factor（可选能力）----------

    /// <summary>
    /// 除权因子：交易所公式推导单事件比值（非累积，累积链由 TSP pipeline 构建）。
    /// 数据链对齐 TdxQuant: GBBQ 事件接口(10 股口径) → 一次 count 模式日K取齐
    /// 窗口内收盘价 → 交易所公式推导 → 涨跌停自检剔除异常因子。
    /// </summary>
    // ---------- adj_factor（cn.equity.ex-factor.events.v1 契约）----------
    //
    // 每次请求完整返回所给区间内的事件; 每行 symbol / 北京时间 trade_date(YYYY-MM-DD) /
    // 正数 ex_factor(单次除权前价÷除权后价)。供应商能确认整区间无事件时返回一行
    // no_events(date/ratio 留空); 漏回标的或空数组都视为缺少来源证据 —— 故每只请求
    // 标的必有响应行。

    public async Task<List<object>> GetAdjFactorsAsync(string symbolsParam, DateTime? start,
        DateTime? end, CancellationToken ct)
    {
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tasks = symbols.Select(async (sym, idx) =>
        {
            try
            {
                return (Idx: idx, Rows: await GetAdjFactorsOneAsync(sym, start, end, ct), Err: (string?)null);
            }
            catch (Exception e)
            {
                _logger.LogWarning("adj_factor {Sym} 拉取失败: {Msg}", sym, e.Message);
                return (Idx: idx, Rows: new List<object>(), Err: e.Message);
            }
        });
        var results = await Task.WhenAll(tasks);
        return results.OrderBy(r => r.Idx).SelectMany(r => r.Rows).ToList();
    }

    /// <summary>按代码前缀给涨跌停幅度(自检容差用): 创业板/科创板 20%, 北交所 30%, 主板 10%。</summary>
    private static double PriceLimit(string symbol)
    {
        var code = symbol.Split('.')[0];
        if (code.StartsWith("300") || code.StartsWith("301") || code.StartsWith("302") ||
            code.StartsWith("688") || code.StartsWith("689"))
        {
            return 0.20;
        }
        if (code.StartsWith("8") || code.StartsWith("4") || code.StartsWith("92"))
        {
            return 0.30;
        }
        return 0.10;
    }

    // ---------- adj_factor 本地表(每日定时全市场落库, API 读表毫秒级) ----------

    private static readonly string _adjFactorDiskPath = Path.Combine(
        AppContext.BaseDirectory, "cache", "adj_factor_events.json");
    private List<object>? _adjFactorTable;
    private HashSet<string>? _adjFactorTableSymbols;

    /// <summary>
    /// 已扫描标的集合（含"扫描过但无除权事件"的标的）。
    /// 只靠 <see cref="_adjFactorTableSymbols"/>（有事件行）判定覆盖会导致从未分红
    /// 送股的标的每次请求都被判成"本地表未覆盖"而回源实时拉取，读表提速对该批
    /// 标的完全失效（2026-12-02 实测 TSP 全量拉取时有整批标的回源）。
    /// </summary>
    private HashSet<string> _adjFactorScannedSymbols = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _adjFactorTableLoadedAt = DateTime.MinValue;
    private readonly object _adjTableLock = new();

    /// <summary>每日定时循环: 首轮 150s 后(错开股本 enrich), 此后每日 06:45。</summary>
    public async Task StartAdjFactorSyncLoopAsync(CancellationToken ct)
    {
        _logger.LogInformation("除权因子落库循环启动(150s 后首轮, 此后每日 06:45)");
        var lastRunDate = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(150), ct);
                var today = DateTime.Today;
                if (lastRunDate == today)
                {
                    var next = today.AddDays(1).AddHours(6).AddMinutes(45);
                    var wait = next - DateTime.Now;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, ct);
                    }
                    today = DateTime.Today;
                }
                lastRunDate = today;
                await SyncAdjFactorEventsAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                // 当日重试(10 分钟间隔, 最多至 23:00): 落库失败若直接等到次日 06:45,
                // 当天表就是空的——全量拉取可能撞上其他任务(如 TSP 同步 job)导致
                // 连接池耗尽失败, 错峰重试大概率成功。
                _logger.LogWarning("除权因子落库失败(10 分钟后重试, 23:00 前有效): {Msg}", e.Message);
                if (DateTime.Now.Hour < 23)
                {
                    lastRunDate = DateTime.MinValue; // 允许当日重试
                }
                await Task.Delay(TimeSpan.FromMinutes(10), ct);
            }
        }
    }

    /// <summary>全市场逐股 GBBQ+日K → AdjEvent 明细 → 落库(JSON) + 内存表刷新。</summary>
    private async Task SyncAdjFactorEventsAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 峰值取本轮的（reset 到当前占用），日志直接反映落库对主力池的压力
        Interlocked.Exchange(ref _poolPeak, Volatile.Read(ref _poolInUse));
        var rows = await GetInstrumentsAsync("stock", ct);
        // 北交所(.BJ)与沪深一起落库: GBBQ 协议对北交所正常返回(2026-12-03 实测 920107
        // 4 条含 2 次除权除息, 单只 360ms), 只是并发容忍度低——32 路并发会被服务器
        // 踢连接(IOException 连接已断开), 8/16 路稳定。故 BJ 单独用低并发批次。
        var symbols = rows
            .Select(r => RowStr(r, "symbol"))
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
        if (symbols.Count == 0)
        {
            _logger.LogWarning("除权因子落库跳过: 维表为空");
            return;
        }
        _logger.LogInformation("除权因子落库开始: {Count} 只", symbols.Count);
        // 分批限并发: GBBQ 是全历史大包(单标的数百 KB~数 MB), 一次性 160 路并发
        // 会被行情服务器判定为异常会话并整批踢连接, 触发连接池反复重建(2026-12-02
        // 实测落库 5 分钟重建 10 余轮)。32 路/批(每台服务器 8 路)平稳且总耗时可控。
        const int AdjBatchSize = 32;
        const int AdjBatchSizeBj = 8;   // 北交所节点并发上限更低
        var enriched = new List<object>(symbols.Count);
        async Task FetchChunksAsync(IEnumerable<string> syms, int size)
        {
            foreach (var chunk in syms.Chunk(size))
            {
                // 复用外层连接(传 conn 给 FetchAdjEventsAsync): 每只只占 1 槽,
                // 否则外层 + 内层各占 1 槽, chunk 32 实际吃 64 槽。
                // 超时 90s: 内层 GBBQ 8s + 日K 60s, 留足余量(默认 30s 会把慢标的砍掉)。
                var part = await SendParallelAsync(chunk, async (conn, sym, token) =>
                {
                    try
                    {
                        var evs = await FetchAdjEventsAsync(sym, null, conn);
                        return (Sym: sym, Evs: (List<AdjEvent>?)evs.Events);
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning("除权因子落库 {Sym} 拉取失败: {Msg}", sym, e.Message);
                        return (Sym: sym, Evs: (List<AdjEvent>?)null);
                    }
                }, ct, timeoutSec: 90);
                enriched.AddRange(part);
            }
        }
        var bjSyms = symbols.Where(s => s.EndsWith(".BJ", StringComparison.OrdinalIgnoreCase)).ToList();
        var otherSyms = symbols.Where(s => !s.EndsWith(".BJ", StringComparison.OrdinalIgnoreCase)).ToList();
        await FetchChunksAsync(otherSyms, AdjBatchSize);
        if (bjSyms.Count > 0)
        {
            _logger.LogInformation("除权因子落库: 北交所 {Count} 只(并发 {Conc})", bjSyms.Count, AdjBatchSizeBj);
            await FetchChunksAsync(bjSyms, AdjBatchSizeBj);
        }
        var all = new List<Dictionary<string, object?>>();
        var symSet = new HashSet<string>();                                    // 有事件的标的
        var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);    // 拉取成功(含零事件)
        var failed = new List<string>();                                       // 拉取失败(含超时)
        foreach (var item in enriched)
        {
            if (item is not (string Sym, List<AdjEvent> Evs) || Evs is null)
            {
                if (item is (string BadSym, _)) failed.Add(BadSym);
                continue;
            }
            scanned.Add(Sym);
            if (Evs.Count > 0)
            {
                symSet.Add(Sym);
            }
            foreach (var e in Evs)
            {
                all.Add(new Dictionary<string, object?>
                {
                    ["symbol"] = Sym,
                    ["trade_date"] = e.Day.ToString("yyyy-MM-dd"),
                    ["ex_factor"] = e.Ratio,
                    ["event_status"] = "event",
                    ["dividend"] = e.Dividend,
                    ["bonus"] = e.Bonus,
                    ["allot"] = e.Allot,
                    ["allot_price"] = e.AllotPrice,
                    ["prev_close"] = e.PrevClose,
                });
            }
        }
        if (all.Count == 0)
        {
            _logger.LogWarning("除权因子落库: 0 行(全市场拉取失败), 保留旧表");
            return;
        }
        lock (_adjTableLock)
        {
            _adjFactorTable = all.Cast<object>().ToList();
            _adjFactorTableSymbols = symSet;
            _adjFactorScannedSymbols = scanned;
            _adjFactorTableLoadedAt = DateTime.UtcNow;
            WriteAdjFactorDiskCache(all, scanned);
        }
        _logger.LogInformation(
            "除权因子落库完成: {Rows} 行/{Syms} 只(扫描 {Scanned} 只, 失败 {Failed} 只), " +
            "耗时 {Sec:F0}s, 主力池峰值 {Peak}/{Size}",
            all.Count, symSet.Count, scanned.Count, failed.Count, sw.Elapsed.TotalSeconds,
            Volatile.Read(ref _poolPeak), PoolSize);
        if (failed.Count > 0)
        {
            _logger.LogWarning("除权因子落库失败标的({Count}): {List}",
                failed.Count, string.Join(",", failed.Take(30)));
        }
    }

    private void WriteAdjFactorDiskCache(List<Dictionary<string, object?>> rows, HashSet<string> scanned)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_adjFactorDiskPath)!);
            // v2: 额外记录"已扫描标的"(含零事件)。旧格式只存事件行, 无法区分
            // "该股从未分红" 与 "该股没拉过", 导致零事件标的每次请求都回源。
            var doc = new Dictionary<string, object?>
            {
                ["version"] = 2,
                ["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["scanned"] = scanned.OrderBy(s => s, StringComparer.Ordinal).ToList(),
                ["rows"] = rows,
            };
            var json = JsonSerializer.Serialize(doc);
            // 先写临时文件再原子替换: 避免写一半被重启打断, 留下半截 JSON 导致加载失败
            var tmp = _adjFactorDiskPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _adjFactorDiskPath, overwrite: true);
        }
        catch (Exception e)
        {
            _logger.LogWarning("除权因子表磁盘缓存写入失败(忽略): {Msg}", e.Message);
        }
    }

    private void EnsureAdjFactorTable()
    {
        if (_adjFactorTable != null) return;
        lock (_adjTableLock)
        {
            if (_adjFactorTable != null) return;
            try
            {
                if (File.Exists(_adjFactorDiskPath))
                {
                    var json = File.ReadAllText(_adjFactorDiskPath);
                    List<Dictionary<string, object?>>? rows = null;
                    var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            // v1 旧文件: 纯事件行数组, 无 scanned(降级为"有事件=已扫描")
                            rows = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(json);
                        }
                        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (doc.RootElement.TryGetProperty("rows", out var rowsEl))
                            {
                                rows = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(rowsEl.GetRawText());
                            }
                            if (doc.RootElement.TryGetProperty("scanned", out var scEl))
                            {
                                var list = JsonSerializer.Deserialize<List<string>>(scEl.GetRawText());
                                if (list is { Count: > 0 })
                                {
                                    scanned = list.ToHashSet(StringComparer.OrdinalIgnoreCase);
                                }
                            }
                        }
                    }
                    if (rows is { Count: > 0 })
                    {
                        var syms = rows
                            .Select(r => r.TryGetValue("symbol", out var s) ? s?.ToString() ?? "" : "")
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        _adjFactorTable = rows.Cast<object>().ToList();
                        _adjFactorTableSymbols = syms;
                        // v1 文件无 scanned 时退化为"有事件标的", 保持旧行为
                        _adjFactorScannedSymbols = scanned.Count > 0 ? scanned : syms;
                        _adjFactorTableLoadedAt = DateTime.UtcNow;
                        _logger.LogInformation("除权因子表加载: {Rows} 行/{Syms} 只 (已扫描 {Scanned} 只)",
                            rows.Count, syms.Count, _adjFactorScannedSymbols.Count);
                    }
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning("除权因子表加载失败(将实时拉取): {Msg}", e.Message);
            }
        }
    }

    /// <summary>本地表命中时: 返回该标的区间内的明细行(8 字段契约); 表未覆盖该标的则 null(走实时 fallback)。</summary>
    private List<object>? GetAdjFactorFromTable(string symbol, DateTime? start, DateTime? end)
    {
        EnsureAdjFactorTable();
        lock (_adjTableLock)
        {
            // 覆盖判定用"已扫描"集合: 扫描过但无事件 → 返回 no_events 占位, 不回源
            if (_adjFactorTable is null || !_adjFactorScannedSymbols.Contains(symbol))
            {
                return null;
            }
            var result = new List<object>();
            foreach (var r in _adjFactorTable)
            {
                var d = r as Dictionary<string, object?>;
                if (d is null || !string.Equals(d.TryGetValue("symbol", out var s) ? s?.ToString() : null, symbol, StringComparison.OrdinalIgnoreCase)) continue;
                var td = d.TryGetValue("trade_date", out var t) ? t?.ToString() : null;
                if (td is null) continue;
                if (start.HasValue && string.CompareOrdinal(td, start.Value.ToString("yyyy-MM-dd")) < 0) continue;
                if (end.HasValue && string.CompareOrdinal(td, end.Value.ToString("yyyy-MM-dd")) > 0) continue;
                result.Add(new Dictionary<string, object?>(d)
                {
                    ["event_status"] = "event",
                });
            }
            if (result.Count == 0)
            {
                // 表覆盖该标的但区间无事件 → no_events 占位(契约: 不返回空数组)
                result.Add(new Dictionary<string, object?>
                {
                    ["symbol"] = symbol,
                    ["trade_date"] = (string?)null,
                    ["ex_factor"] = (double?)null,
                    ["event_status"] = "no_events",
                });
            }
            return result;
        }
    }

    private async Task<List<object>> GetAdjFactorsOneAsync(string symbol, DateTime? start,
        DateTime? end, CancellationToken ct)
    {
        // 畸形标的(如空代码 ".SZ")直接返回 no_events 占位, 不进 GBBQ 协议层:
        // 空代码会被协议层按前缀规则推断成 US 市场并抛 "暂不支持市场: US",
        // 触发 2 次重试 + 5 分钟重试队列(2026-12-02 实测单日 1343 次异常)。
        if (!IsValidSymbol(symbol))
        {
            _logger.LogDebug("adj_factor 非法标的跳过: '{Sym}'", symbol);
            return new List<object>
            {
                new Dictionary<string, object?>
                {
                    ["symbol"] = symbol,
                    ["trade_date"] = (string?)null,
                    ["ex_factor"] = (double?)null,
                    ["event_status"] = "no_events",
                },
            };
        }
        // 本地表优先(每日 06:45 定时全市场落库): 命中则毫秒级返回, 不打行情服务器。
        // 表未覆盖该标的(新上市等)才走实时 fallback(GBBQ+日K, ~1 秒)。
        var fromTable = GetAdjFactorFromTable(symbol, start, end);
        if (fromTable is not null)
        {
            return fromTable;
        }
        _logger.LogInformation("adj_factor {Sym} 本地表未覆盖, 实时拉取", symbol);
        var allEvents = await GetAdjEventsCachedAsync(symbol, start, end, ct);
        // 区间过滤(契约: 每次请求完整返回所给区间内的事件)
        var rows = allEvents
            .Where(e => (!start.HasValue || e.Day >= start.Value.Date) &&
                        (!end.HasValue || e.Day <= end.Value.Date))
            .Select(e => (object)new
            {
                symbol,
                trade_date = e.Day.ToString("yyyy-MM-dd"),
                ex_factor = e.Ratio,
                event_status = "event",
                dividend = e.Dividend,
                bonus = e.Bonus,
                allot = e.Allot,
                allot_price = e.AllotPrice,
                prev_close = e.PrevClose,
            })
            .ToList();
        if (rows.Count == 0)
        {
            // 供应商能确认该区间无事件(或全部被自检剔除) → no_events 占位,
            // 永不返回空数组(空数组 = 缺少来源证据)
            rows.Add(new { symbol, trade_date = (string?)null, ex_factor = (double?)null, event_status = "no_events" });
        }
        return rows;
    }

    // adj_factor 事件缓存: 除权事件静态不变(仅新事件追加), GBBQ+日K 拉取约 1 秒,
    // 缓存后重复请求毫秒级。缓存行带 CoveredFrom(日K窗口起点): 区间感知拉取 ——
    // 请求 start 落在缓存覆盖范围内即命中(增量同步小区间只需拉小窗口日K)。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, Lazy<Task<(DateTime Time, DateTime CoveredFrom, List<AdjEvent> Events)>>> _adjCache = new();
    private static readonly TimeSpan AdjCacheTtl = TimeSpan.FromHours(6);

    private sealed record AdjEvent(DateTime Day, double Ratio,
        double Dividend, double Bonus, double Allot, double AllotPrice, double PrevClose);

    private async Task<List<AdjEvent>> GetAdjEventsCachedAsync(string symbol, DateTime? start,
        DateTime? end, CancellationToken ct)
    {
        // 请求的有效覆盖下界: 无 start 时等效为 2600 根日K窗口起点(协议上限 ~10.6 年)
        var today = DateTime.Today;
        var needFrom = start.HasValue
            ? start.Value.Date
            : today.AddDays(-2600);
        while (true)
        {
            var lazy = _adjCache.GetOrAdd(symbol,
                _ => new Lazy<Task<(DateTime, DateTime, List<AdjEvent>)>>(
                    () => FetchAdjEventsAsync(symbol, needFrom)));
            var (time, coveredFrom, events) = await lazy.Value;
            if (DateTime.UtcNow - time < AdjCacheTtl && coveredFrom <= needFrom)
            {
                return events;
            }
            // 过期 或 缓存覆盖范围不足(上次小区间, 本次更早的 start) → 移除重建
            _adjCache.TryRemove(symbol, out _);
        }
    }

    private async Task<(DateTime Time, DateTime CoveredFrom, List<AdjEvent> Events)> FetchAdjEventsAsync(
        string symbol, DateTime? start, StConn? conn = null)
    {
        try
        {
            var today = DateTime.Today;
            // 日K count 区间感知: 无 start 拉满 2600 根; 有 start 只拉 (today-start)+15 根
            // (区间前一日收盘需入窗, +15 缓冲), 下限 30 根
            var count = start.HasValue
                ? Math.Clamp((today - start.Value.Date).Days + 15, 30, 2600)
                : 2600;
            var coveredFrom = today.AddDays(-count);
            var (code, _) = ParseSymbol(symbol);
            // GBBQ: 有外层连接时直接复用（落库路径，外层 SendParallelAsync 已占槽），
            // 否则走 SendAsync 自取连接（API 实时 fallback 路径）。
            // 正常标的(含北交所)实测 <1s, 8s 足够；自取连接时加一次重试，偶发被服务器
            // 踢连接(IOException)可自愈。复用外层连接时不重试——异常上抛由外层重取连接。
            var gbbq = conn is null
                ? await SendAsync(c => c.GetGbbqAsync(code, CancellationToken.None), CancellationToken.None,
                    timeoutSec: 8, retries: 1)
                : await SendOnAsync(conn, c => c.GetGbbqAsync(code, CancellationToken.None), 8);
            var events = gbbq.List
                .Where(g => g.IsXRXD())
                .Select(g => g.XrxD())
                // 事件先按 coveredFrom 预过滤: 窗口外事件配不出价, 不进入输出
                .Where(x => x.Time.Date > coveredFrom)
                .OrderBy(x => x.Time)
                .ToList();
            var list = new List<AdjEvent>();
            if (events.Count > 0)
            {
                // 一次 count 模式日K取齐窗口内收盘价（配价与自检共用），页间间隔走全局 30ms。
                var daily = conn is null
                    ? await SendAsync(c => c.GetKlineDayAllAsync(code, count, CancellationToken.None),
                        CancellationToken.None, timeoutSec: 60)
                    : await SendOnAsync(conn, c => c.GetKlineDayAllAsync(code, count, CancellationToken.None), 60);
                var closes = daily.List
                    .Where(k => k.Close > 0)
                    .GroupBy(k => k.Time.Date)
                    .ToDictionary(g => g.Key, g => g.First().Close);

                var limit = PriceLimit(symbol);
                foreach (var x in events)
                {
                    var exd = x.Time.Date;
                    // 前收盘 = 除权日前最后一个交易日的原始收盘价
                    DateTime? prevDay = null;
                    foreach (var d in closes.Keys.OrderBy(d => d))
                    {
                        if (d >= exd)
                        {
                            break;
                        }
                        prevDay = d;
                    }
                    if (prevDay == null)
                    {
                        continue; // 日K窗口未覆盖（窗口起点当日事件），跳过不伪造
                    }
                    var p = closes[prevDay.Value];
                    // 交易所除权参考价: (P*10 − Fenhong + Peigu·Peigujia) / (10 + Songzhuangu + Peigu)
                    var refPrice = x.Pre(p);
                    if (refPrice <= 0)
                    {
                        _logger.LogWarning(
                            "adj_factor {Sym} {Exd} 参考价无法计算(P={P} D={D} S={S} AR={Ar} AP={Ap}), 跳过",
                            symbol, exd, p, x.Fenhong, x.Songzhuangu, x.Peigu, x.Peigujia);
                        continue;
                    }
                    var factor = Math.Round(p / refPrice, 6);
                    // 涨跌停自检: 错误因子会令复权后除权日涨跌幅超出板限
                    DateTime? exDay = null;
                    foreach (var d in closes.Keys.OrderBy(d => d))
                    {
                        if (d >= exd)
                        {
                            exDay = d;
                            break;
                        }
                    }
                    if (exDay != null)
                    {
                        var ret = closes[exDay.Value] / (p / factor) - 1.0;
                        if (Math.Abs(ret) > limit + 0.02)
                        {
                            _logger.LogWarning(
                                "adj_factor 自检剔除 {Sym} {Exd}: 复权后除权日涨跌幅 {Pct:F1}% 超出涨跌停",
                                symbol, exd, ret * 100);
                            continue;
                        }
                    }
                    list.Add(new AdjEvent(exd, factor,
                        Math.Round(x.Fenhong / 10.0, 4), Math.Round(x.Songzhuangu / 10.0, 4),
                        Math.Round(x.Peigu / 10.0, 4), x.Peigujia, p));
                }
            }
            return (DateTime.UtcNow, coveredFrom, list);
        }
        catch (Exception e)
        {
            // 失败短缓存 5 分钟(近似立即过期), 避免反复打失败请求又不至于长时间拿不到数据。
            // CoveredFrom 必须是 MinValue: 外层 GetAdjEventsCachedAsync 用
            // `coveredFrom <= needFrom` 判命中, 写 MaxValue 会永远不命中 → while 里
            // TryRemove 后立即重建, 变成无限重试(请求永不返回)。
            _logger.LogWarning("adj_factor {Sym} 拉取失败(5 分钟后重试): {Msg}", symbol, e.Message);
            return (DateTime.UtcNow - AdjCacheTtl + TimeSpan.FromMinutes(5),
                DateTime.MinValue, new List<AdjEvent>());
        }
    }

    // ---------- 分时图（价格快照序列）----------

    /// <summary>
    /// 连接池预热: 并行建立全部 PoolSize 个连接（per-slot 锁并行拨号）+ 预热标的
    /// 维表（避免 realtime_all 首次并发批次串行抢维表 20 秒）。
    /// </summary>
    public async Task<object> WarmupPoolAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tasks = Enumerable.Range(0, PoolSize)
            .Select(async i =>
            {
                await GetConnAsync(i, ct);
                return i;
            })
            .ToArray();
        var done = await Task.WhenAll(tasks);
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await GetInstrumentsAsync("stock", ct);
        }
        catch (Exception e)
        {
            _logger.LogWarning("预热维表失败（下次请求重试）: {Msg}", e.Message);
        }
        sw.Stop();
        return new
        {
            pool_size = PoolSize,
            established = done.Distinct().Count(),
            elapsed_ms = sw.ElapsedMilliseconds,
            instruments_ms = sw2.ElapsedMilliseconds,
        };
    }

    /// <summary>1 分钟 K 直取探测（对齐 TdxQuant count 模式的前期验证）。</summary>
    public async Task<object> GetMinuteKlineProbeAsync(string symbol, int count, CancellationToken ct)
    {
        var (code, _) = ParseSymbol(symbol);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var k = await SendAsync(c => c.GetKlineAsync(KlineType.Minute, code, 0, (ushort)Math.Min(count, 800), ct), ct, timeoutSec: 30);
        sw.Stop();
        var bars = k.List
            .OrderBy(b => b.Time)
            .Select(b => new
            {
                time = b.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                open = b.Open,
                high = b.High,
                low = b.Low,
                close = b.Close,
                volume = b.Volume,
                amount = b.Amount,
            })
            .ToList();
        var byDay = bars.GroupBy(b => b.time[..10])
            .ToDictionary(g => g.Key, g => g.Count());
        return new
        {
            requested = count,
            returned = bars.Count,
            elapsed_ms = sw.ElapsedMilliseconds,
            days = byDay,
            first = bars.FirstOrDefault(),
            last = bars.LastOrDefault(),
        };
    }

    public async Task<List<object>> GetMinuteChartAsync(string symbolsParam, DateTime? date,
        CancellationToken ct)
    {
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = await SendParallelAsync(symbols, async (conn, sym, token) =>
        {
            var (code, _) = ParseSymbol(sym);
            var day = date ?? DateTime.Today;
            var resp = day.Date == DateTime.Today
                ? await conn.GetMinuteAsync(sym, token)
                : await conn.GetHistoryMinuteAsync(day.ToString("yyyyMMdd"), sym, token);
            return resp.List.Select(pn => (object)new
            {
                symbol = sym,
                time = pn.Time,
                price = pn.Price,
                volume = pn.Number,
            }).ToList();
        }, ct);
        return results;
    }

    // ---------- 前/后复权 K 线 ----------

    /// <summary>拉取股本变迁事件并转换为除权除息列表</summary>
    private async Task<List<XrxD>> GetXrxDAsync(StConn conn, string code, CancellationToken ct)
    {
        var gbbq = await conn.GetGbbqAsync(code, ct);
        return gbbq.List.Where(g => g.IsXRXD()).Select(g => g.XrxD()).ToList();
    }

    /// <summary>前复权/后复权日线（对齐通达信桌面端，四舍五入到分）</summary>
    public async Task<List<object>> GetAdjustedKlineAsync(string symbolsParam, DateTime? start,
        DateTime? end, bool qfq, CancellationToken ct)
    {
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = await SendParallelAsync(symbols, async (conn, sym, token) =>
        {
            var (code, _) = ParseSymbol(sym);
            var total = start == null ? 800 : CountTradingDays(start.Value, end);
            var raw = await conn.GetKlineDayAllAsync(code, total, token);
            var xs = await GetXrxDAsync(conn, code, token);
            var pre = XrxDs.Pre(xs, raw.List);
            var fs = FactorCalculator.Factors(pre);
            var adjusted = qfq ? FactorCalculator.ApplyQfq(raw.List, fs) : FactorCalculator.ApplyHfq(raw.List, fs);
            var list = new List<object>();
            foreach (var k in adjusted)
            {
                if (start != null && k.Time.Date < start.Value.Date) continue;
                if (end != null && k.Time.Date > end.Value.Date) continue;
                list.Add(new
                {
                    symbol = sym,
                    date = k.Time.ToString("yyyy-MM-dd"),
                    open = k.Open,
                    high = k.High,
                    low = k.Low,
                    close = k.Close,
                    volume = k.Volume,
                    amount = k.Amount,
                    fq = qfq ? "qfq" : "hfq",
                });
            }
            return list;
        }, ct);
        return results;
    }

    // ---------- 集合竞价 / F10 ----------

    public async Task<List<object>> GetCallAuctionAsync(string symbolsParam, CancellationToken ct)
    {
        var symbols = symbolsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = await SendParallelAsync(symbols, async (conn, sym, token) =>
        {
            var (code, _) = ParseSymbol(sym);
            var resp = await conn.GetCallAuctionAsync(code, token);
            return resp.List.Select(ca => (object)new
            {
                symbol = sym,
                time = ca.Time.ToString("HH:mm:ss"),
                price = ca.Price,
                match = ca.Match,
                unmatched = ca.Unmatched,
                flag = ca.Flag,
            }).ToList();
        }, ct);
        return results;
    }

    public async Task<object> GetCompanyAsync(string symbol, CancellationToken ct)
    {
        var (code, _) = ParseSymbol(symbol);
        var categories = await SendAsync(c => c.GetCompanyCategoryAsync(code, ct), ct);
        return new
        {
            symbol,
            categories = categories.Select(c => new
            {
                name = c.Name,
                filename = c.Filename,
                start = c.Start,
                length = c.Length,
            }),
            count = categories.Count,
        };
    }

    public async Task<object> GetCompanyContentAsync(string symbol, string filename,
        uint start, uint length, CancellationToken ct)
    {
        var (code, _) = ParseSymbol(symbol);
        return new
        {
            symbol,
            filename,
            content = await SendAsync(c => c.GetCompanyContentAsync(code, filename, start, length, ct), ct),
        };
    }

    // ---------- 板块/配置数据（zhb.zip，缓存）----------

    private Dictionary<string, byte[]>? _zhbCache;

    private async Task<Dictionary<string, byte[]>> ZhbAsync(CancellationToken ct)
    {
        if (_zhbCache != null)
        {
            return _zhbCache;
        }
        _zhbCache = await SendAsync(c => c.GetZhbFilesAsync(ct), ct, timeoutSec: 120);
        return _zhbCache;
    }

    /// <summary>板块成分（block_*.dat 二进制 + tdxzs 回填板块指数代码）</summary>
    public async Task<object> GetBlocksAsync(string file, CancellationToken ct)
    {
        var raw = await SendAsync(c => c.GetBlockFileRawAsync(file, ct), ct, timeoutSec: 60);
        var blocks = BlockMessage.ParseBlockFile(raw);
        var zhb = await ZhbAsync(ct);
        var zs = ReportParser.ParseTdxZs(zhb.GetValueOrDefault(ReportFiles.TdxZs, Array.Empty<byte>()));
        var n = ReportParser.FillBlockIndex(blocks, zs);
        return new
        {
            file,
            count = blocks.Count,
            filled_index = n,
            blocks = blocks.Select(b => new
            {
                name = b.Name,
                index = b.Index,
                type = b.Type,
                codes = b.Codes,
            }),
        };
    }

    /// <summary>zhb.zip 配置解析：part=tdxzs/tdxbk/tdxhy/spblock/stat/stat2/xgsg/bjmore</summary>
    /// <summary>友好名 → zhb 内实际文件名</summary>
    private static readonly Dictionary<string, string> ZhbParts = new()
    {
        ["tdxzs"] = ReportFiles.TdxZs,
        ["tdxzs3"] = ReportFiles.TdxZs3,
        ["tdxdszs"] = ReportFiles.TdxDsZs,
        ["tdxbk"] = ReportFiles.TdxBk,
        ["tdxhy"] = ReportFiles.TdxHy,
        ["spblock"] = ReportFiles.SpBlock,
        ["stat"] = ReportFiles.TdxStat,
        ["stat2"] = ReportFiles.TdxStat2,
        ["xgsg"] = ReportFiles.Xgsg,
        ["bjmore"] = ReportFiles.TdxBjMore,
    };

    public async Task<object> GetZhbPartAsync(string part, CancellationToken ct)
    {
        if (!ZhbParts.TryGetValue(part.ToLowerInvariant(), out var actualFile))
        {
            throw new ArgumentException($"未知的 zhb 配置项: {part}（可选: {string.Join("/", ZhbParts.Keys)}）");
        }
        var zhb = await ZhbAsync(ct);
        byte[] bytes = zhb.GetValueOrDefault(actualFile, Array.Empty<byte>());
        return actualFile switch
        {
            ReportFiles.TdxZs or ReportFiles.TdxZs3 or ReportFiles.TdxDsZs => new
            {
                part, count = 0,
                items = ReportParser.ParseTdxZs(bytes).Select(z => new { z.Name, z.Code, z.Type, z.SubType, z.Ref }),
            },
            ReportFiles.TdxBk => new
            {
                part,
                items = ReportParser.ParseTdxBk(bytes).Select(b => new { b.Short, b.Full }),
            },
            ReportFiles.TdxHy => new
            {
                part,
                items = ReportParser.ParseTdxHy(bytes).Select(h => new { h.Market, h.Code, h.TdxHy, h.SwHy }),
            },
            ReportFiles.SpBlock => new
            {
                part,
                items = ReportParser.ParseSpBlock(bytes).Select(b => new { b.Name, b.Codes }),
            },
            ReportFiles.TdxStat => new
            {
                part,
                items = ReportParser.ParseTdxStat(bytes).Select(t => new { t.Market, t.Code, t.Date, t.PeTtm, t.TrendDays, t.ChangePct, t.PeStatic, t.DivYield, t.Chg5, t.Chg10, t.Chg20, t.Chg60, t.ChgYtd }),
            },
            ReportFiles.TdxStat2 => new
            {
                part,
                items = ReportParser.ParseTdxStat2(bytes).Select(t => new { t.Market, t.Code, t.Date, t.BlockIndex, t.Amount, t.AmountPrev, t.IpoPrice, t.High52W, t.Low52W }),
            },
            ReportFiles.Xgsg => new
            {
                part,
                items = ReportParser.ParseXgsg(bytes).Select(x => new { x.Market, x.Code, x.Date, x.IssuePrice, x.Name }),
            },
            ReportFiles.TdxBjMore => new
            {
                part,
                items = ReportParser.ParseTdxBjMore(bytes).Select(b => new { b.Symbol, b.Name }),
            },
            _ => throw new ArgumentException($"未知的 zhb 配置项: {part}"),
        };
    }

    /// <summary>原始配置文件字节（zhb 内）</summary>
    public async Task<object> GetZhbRawAsync(string file, CancellationToken ct)
    {
        var zhb = await ZhbAsync(ct);
        return new { file, exists = zhb.ContainsKey(file), size = zhb.GetValueOrDefault(file, Array.Empty<byte>()).Length };
    }

    // ---------- 扩展行情连接池（tdxex，7727，期货/港股/外盘）----------

    // 扩展行情与标准行情协议不同（帧前缀 0x01 / 帧头 0xB1CB7400 + zlib），独立池物理隔离。
    // 池上限 20 连接（2026-12-06 需求，可用 TDX_EX_POOL_SIZE 调低）：免费扩展行情主站
    // 对连接风暴/频繁探测敏感，不需要主池 160 级别的并发。
    private static readonly int ExPoolSize = Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("TDX_EX_POOL_SIZE"), out var exn) && exn > 0 ? exn : 20,
        1, 20);
    private readonly ExConn?[] _exPool = new ExConn?[ExPoolSize];
    private readonly SemaphoreSlim[] _exGates;
    private readonly SemaphoreSlim[] _exInitGates;
    private int _exRr;
    // 池占用观测（/api/debug/ex）：当前占用 + 历史峰值，与主池口径一致（防连接数泄露）。
    private int _exInUse, _exPeak;
    // 探测并发限流：每路探测并发拨 16 台 × 3s 窗口，20 槽同时惰性建连时会形成
    // 320 连接的风暴打爆免费主站 → 全局最多 4 路探测同时进行。
    private readonly SemaphoreSlim _exProbeGate = new(4, 4);
    // 已验证可用的 DATA 级节点（探测命中置前，最多缓存 4 台）：
    // 后续槽拨号只探缓存列表（秒级完成），失败清缓存回退全量探测。
    private volatile string[]? _exGoodHosts;
    // 全量探测失败后的冷却（免费主站频繁探测会被 RST），期间快速失败。
    private DateTime _exProbeCooldownUtc = DateTime.MinValue;
    private string? _exLastError;

    private static ConnectionOptions ExDialOptions() => new()
    {
        Redial = true,
        TimeoutMs = 10000,
        DialTimeoutMs = 8000,
        Setup = () => ExMessage.FrameSetup(),
        Heartbeat = () => ExMessage.FrameCount(),
    };

    /// <summary>扩展行情池逐 slot 快照（诊断用，不触发拨号）。</summary>
    public object ExStatus()
    {
        var slots = new List<object>();
        for (int i = 0; i < _exPool.Length; i++)
        {
            var conn = _exPool[i];
            slots.Add(new
            {
                slot = i,
                connected = conn?.Connected ?? false,
                alive = conn is not null && conn.Connection.IsAlive(),
                key = conn?.Key,
            });
        }
        var wait = _exProbeCooldownUtc - DateTime.UtcNow;
        return new
        {
            pool_size = ExPoolSize,
            in_use = Volatile.Read(ref _exInUse),
            peak = Volatile.Read(ref _exPeak),
            good_hosts = _exGoodHosts,
            probing = _exProbeGate.CurrentCount == 0,
            cooldown_sec = wait > TimeSpan.Zero ? Math.Ceiling(wait.TotalSeconds) : 0,
            last_error = _exLastError,
            slots,
        };
    }

    /// <summary>
    /// 取扩展行情池 slot 连接；不健康则重建（双检 + per-slot 拨号锁，与主池一致）。
    /// </summary>
    private async Task<ExConn> GetExConnAsync(int index, CancellationToken ct)
    {
        var conn = _exPool[index];
        if (conn != null && conn.Connected && conn.Connection.IsAlive())
        {
            return conn;
        }
        var initGate = _exInitGates[index];
        await initGate.WaitAsync(ct);
        try
        {
            conn = _exPool[index];
            if (conn != null && conn.Connected && conn.Connection.IsAlive())
            {
                return conn;
            }
            // Socket 级死连接（闲置被服务器踢，Connected 仍为 true）→ 记坏节点并毒化重建
            if (conn != null)
            {
                if (conn.Key != null) _exBadExHosts[conn.Key] = DateTime.UtcNow;
                _logger.LogWarning("扩展行情连接[{Index}]活性检查失败，强制重建: {Key}", index, conn.Key);
                try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
                conn = null;
                _exPool[index] = null;
            }
            conn = await ProbeExConnAsync(ct);
            conn.Disconnected += key => _logger.LogWarning("扩展行情连接[{Index}]断开: {Key}", index, key);
            conn.Reconnected += key => _logger.LogInformation("扩展行情连接[{Index}]已重连: {Key}", index, key);
            _exPool[index] = conn;
            return conn;
        }
        finally
        {
            initGate.Release();
        }
    }

    /// <summary>
    /// 探测式建连（单飞限流）。缓存命中节点优先（拨号秒级），失败清缓存回退全量探测；
    /// 全量探测失败进 60s 冷却防打爆免费主站。探测验证用 markets 帧（目录级节点
    /// 只应答 setup/count，markets/quote 一律 RST，区分度最佳）。
    /// </summary>
    private async Task<ExConn> ProbeExConnAsync(CancellationToken ct)
    {
        await _exProbeGate.WaitAsync(ct);
        try
        {
            var cached = _exGoodHosts;
            if (cached is { Length: > 0 })
            {
                try
                {
                    return await DialExProbeAsync(cached, ct, cooldownOnFail: false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 缓存节点失效（饱和/被踢）：清缓存，本轮直接走全量探测兜底
                    _exGoodHosts = null;
                }
            }
            return await DialExProbeAsync(Hosts.Ex, ct, cooldownOnFail: true);
        }
        finally
        {
            _exProbeGate.Release();
        }
    }

    private async Task<ExConn> DialExProbeAsync(string[] hosts, CancellationToken ct, bool cooldownOnFail)
    {
        if (cooldownOnFail)
        {
            var wait = _exProbeCooldownUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                throw new IOException(
                    $"扩展行情无可用节点(探测冷却中 {Math.Ceiling(wait.TotalSeconds)}s): {_exLastError}");
            }
        }
        // 可取消超时 + 迟到连接回收（主池 2026-12-02 连接数泄露教训：外层超时抛弃
        // Task 后底层拨号仍在跑，建成的连接无人引用 → 孤儿 socket 永不释放）。
        using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dialCts.CancelAfter(TimeSpan.FromSeconds(45));
        var dialTask = ExConn.DialProbeAsync(hosts, ExDialOptions(), probeTimeoutMs: 3000, dialCts.Token);
        try
        {
            var conn = await dialTask;
            if (conn.Key != null)
            {
                // 命中节点置前缓存（去重，最多 4 台）供后续槽快速拨号
                _exGoodHosts = new[] { conn.Key }
                    .Concat((_exGoodHosts ?? Array.Empty<string>()).Where(h => h != conn.Key))
                    .Take(4).ToArray();
                _exProbeCooldownUtc = DateTime.MinValue;
                _exLastError = null;
            }
            return conn;
        }
        catch (Exception e)
        {
            // 兜底: 取消信号到达前已建成/正在建成的连接必须销毁, 否则孤儿连接泄露
            _ = dialTask.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    try { t.Result.Dispose(); } catch { /* 忽略回收异常 */ }
                }
            }, TaskContinuationOptions.ExecuteSynchronously);
            if (cooldownOnFail)
            {
                _exLastError = e.Message;
                _exProbeCooldownUtc = DateTime.UtcNow.AddSeconds(60);
                _logger.LogWarning("扩展行情探测失败(60s 后重试): {Msg}", e.Message);
            }
            throw;
        }
    }

    /// <summary>扩展行情节点冷却表（半开连接特征: TCP 可建但服务无响应）。</summary>
    private readonly ConcurrentDictionary<string, DateTime> _exBadExHosts = new();

    /// <summary>
    /// 毒化扩展行情池 slot：只摘除"仍是该槽当前连接"的那一个（与主池 PoisonConnection
    /// 同口径），防止把重建后的新连接从槽里摘掉变成孤儿。
    /// </summary>
    private void PoisonExConnection(int slot, ExConn conn, Exception e)
    {
        if (conn.Key != null) _exBadExHosts[conn.Key] = DateTime.UtcNow;
        var cur = Interlocked.CompareExchange(ref _exPool[slot], null, conn);
        if (!ReferenceEquals(cur, conn))
        {
            // 槽已换新连接: 只让旧连接失效, 不动槽位
            try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
            return;
        }
        _logger.LogWarning("扩展行情连接[{Slot}]{Reason}，强制重建: {Key}", slot,
            e is TimeoutException ? "请求超时(疑似半开连接)"
            : e is IOException ? "连接被对端断开(节点踢连接)" : "协议失步", conn.Key);
        try { conn.Dispose(); } catch { /* 忽略释放异常 */ }
    }

    /// <summary>
    /// 轮询取扩展行情池连接执行请求；失败毒化重建后重试。
    /// 闸门等待上限 = 2 倍请求超时（主池教训：持有者异常退出没释放时，
    /// 无上限 WaitAsync 会永久阻塞整个 slot）。
    /// </summary>
    private async Task<T> SendExAsync<T>(Func<ExConn, Task<T>> action, CancellationToken ct,
        int timeoutSec = 15, int retries = 2)
    {
        int slot = Interlocked.Increment(ref _exRr) % ExPoolSize;
        for (int attempt = 0; ; attempt++)
        {
            var conn = await GetExConnAsync(slot, ct);
            if (!await _exGates[slot].WaitAsync(TimeSpan.FromSeconds(Math.Max(5, timeoutSec * 2)), ct))
            {
                throw new TimeoutException($"扩展行情池 slot {slot} 闸门等待超时(池阻塞)");
            }
            var v = Interlocked.Increment(ref _exInUse);
            UpdatePeak(ref _exPeak, v);
            try
            {
                return await action(conn).WaitAsync(TimeSpan.FromSeconds(timeoutSec), ct);
            }
            catch (Exception e) when (attempt < retries && !ct.IsCancellationRequested)
            {
                _logger.LogError(e, "扩展行情请求失败（第 {Attempt} 次），slot {Slot}，等待重连后重试",
                    attempt + 1, slot);
                if (e is InvalidDataException or TimeoutException or IOException)
                {
                    PoisonExConnection(slot, conn, e);
                }
                await Task.Delay(1000, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _exInUse);
                _exGates[slot].Release();
            }
        }
    }

    public Task<object> GetExMarketsAsync(CancellationToken ct) =>
        SendExAsync<object>(async ex =>
        {
            var markets = await ex.GetMarketsAsync(ct);
            return new { count = markets.Count, markets = markets.Select(m => new { m.Market, m.Category, m.Name, m.ShortName }) };
        }, ct);

    public Task<object> GetExInstrumentsAsync(byte market, uint start, ushort count, CancellationToken ct) =>
        SendExAsync<object>(async ex =>
        {
            var list = await ex.GetInstrumentsAsync(start, count, ct);
            var filtered = market == 0 ? list : list.Where(i => i.Market == market).ToList();
            return new { count = filtered.Count, instruments = filtered.Select(i => new { i.Category, i.Market, i.Code, i.Name, i.Desc }) };
        }, ct);

    public Task<object> GetExQuoteAsync(byte market, string code, CancellationToken ct) =>
        SendExAsync<object>(async ex => await ex.GetQuoteAsync(market, code, ct), ct);

    public Task<object> GetExBarsAsync(byte category, byte market, string code,
        ushort start, ushort count, CancellationToken ct) =>
        SendExAsync<object>(async ex => await ex.GetBarsAsync(category, market, code, start, count, ct), ct);

    public Task<object> GetExMinuteAsync(byte market, string code, CancellationToken ct) =>
        SendExAsync<object>(async ex => await ex.GetMinuteAsync(market, code, ct), ct);

    public Task<object> GetExTradeAsync(byte market, string code, CancellationToken ct) =>
        SendExAsync<object>(async ex => await ex.GetTradeAsync(market, code, 0, 1800, ct), ct);

    /// <summary>
    /// 标的形态校验: 代码段必须是 6 位数字(可带 .SH/.SZ/.BJ 后缀)。
    /// 畸形值(如空代码 ".SZ"、纯后缀)会让协议层把空代码按前缀规则推断成 US
    /// 市场并抛 "暂不支持市场: US" —— 2026-12-02 实测单日 1343 次，全部来自
    /// 上游传入的畸形 symbol。
    /// </summary>
    private static bool IsValidSymbol(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return false;
        var code = symbol.Split('.')[0].Trim();
        return code.Length == 6 && code.All(char.IsDigit);
    }

    /// <summary>
    /// 解析 "600000.SH" → 规范化完整形态。Code 返回<b>带市场信息的完整代码</b>
    /// （点后缀形态原样保留 "000001.SH"；裸代码返回 AddPrefix 规范形态 "sz000001"）。
    /// 历史教训: 曾返回裸 6 位, 下游协议层 Quote/分时/K 线帧内 ParseInstrument 对
    /// 裸代码按前缀规则推断市场(00→SZ) — 00 开头的沪市指数(上证/科创综指/沪深300)
    /// 全部错位成深市同码证券(上证指数返回平安银行)。协议层 ParseInstrument 对
    /// 前缀/点后缀形态均正确解析, 故 Code 一律携带市场信息。
    /// </summary>
    private static (string Code, Exchange Exchange) ParseSymbol(string symbol)
    {
        var parts = symbol.Split('.');
        if (parts.Length == 2)
        {
            if (parts[0].Length == 0 || !parts[0].All(char.IsDigit))
            {
                throw new FormatException($"非法标的代码: '{symbol}'");
            }
            var ex = parts[1].ToUpperInvariant() switch
            {
                "SH" => Exchange.SH,
                "SZ" => Exchange.SZ,
                "BJ" => Exchange.BJ,
                _ => throw new FormatException($"不支持的市场: {parts[1]}"),
            };
            return (symbol, ex);
        }
        // 无后缀：自动识别, 并返回带前缀的规范形态(避免下游再次推断)
        var i = Market.ParseInstrument(symbol);
        return (Market.AddPrefix(i.Code), i.Exchange);
    }

    public void Dispose()
    {
        foreach (var conn in _pool)
        {
            conn?.Dispose();
        }
        foreach (var g in _gates)
        {
            g.Dispose();
        }
        foreach (var g in _initGates)
        {
            g.Dispose();
        }
        // 扩展行情池: 连接 + 闸门全部释放, 防停机后 socket 残留
        foreach (var conn in _exPool)
        {
            try { conn?.Dispose(); } catch { /* 忽略释放异常 */ }
        }
        foreach (var g in _exGates)
        {
            g.Dispose();
        }
        foreach (var g in _exInitGates)
        {
            g.Dispose();
        }
        _exProbeGate.Dispose();
    }
}
