using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;

namespace TdxSharp;

/// <summary>连接配置选项</summary>
public class ConnectionOptions
{
    /// <summary>请求超时（毫秒），默认 8000</summary>
    public int TimeoutMs { get; set; } = 8000;

    /// <summary>断线自动重连，默认 true</summary>
    public bool Redial { get; set; } = true;

    /// <summary>心跳间隔（毫秒），默认 15 秒</summary>
    public int HeartbeatMs { get; set; } = 15000;

    /// <summary>连接/握手超时（毫秒），默认 30000（对应 Go DefaultDialTimeout）</summary>
    public int DialTimeoutMs { get; set; } = 30000;

    /// <summary>初始握手帧（连接成功后立即发送）</summary>
    public Func<Frame>? Setup { get; set; }

    /// <summary>心跳帧</summary>
    public Func<Frame>? Heartbeat { get; set; }
}

/// <summary>
/// 通达信 TCP 连接核心（对应 Go: conn.go）。
/// 负责：拨号、握手、心跳、帧收发、消息 ID 与响应关联、断线重连。
/// 业务编解码由 StConn 等具体协议连接提供。
/// </summary>
public class TdxConnection : IDisposable
{
    private TcpClient? _client;
    private NetworkStream? _stream;
    private readonly ConnectionOptions _options;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<object>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private int _msgId;
    private Task? _readLoop;
    private Timer? _heartbeatTimer;
    private long _state; // 0=closed 1=connected 2=reconnecting

    /// <summary>
    /// 连接代际：每次成功建连 +1。读循环携带自己的代际号，退出时仅当仍是
    /// 当前代际才有权清理连接状态 —— 旧代际的读循环(被新连接取代后才退出)
    /// 若也去清理，会关掉刚建成的新 socket 并触发并发重连，形成
    /// "建连→覆盖→旧循环清理→再重建" 的往复，被覆盖的 socket 无人关闭
    /// (2026-12-02 连接数爆增至 2214 的根因)。
    /// </summary>
    private int _gen;

    /// <summary>重连单飞标志：保证同一时刻只有一个 ReconnectAsync 在拨号</summary>
    private int _reconnecting;

    /// <summary>当前连接地址</summary>
    public string? Key { get; private set; }

    /// <summary>拨号候选地址列表（重连时轮换起始，避免反复撞已故障节点）</summary>
    private string[]? _addrs;
    private int _startOffset;

    /// <summary>
    /// 是否已连接。除状态位外还要求 stream 非空：断线处理与重连/接管之间存在极小
    /// 竞态窗口（OnDisconnected 已置 state=0 并清 stream，随后接管方写回 state=1），
    /// 只看状态位会出现"Connected=true 但 stream=null"的僵死态 —— 请求永久
    /// 抛"连接已断开"且重连循环因 Connected=true 立即退出，永不恢复。
    /// </summary>
    public bool Connected => Volatile.Read(ref _state) == 1 && _stream != null;

