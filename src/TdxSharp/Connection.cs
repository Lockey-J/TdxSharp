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

    /// <summary>当前连接地址</summary>
    public string? Key { get; private set; }

    /// <summary>拨号候选地址列表（重连时轮换起始，避免反复撞已故障节点）</summary>
    private string[]? _addrs;
    private int _startOffset;

    /// <summary>是否已连接</summary>
    public bool Connected => Interlocked.CompareExchange(ref _state, 0, 0) == 1;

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
            _client = tcp;
            _stream = tcp.GetStream();
            Key = addr;
            Interlocked.Exchange(ref _state, 1);
            // 竞态兜底: 赋值瞬间被 Dispose 抢先时立即关闭, 不留孤儿
            if (_lifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException();
            }

            // 握手：连接成功后立即发送 setup 帧（持有写锁，完成后才允许业务帧）
            if (_options.Setup != null)
            {
                await WriteAsync(_options.Setup().ToBytes(), ct);
                // 等待握手响应（不关联等待者，读取循环会解码并丢弃）
            }

            // 启动读取循环与心跳
            _readLoop = Task.Run(() => ReadLoopAsync(_lifetime.Token), _lifetime.Token);
            StartHeartbeat();
        }
        catch
        {
            tcp.Dispose();
            _client = null;
            _stream = null;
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
                    await _stream!.WriteAsync(_options.Heartbeat().ToBytes(),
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
            await _writeLock.WaitAsync(timeoutCts.Token);
            try
            {
                await _stream!.WriteAsync(bytes, timeoutCts.Token);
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
    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new MemoryStream();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var raw = await Response.ReadFromAsync(_stream!, ct);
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
        OnDisconnected();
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
    private void OnDisconnected()
    {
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
        if (_options.Redial && !_lifetime.IsCancellationRequested && Key != null)
        {
            Interlocked.Exchange(ref _state, 2);
            _ = ReconnectAsync();
        }
    }

    /// <summary>后台重连（对应 Go SetRedial）：按完整候选列表遍历，不再钉死单一地址</summary>
    private async Task ReconnectAsync()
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

    /// <summary>写原始字节（供握手等直接使用）</summary>
    private async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream!.WriteAsync(data, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>关闭连接，取消重连（对应 Go Close）</summary>
    public void Dispose()
    {
        _lifetime.Cancel();
        _heartbeatTimer?.Dispose();
        Interlocked.Exchange(ref _state, 0);
        _client?.Dispose();
        _client = null;
        _stream = null;
        _writeLock.Dispose();
    }
}
