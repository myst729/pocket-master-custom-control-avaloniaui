// 会话层：串口收发 + 请求/响应配对 + 心跳 + 命令封装。
// 从 native/src/session.rs 与 web/src/client.js 移植；所有 UI 回调都派发到 UI 线程。
using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace PocketAvalon;

internal sealed class Session
{
    private readonly Action<string, LogClass> _onLog;
    private readonly Action<string, string> _onStatus;
    private readonly Action<bool> _onConnected;

    private SerialPort? _port;
    private CancellationTokenSource? _readCts;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly LineReader _reader = new();
    private readonly object _pendingLock = new();
    private Pending? _pending;
    private bool _connected;
    private CancellationTokenSource? _heartCts;
    // 握手期固件日志缓冲：打开串口触发 ESP32 复位，启动日志必然早于 ping 校验通过的"已连接"。
    // 探测期暂存，校验通过后按到达顺序冲刷；探测失败直接丢弃（对齐网页版 handshakeLines）。
    private bool _bufferingHandshake;
    private readonly List<string> _handshakeLines = new();

    private sealed class Pending
    {
        public required string Cmd { get; init; }
        public required TaskCompletionSource<JsonDocument> Tcs { get; init; }
        public bool Quiet { get; init; }
        public CancellationTokenRegistration Ctr;
    }

    public bool Connected => _connected;

    // 连接时从 ping 响应读到的固件详细日志开关，供 UI 同步按钮状态（对齐网页版 markConnected）。
    public bool Verbose { get; private set; }

    public Session(Action<string, LogClass> onLog, Action<string, string> onStatus, Action<bool> onConnected)
    {
        _onLog = onLog;
        _onStatus = onStatus;
        _onConnected = onConnected;
    }

    // ---------- 连接 / 断开 ----------

    public async Task<bool> ConnectAsync(string portName)
    {
        try
        {
            var p = new SerialPort(portName, Proto.Baud, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 30,
                WriteTimeout = 1000,
                DtrEnable = false,
                RtsEnable = false,
                Encoding = Encoding.UTF8,
            };
            p.Open();
            _port = p;
            _decoder.Reset();
            _reader.Reset();
            Log("已打开设备串口", LogClass.Info);
            Status("#f0b429", "正在连接设备…");

            // 关键时序（native 实机验证）：DTR 全程低，RTS 高 → 80ms → 低。
            await Task.Delay(250);
            p.RtsEnable = true;
            await Task.Delay(80);
            p.RtsEnable = false;
            Log("复位脉冲完成", LogClass.Info);

            _connected = true;
            _readCts = new CancellationTokenSource();
            _handshakeLines.Clear();
            _bufferingHandshake = true; // 探测期暂存固件启动日志，成功后冲刷、失败丢弃
            _ = Task.Run(() => ReadLoop(_readCts!.Token));

            // ping 探测：最多 2 次，确认是本产品固件；两次之间留 250ms 重试间隔
            // （对齐 PING_RETRY_MS，避开刚打开端口的固件启动窗口）。
            for (int i = 0; i < 2; i++)
            {
                var res = await RequestAsync("{\"cmd\":\"ping\"}", "ping", 1500, quiet: true);
                if (res is not null && Resp.IsTarget(res.RootElement))
                {
                    var ver = res.RootElement.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                    Verbose = res.RootElement.TryGetProperty("verbose", out var vb) && vb.ValueKind == JsonValueKind.True;
                    StatusOk();
                    Log(string.IsNullOrEmpty(ver)
                        ? "已校验设备标识"
                        : $"已校验设备标识 · 固件 {ver}", LogClass.Ok);
                    // 校验通过后再冲刷握手期暂存的固件日志，呈现顺序：连接 → 校验 → 固件信息。
                    FlushHandshakeLog();
                    _ = StartHeartbeat();
                    Ui(() => _onConnected(true));
                    return true;
                }
                res?.Dispose();
                if (i == 0) await Task.Delay(250);
            }
            // 探测失败：丢弃暂存日志，下一轮重新收集。
            _bufferingHandshake = false;
            lock (_handshakeLines) _handshakeLines.Clear();
            Log("设备未回应正确的 ping，可能不是目标固件", LogClass.Err);
            DisconnectCore("设备无响应");
            return false;
        }
        catch (Exception ex)
        {
            _bufferingHandshake = false;
            lock (_handshakeLines) _handshakeLines.Clear();
            Log($"连接失败：{ex.Message}", LogClass.Err);
            DisconnectCore("连接失败");
            return false;
        }
    }