    /// <summary>
    /// Socket 级活性检查（非阻塞）：对端断开(TCP 半开/被服务器踢)时 Connected 仍为
    /// true，Poll(Read) 可读且无积压数据即为死连接。
    /// </summary>
    public bool IsAlive()
    {
        var c = _client;
        if (c == null || !c.Connected) return false;
        try
        {
            var s = c.Client;
            if (s.Poll(0, SelectMode.SelectRead) && s.Available == 0) return false;
            if (s.Poll(0, SelectMode.SelectError)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>连接断开事件（重连前触发）</summary>
    public event Action<string?>? Disconnected;

    /// <summary>重连成功事件</summary>
    public event Action<string?>? Reconnected;

    public TdxConnection(ConnectionOptions? options = null)
    {
        _options = options ?? new ConnectionOptions();
    }

    /// <summary>更新断线重连候选地址列表（探测建连命名单节点后恢复全量候选用）。</summary>
    public void SetDialHosts(string[] addrs) => _addrs = addrs;

    /// <summary>
    /// 连接到指定地址并完成握手（对应 Go dialWith 的 OnConnected）。
    /// 多地址时按顺序遍历直到成功（对应 Go NewRangeDial）。
    /// </summary>
    public async Task ConnectAsync(string[] addrs, CancellationToken ct = default)
    {
        _addrs = addrs;
        Exception? last = null;
        using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dialCts.CancelAfter(_options.DialTimeoutMs);
        var n = addrs.Length;
        for (int i = 0; i < n; i++)
        {
            // 从记忆的偏移开始轮换（上次成功的地址下次排后，分散负载）
            var addr = addrs[(i + _startOffset) % n];
            try
            {
                await ConnectOneAsync(addr, dialCts.Token);
                // 记下次起始：本次成功地址排到最后，让后续连接优先选别的服务器
                _startOffset = (i + _startOffset + 1) % n;
                return;
            }
            catch (Exception e) when (e is SocketException or IOException or
                OperationCanceledException or ObjectDisposedException)
            {
                last = e;
            }
        }
        throw new AggregateException("全部服务器连接失败", last ?? new Exception("无可用地址"));
    }

    private async Task ConnectOneAsync(string addr, CancellationToken ct)
    {
        var parts = addr.Split(':');
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
            // 拨号等待期间上层可能已放弃(Dispose 或取消): 立刻关闭 socket 并抛出。
            // 漏掉这道守卫会产生"连接建成但无人引用"的孤儿 —— 心跳定时器仍会
            // 持续保活它, socket 永不超时(2026-12-02 连接数爆炸根因之一)。
            if (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            tcp.ReceiveTimeout = _options.TimeoutMs;
            tcp.SendTimeout = _options.TimeoutMs;

            // 接管式覆盖：旧 client 必须显式关闭。直接 `_client = tcp` 会让旧 socket
            // 失去唯一引用但句柄仍打开（无心跳、无读循环、永不超时），实测累积
            // 2000+ 条 ESTAB 空连接(Recv-Q/Send-Q 全 0, bytes_sent 仅握手帧)。
            var old = Interlocked.Exchange(ref _client, tcp);
            var stream = tcp.GetStream();
            _stream = stream;
            Key = addr;
            // 代际 +1：作废所有在途读循环的清理权
            var gen = Interlocked.Increment(ref _gen);
            Interlocked.Exchange(ref _state, 1);
            if (old != null && !ReferenceEquals(old, tcp))
            {
                try { old.Dispose(); } catch { /* 忽略旧连接释放异常 */ }
            }
            // 竞态兜底: 赋值瞬间被 Dispose 抢先时立即关闭, 不留孤儿
            if (_lifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException();
            }

            // 启动读取循环（读循环绑定本次 stream 快照与代际号）
            _readLoop = Task.Run(() => ReadLoopAsync(gen, stream, _lifetime.Token), _lifetime.Token);

            // 握手：先发 setup 帧并**等待其应答读走**，再允许业务帧。
            // 扩展行情 DATA 级主站要求 92B 会话包被确认后才应答数据类命令；
            // 旧实现只写不读（注释写"响应忽略"），业务帧发出时服务端仍认为会话
            // 未完成 → 直接 RST（2026-12-03 实测：setup 应答 107B 已在缓冲区，
            // 但 markets/quote 全部 0 字节 + Connection reset）。
            if (_options.Setup != null)
            {
                try
                {
                    await SendFrameAsync(_options.Setup(), null, ct);
                }
                catch (TimeoutException)
                {
                    // 哑节点/目录级主站不回 setup：继续建连，业务帧失败由调用方判定
                }
                catch (IOException)
                {
                    // 会话包被拒（节点不支持该帧）：同上，不阻断建连
                }
            }

            StartHeartbeat();
        }
        catch
        {
            tcp.Dispose();
            // 只在仍持有本次 tcp 时才清空字段，避免把并发建成的新连接抹掉
            if (ReferenceEquals(Interlocked.CompareExchange(ref _client, null, tcp), tcp))
            {
                _stream = null;
            }
            Interlocked.Exchange(ref _state, 0);
            throw;
        }
    }

    /// <summary>启动心跳定时器（对应 Go goHeartbeat）</summary>
    private void StartHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        if (_options.Heartbeat == null || _options.HeartbeatMs <= 0)
        {
            return;
        }
        _heartbeatTimer = new Timer(async _ =>
        {
            if (!Connected)
            {
                return;
            }
            try
            {
                await _writeLock.WaitAsync(_lifetime.Token);
                try
                {
                    // 快照读取: 心跳期间连接可能被接管/关闭, 用字段会写到新连接的流上
                    var stream = _stream;
                    if (stream == null)
                    {
                        return;
                    }
                    await stream.WriteAsync(_options.Heartbeat().ToBytes(),
                        _lifetime.Token);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                // 心跳失败交给读取循环感知断线
            }
        }, null, _options.HeartbeatMs, _options.HeartbeatMs);
    }

    /// <summary>发送数据并等待响应（对应 Go SendFrame/SendFrameContext）</summary>
    public async Task<object?> SendFrameAsync(Frame f, object? cache = null,
        CancellationToken ct = default)
    {
        if (!Connected && !_options.Redial)
        {
            throw new InvalidOperationException("连接未建立");
        }
        f.MsgId = (uint)Interlocked.Increment(ref _msgId);
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (cache != null)
        {
            // 部分解析需要请求时缓存的数据，响应无此类型，按消息 ID 关联
            Cache[f.MsgId] = cache;
        }
        _pending[f.MsgId] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.TimeoutMs);
        try
        {
            var bytes = f.ToBytes();
            try
            {
                await _writeLock.WaitAsync(timeoutCts.Token);
            }
            catch (ObjectDisposedException)
            {
                // 连接已被释放(毒化重建/进程退出): 按断线处理, 让上层重试或重建,
                // 而不是抛一个上层不认识的对象已释放异常。
                throw new IOException("连接已关闭");
            }
            try
            {
                // 连接已断开时 stream 为 null: 抛 IOException 而非 NRE,
                // 让上层能按"节点踢连接"走毒化重建而不是静默失败。
                // 同时主动走一次断线处理: 若 state 仍停在 1(与 stream 不一致),
                // 不触发重连会让连接永久卡死(2026-12-03 扩展行情实测)。
                var stream = _stream;
                if (stream == null)
                {
                    OnDisconnected(Volatile.Read(ref _gen));
                    throw new IOException("连接已断开");
                }
                await stream.WriteAsync(bytes, timeoutCts.Token);
            }
            finally
            {
                _writeLock.Release();
            }
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine($"[conn] 底层请求超时: type=0x{f.Type:X} msgId={f.MsgId} dataLen={f.Data.Length}");
            throw new TimeoutException("请求超时");
        }
        finally
        {
            _pending.TryRemove(f.MsgId, out _);
            Cache.TryRemove(f.MsgId, out _);
        }
    }

    /// <summary>按消息 ID 暂存的请求数据（对应 Go conn.m）</summary>
    private readonly ConcurrentDictionary<uint, object> Cache = new();

    /// <summary>读取循环：分包 → 解码 → 唤醒等待者（对应 Go handleMessage）</summary>
    /// <remarks>
    /// 必须绑定自己的 stream 快照与代际号：共用 <c>_stream</c> 字段会让旧读循环
    /// 读到新连接的流（两个循环抢同一 socket 导致协议失步），退出时也会误清理新连接。
    /// </remarks>
    private async Task ReadLoopAsync(int gen, NetworkStream stream, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var raw = await Response.ReadFromAsync(stream, ct);
                HandleMessage(raw);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                break; // 连接断开
            }
        }
        OnDisconnected(gen);
    }