    public void Disconnect(string reason = "已断开") => DisconnectCore(reason);

    private void DisconnectCore(string reason)
    {
        _heartCts?.Cancel();
        _readCts?.Cancel();
        try { _port?.Close(); } catch { }
        _port = null;
        lock (_pendingLock)
        {
            _pending?.Tcs.TrySetCanceled();
            _pending?.Ctr.Dispose();
            _pending = null;
        }
        if (_connected)
        {
            _connected = false;
            Ui(() => _onConnected(false));
        }
        Status("#8b93a1", reason);
    }

    // ---------- 读循环 ----------

    private void ReadLoop(CancellationToken token)
    {
        var buf = new byte[4096];
        while (!token.IsCancellationRequested && _port?.IsOpen == true)
        {
            try
            {
                int n = _port.Read(buf, 0, buf.Length);
                if (n <= 0) continue;
                // Decoder 跨块保留不完整中文尾字节，避免逐块 from_utf8_lossy 的乱码。
                var chars = new char[Encoding.UTF8.GetMaxCharCount(n)];
                int count = _decoder.GetChars(buf, 0, n, chars, 0, flush: false);
                foreach (var line in _reader.Push(new string(chars, 0, count)))
                    HandleLine(line);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) Log($"读取错误：{ex.Message}", LogClass.Err);
                break;
            }
        }
    }

    private void HandleLine(string line)
    {
        var doc = Resp.Parse(line);
        Pending? hit = null;
        if (doc is not null)
        {
            lock (_pendingLock)
            {
                if (_pending is not null)
                {
                    hit = _pending;
                    _pending = null;
                    hit.Ctr.Dispose();
                }
            }
        }

        if (hit is not null)
        {
            LogResponse(line, doc, hit.Quiet);
            hit.Tcs.TrySetResult(doc!);
        }
        else if (_bufferingHandshake && doc is null)
        {
            // 探测期的纯文本固件日志先暂存，校验通过后再按序冲刷。
            lock (_handshakeLines) _handshakeLines.Add(line);
        }
        else
        {
            LogResponse(line, doc);
        }
    }

    private void FlushHandshakeLog()
    {
        _bufferingHandshake = false;
        string[] lines;
        lock (_handshakeLines) { lines = _handshakeLines.ToArray(); _handshakeLines.Clear(); }
        foreach (var line in lines) Log(line, LogClassifier.Classify(line));
    }

    // help 回包的 text 是转义过的多行文本（\n / \"），整行回显会挤成一条且满是转义符。
    // 对齐网页版：解析出 text 单独打印成可读多行；其余协议行原样回显。
    private void LogResponse(string line, JsonDocument? doc, bool quiet = false)
    {
        if (quiet) return;
        if (doc is not null
            && doc.RootElement.TryGetProperty("cmd", out var cmdEl)
            && cmdEl.ValueKind == JsonValueKind.String && cmdEl.GetString() == "help"
            && doc.RootElement.TryGetProperty("text", out var textEl)
            && textEl.ValueKind == JsonValueKind.String)
        {
            Log("← help", LogClass.Rx);
            Log(textEl.GetString()!, LogClass.Rx);
        }
        else
        {
            Log(line, LogClassifier.Classify(line));
        }
    }

    // ---------- 请求 / 响应 ----------

    public async Task<JsonDocument?> RequestAsync(string json, string cmd, int timeoutMs = 1500, bool quiet = false)
    {
        if (_port?.IsOpen != true) return null;
        var tcs = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(timeoutMs);
        var pending = new Pending { Cmd = cmd, Tcs = tcs, Quiet = quiet };
        lock (_pendingLock)
        {
            // 上一请求还没回来就超时处理掉，避免悬挂。
            _pending?.Tcs.TrySetCanceled();
            _pending?.Ctr.Dispose();
            pending.Ctr = cts.Token.Register(() =>
            {
                lock (_pendingLock)
                {
                    if (ReferenceEquals(_pending, pending)) _pending = null;
                }
                tcs.TrySetCanceled();
            });
            _pending = pending;
        }
        try
        {
            await Task.Run(() => _port!.Write(json + "\n"));
            if (!quiet) Log($"→ {cmd}", LogClass.Info);
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            if (!quiet) Log($"← {cmd} 超时", LogClass.Err);
            return null;
        }
        catch (Exception ex)
        {
            Log($"写入失败：{ex.Message}", LogClass.Err);
            return null;
        }
    }

    // ---------- 心跳 ----------

    private async Task StartHeartbeat()
    {
        _heartCts = new CancellationTokenSource();
        var token = _heartCts.Token;
        int fails = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(2000, token);
                // 对齐网页版/native：有命令在途时跳过本次心跳，避免抢占唯一的 pending 槽位。
                lock (_pendingLock)
                {
                    if (_pending is not null) continue;
                }
                var res = await RequestAsync("{\"cmd\":\"ping\"}", "ping", 1200, quiet: true);
                if (res is not null && Resp.IsTarget(res.RootElement)) fails = 0;
                else if (++fails >= 2)
                {
                    Log("心跳连续失败，设备已离线", LogClass.Err);
                    DisconnectCore("设备已离线");
                    break;
                }
                res?.Dispose();
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------- 高层命令 ----------

    public async Task<List<KeyConfig>?> GetKeysAsync()
    {
        var res = await RequestAsync("{\"cmd\":\"get\"}", "get");
        if (res is null) return null;
        using (res)
        {
            if (!res.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            return Resp.ParseKeys(res.RootElement);
        }
    }

    public async Task<List<KeyConfig>?> SetKeyAsync(KeyConfig key)
    {
        var json = $"{{\"cmd\":\"set\",\"key\":{key.Key},\"cc\":{key.Cc},\"value\":{key.Value},\"channel\":{key.Channel}}}";
        var res = await RequestAsync(json, $"set KEY{key.Key}");
        if (res is null) return null;
        using (res)
        {
            if (!res.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            return Resp.ParseKeys(res.RootElement);
        }
    }

    public async Task<List<KeyConfig>?> ResetAsync()
    {
        var res = await RequestAsync("{\"cmd\":\"reset\"}", "reset");
        if (res is null) return null;
        using (res)
        {
            if (!res.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            return Resp.ParseKeys(res.RootElement);
        }
    }

    public async Task<bool> ReloadAsync()
    {
        var res = await RequestAsync("{\"cmd\":\"reload\"}", "reload", 3000);
        if (res is null) return false;
        using (res) return res.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
    }

    public async Task<bool> ForgetAsync()
    {
        var res = await RequestAsync("{\"cmd\":\"forget\"}", "forget", 3000);
        if (res is null) return false;
        using (res) return res.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
    }

    public async Task<bool?> SetVerboseAsync(bool on)
    {
        var res = await RequestAsync($"{{\"cmd\":\"verbose\",\"on\":{(on ? "true" : "false")}}}", "verbose");
        if (res is null) return null;
        using (res)
        {
            if (!res.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            return res.RootElement.TryGetProperty("on", out var v) && v.ValueKind == JsonValueKind.True;
        }
    }

    // 命令框底层入口，对齐网页版 send() 的入参语义：
    //   "help"                    → {"cmd":"help"}
    //   "verbose", "{\"on\":true}" → 合并成完整请求
    //   "{\"cmd\":\"set\",...}"    → 原样发送
    // sleep 成功后的暂停扫描由 UI 层处理（需同步自动连接循环的状态）。
    public Task<JsonDocument?> SendAsync(string input, string? extraJson = null, int timeoutMs = 1500)
    {
        var text = input.Trim();
        JsonObject req;
        if (text.StartsWith('{'))
        {
            req = JsonNode.Parse(text)?.AsObject()
                  ?? throw new JsonException("请求必须是 JSON 对象");
        }
        else
        {
            req = new JsonObject { ["cmd"] = text };
            if (!string.IsNullOrWhiteSpace(extraJson))
            {
                var extra = JsonNode.Parse(extraJson)?.AsObject()
                            ?? throw new JsonException("附加字段必须是 JSON 对象");
                foreach (var kv in extra) req[kv.Key] = kv.Value?.DeepClone();
            }
        }
        if (!req.TryGetPropertyValue("cmd", out var node) || node is not JsonValue value ||
            value.GetValueKind() != JsonValueKind.String)
            throw new JsonException("请求必须包含字符串 \"cmd\" 字段");
        return RequestAsync(req.ToJsonString(), value.GetValue<string>() ?? "", timeoutMs);
    }

    // ---------- UI 回调帮助 ----------

    private void Log(string text, LogClass cls) => Ui(() => _onLog(text, cls));
    private void Status(string color, string text) => Ui(() => _onStatus(color, text));
    private void StatusOk()
    {
        Ui(() => _onStatus("#35c07a", "设备已连接"));
    }
    private static void Ui(Action a) => Dispatcher.UIThread.Post(a);
}