    /// <summary>处理一帧完整响应字节</summary>
    private void HandleMessage(byte[] payload)
    {
        Response? f = null;
        try
        {
            f = Response.Decode(payload);
        }
        catch
        {
            // 解析失败：帧头里仍有消息 ID，唤醒等待者报错
            if (payload.Length >= 16)
            {
                var key = Endian.ToUInt32(payload.AsSpan(5, 4));
                if (_pending.TryRemove(key, out var tcs))
                {
                    tcs.TrySetException(new InvalidDataException("解析响应帧失败"));
                }
            }
            return;
        }
        if (f.MsgId == 0 || !_pending.TryRemove(f.MsgId, out var waiter))
        {
            return; // 超时或写入失败的请求已清理，忽略迟到响应（如握手、心跳）
        }
        Cache.TryRemove(f.MsgId, out var cache);
        try
        {
            var result = Decode(f, cache);
            waiter.TrySetResult(result!);
        }
        catch (Exception e)
        {
            waiter.TrySetException(e);
        }
    }

    /// <summary>业务解码钩子：由具体协议连接设置，默认返回原始 Response</summary>
    public Func<Response, object?, object?> Decode { get; set; } =
        (resp, _) => resp;

    /// <summary>断线处理：清理等待者，按需重连</summary>
    private void OnDisconnected(int gen)
    {
        // 代际校验：旧读循环(被新连接取代后才退出)不得清理当前连接状态，
        // 否则会把刚建成的新 socket 关掉并触发并发重连，形成建连/覆盖死循环。
        if (gen != Volatile.Read(ref _gen))
        {
            return;
        }
        var prev = Interlocked.Exchange(ref _state, 0);
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(new IOException("连接已断开"));
            }
        }
        _heartbeatTimer?.Dispose();
        _client?.Dispose();
        _client = null;
        _stream = null;
        if (prev == 1)
        {
            Disconnected?.Invoke(Key);
        }
        // 重连单飞：并发触发的多个 OnDisconnected 只允许启动一个重连任务，
        // 否则多个 ConnectOneAsync 并发覆盖 _client 会互相产生孤儿 socket。
        if (_options.Redial && !_lifetime.IsCancellationRequested && Key != null
            && Interlocked.CompareExchange(ref _reconnecting, 1, 0) == 0)
        {
            Interlocked.Exchange(ref _state, 2);
            _ = ReconnectAsync();
        }
    }

    /// <summary>后台重连（对应 Go SetRedial）：按完整候选列表遍历，不再钉死单一地址</summary>
    private async Task ReconnectAsync()
    {
        try
        {
            while (_options.Redial && !_lifetime.IsCancellationRequested && !Connected)
            {
                try
                {
                    await Task.Delay(3000, _lifetime.Token);
                    if (_addrs is { Length: > 0 })
                    {
                        await ConnectAsync(_addrs, _lifetime.Token);
                    }
                    else
                    {
                        await ConnectOneAsync(Key!, _lifetime.Token);
                    }
                    Interlocked.Exchange(ref _state, 1);
                    Reconnected?.Invoke(Key);
                    return;
                }
                catch
                {
                    // 继续重试
                }
            }
        }
        finally
        {
            // 释放单飞标志，允许下次断线再次重连
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    /// <summary>写原始字节（供握手等直接使用）</summary>
    private async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        try
        {
            await _writeLock.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            throw new IOException("连接已关闭");
        }
        try
        {
            var stream = _stream ?? throw new IOException("连接已断开");
            await stream.WriteAsync(data, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>关闭连接，取消重连（对应 Go Close）</summary>
    public void Dispose()
    {
        // 代际 +1：作废所有在途读循环的清理权，避免它们退出时反而触发重连
        Interlocked.Increment(ref _gen);
        _lifetime.Cancel();
        _heartbeatTimer?.Dispose();
        Interlocked.Exchange(ref _state, 0);
        // 原子摘除后再关闭：并发 ConnectOneAsync 接管时不会重复/漏关
        var client = Interlocked.Exchange(ref _client, null);
        try { client?.Dispose(); } catch { /* 忽略释放异常 */ }
        _stream = null;
        // 不释放 _writeLock: SemaphoreSlim 未触碰 AvailableWaitHandle 时无内核句柄,
        // 不释放不会泄漏; 而提前释放会让**在途** SendFrameAsync 拿到
        // ObjectDisposedException(Cannot access a disposed object) —— 那不是断线语义,
        // 上层重试路径无法识别。2026-12-02 分笔压测中 256 路并发下触发 359 次。
    }
}
