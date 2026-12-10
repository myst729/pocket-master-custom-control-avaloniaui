using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HAlign = Avalonia.Layout.HorizontalAlignment;
using VAlign = Avalonia.Layout.VerticalAlignment;
using Orient = Avalonia.Layout.Orientation;

namespace PocketAvalon;

public partial class MainWindow : Window
{
    private Session? _session;
    private readonly List<CcItem> _ccTable = Proto.BuildCcTable();
    private readonly List<KeyRowUi> _rows = new();
    private readonly CancellationTokenSource _scanCts = new();
    private bool _busy;
    private bool _connecting;          // 正在探测端口，避免扫描循环重入
    private bool _manualDisconnect;    // 用户主动断开/休眠后暂停自动连接（对齐网页版）
    private HashSet<string>? _portBaseline; // 暂停态端口基线：检测到新端口（重新插拔）自动恢复扫描
    private static readonly TimeSpan PortWatchInterval = TimeSpan.FromMilliseconds(400);
    // 分步上手引导状态：-1 未显示，0..3 当前步骤（对齐网页版 GUIDE_STEPS）。
    private int _guideStep = -1;
    private readonly List<string> _cmdHistory = new();
    private int _cmdHistoryIndex;
    private bool _debugEnabled;        // 命令工具的上位机开关，不发给设备

    public MainWindow()
    {
        InitializeComponent();
        _session = new Session(AppendLog, SetStatus, OnConnectedChanged);

        for (int i = 1; i <= 8; i++)
        {
            var row = new KeyRowUi(i, _ccTable, ScheduleDirtyCheck);
            _rows.Add(row);
            KeyRowsHost.Children.Add(row.Build());
        }

        ConnectButton.Click += OnConnect;
        LogButton.Click += (_, _) =>
        {
            LogCard.IsVisible = !LogCard.IsVisible;
            if (LogCard.IsVisible) LogButton.Classes.Add("active");
            else LogButton.Classes.Remove("active");
        };
        HelpButton.Click += (_, _) =>
        {
            HelpView.ResetToTop(); // 对齐网页版：每次打开手册都从顶部开始
            HelpOverlay.IsVisible = true;
        };
        HelpView.CloseRequested += (_, _) => HelpOverlay.IsVisible = false;
        // 对齐网页版 helpModal 点遮罩关闭（内容区点击不会冒泡到 HelpMask）。
        HelpMask.PointerPressed += (_, _) => HelpOverlay.IsVisible = false;
        // 上手引导：标题旁 ? 重看；上一步/下一步/完成/跳过。
        StartTip.PointerPressed += (_, _) => OpenGuide();
        GuidePrev.Click += (_, _) =>
        {
            if (_guideStep > 0) { _guideStep--; RenderGuide(); }
        };
        GuideNext.Click += (_, _) =>
        {
            var steps = BuildGuideSteps();
            if (_guideStep < steps.Count - 1) { _guideStep++; RenderGuide(); }
            else FinishGuide(true);
        };
        GuideSkip.Click += (_, _) => FinishGuide(true);
        // 确认覆盖层：对齐网页版 HTML 弹窗，取消/确定都落到同一个 TCS
        ConfirmCancel.Click += (_, _) => FinishConfirm(false);
        ConfirmOk.Click += (_, _) => FinishConfirm(true);
        DownloadLink.PointerPressed += (_, _) => OpenUrl(
            "https://github.com/myst729/pocket-master-custom-control/releases/latest");
        TitleLink.PointerPressed += (_, _) => OpenUrl(
            "https://github.com/myst729/pocket-master-custom-control");
        TitleArrow.PointerPressed += (_, _) => OpenUrl(
            "https://github.com/myst729/pocket-master-custom-control");
        TitleLink.PointerEntered += (_, _) => TitleArrow.Foreground = new SolidColorBrush(Color.Parse("#7fb2ff"));
        TitleLink.PointerExited += (_, _) => TitleArrow.Foreground = new SolidColorBrush(Color.Parse("#8b93a1"));
        ReadButton.Click += (s, e) => { _ = OnRead(s, e); };
        SaveButton.Click += (s, e) => { _ = OnSave(s, e); };
        ResetButton.Click += (s, e) => { _ = OnReset(s, e); };
        ForgetButton.Click += (s, e) => { _ = OnForget(s, e); };
        VerboseButton.Click += (s, e) => { _ = OnVerbose(s, e); };
        ClearLogButton.Click += (_, _) => LogText.Inlines!.Clear();
        CmdSendButton.Click += (_, _) => _ = SendCommandAsync();

        BuildNote();
        RefreshButtons(false); // 初始未连接：禁用配置按钮与按键表编辑
        // Esc 关闭浮层：确认框优先（更紧急，与网页版一致），其次手册。
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (ConfirmOverlay.IsVisible) { FinishConfirm(false); e.Handled = true; }
            else if (HelpOverlay.IsVisible) { HelpOverlay.IsVisible = false; e.Handled = true; }
            else if (_guideStep >= 0) { FinishGuide(true); e.Handled = true; }
        };
        Opened += (_, _) => MaybeAutoOpenGuide(); // 布局完成后再弹引导，定位才准确
        Closed += (_, _) => { _scanCts.Cancel(); _session?.Disconnect(); };
        _ = AutoConnectLoopAsync();
    }

    private void BuildNote()
    {
        var col = NoteText.Inlines!;
        col.Add(new Run("可选功能与取值来自 "));
        AddInlineLink(col, "Sonicake Pocket Master", "https://sonicake.net/product/pocket-master/");
        col.Add(new Run(" 用户手册的 MIDI 对照表。"));
        col.Add(new Run("保存后配置立即生效") { FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#e6e8eb")) });
        col.Add(new Run("，无需重启设备。"));
    }

    private static void AddInlineLink(InlineCollection col, string label, string url)
    {
        // InlineUIContainer 内嵌 TextBlock 的行盒比外层 Run 高，基线默认偏高；
        // 用 RenderTransform 下移绘制位置（不影响布局行盒、不会带动外层文字重排）。
        var text = new TextBlock
        {
            Text = label, FontSize = 12, LineHeight = 19,
            RenderTransform = new TranslateTransform(0, 5),
            Foreground = new SolidColorBrush(Color.Parse("#7fb2ff")),
            TextDecorations = TextDecorations.Underline,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        text.PointerPressed += (_, _) => OpenUrl(url);
        col.Add(new InlineUIContainer { Child = text });
    }

    // ---------- 自动连接 ----------
    // 对齐网页版/Electron：启动即自动枚举串口、逐个探测设备标识，连上即停；
    // 未找到时持续重试。用户主动断开后暂停自动连接，直到再次点按钮。

    private async Task AutoConnectLoopAsync()
    {
        var token = _scanCts.Token;
        var started = DateTime.Now;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // 暂停态：不打开任何端口（避免 DTR/RTS 抖动唤醒休眠设备），只定时枚举端口。
                // 检测到新端口（重新插拔产生新端口名）即恢复自动扫描（对齐网页版 startPortWatch）。
                if (_manualDisconnect)
                {
                    await Task.Delay(PortWatchInterval, token);
                    WatchForReplug();
                    continue;
                }
                if (_session!.Connected || _connecting)
                {
                    await Task.Delay(400, token);
                    continue;
                }

                // 超出 10 秒仍未找到，按网页版文案提示“未找到设备”，但继续后台重试。
                var elapsed = (DateTime.Now - started).TotalMilliseconds;
                SetStatus(elapsed < 10000 ? "#f0b429" : "#ff9c9c",
                    elapsed < 10000 ? "正在查找设备…" : "未找到设备");

                _connecting = true;
                try
                {
                    var ports = SerialPort.GetPortNames();
                    foreach (var port in SortPorts(ports))
                    {
                        if (token.IsCancellationRequested || _session.Connected || _manualDisconnect) break;
                        if (await _session.ConnectAsync(port)) { started = DateTime.Now; break; }
                    }
                    // 本轮没连上：探测失败时 Session 会写“设备无响应”，在此纠正为查找文案。
                    if (!_session.Connected && !_manualDisconnect)
                        SetStatus("#f0b429", "正在查找设备…");
                }
                finally { _connecting = false; }

                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException) { }
    }

    // 暂停态下只枚举端口，不打开端口：休眠设备仍插着、端口名不变；重新插拔会产生新端口名。
    // 首次进入暂停态记录基线，之后发现基线之外的新端口即视为重新插入，恢复自动连接。
    private void WatchForReplug()
    {
        var current = new HashSet<string>(SerialPort.GetPortNames());
        if (_portBaseline is null) { _portBaseline = current; return; }
        bool replugged = current.Any(p => !_portBaseline.Contains(p));
        if (!replugged) return;
        _portBaseline = null;
        _manualDisconnect = false;
        AppendLog("检测到设备重新插入，正在连接…", LogClass.Info);
        RefreshButtons(false);
    }

    // 进入暂停态：记录端口基线并标记手动断开，等待重新插拔或手动点连接按钮。
    private void EnterPausedState(string reason)
    {
        _manualDisconnect = true;
        _portBaseline = new HashSet<string>(SerialPort.GetPortNames());
        _session!.Disconnect(reason);
    }

    // 优先尝试高编号串口（板载 CH343P 通常不是 COM1/COM2），与设备标识探测顺序无关。
    private static IEnumerable<string> SortPorts(string[] ports) =>
        ports.OrderByDescending(p =>
        {
            var m = System.Text.RegularExpressions.Regex.Match(p, @"\d+");
            return m.Success && int.TryParse(m.Value, out var n) && n > 4 ? 1 : 0;
        });

    // ---------- 连接按钮 ----------

    private void OnConnect(object? sender, RoutedEventArgs e)
    {
        if (_session!.Connected)
        {
            EnterPausedState("设备已断开");       // 暂停自动连接，避免刚让出的端口立刻被占回
        }
        else
        {
            _manualDisconnect = false;          // 恢复自动连接
            _portBaseline = null;
            AppendLog("正在重新查找设备…", LogClass.Info);
            RefreshButtons(false);             // 查找中禁用连接按钮，对齐网页版
        }
    }

    private void OnConnectedChanged(bool connected)
    {
        RefreshButtons(connected);
        StartTip.IsVisible = !connected; // 未连接时显示重看引导图标（对齐网页版 startTip）
        if (connected)
        {
            // 对齐网页版 markConnected：用 ping 响应里的 verbose 同步详细日志按钮。
            SetVerboseUi(_session!.Verbose);
            // 对齐网页版 markConnected → doGet(true)：连上即自动读取当前按键配置填入表单。
            _ = AutoReadKeysAsync();
        }
        else
        {
            // 对齐网页版 setDisconnected：清空表格内容、复位脏标记与详细日志状态。
            foreach (var r in _rows) r.Blank();
            UpdateDirty();
            SetVerboseUi(false);
        }
    }

    // 连接建立后自动读取一次配置（静默），不改动按钮忙碌态，避免与用户操作抢占。
    private async Task AutoReadKeysAsync()
    {
        if (!_session!.Connected) return;
        var keys = await _session.GetKeysAsync();
        // 读取期间可能已断开，或用户已手动读取/保存，避免覆盖较新的结果。
        if (!_session.Connected || keys is null) return;
        ApplyKeys(keys);
    }

    // ---------- 读取 / 保存 ----------

    private async Task OnRead(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        var keys = await _session!.GetKeysAsync();
        SetBusy(false);
        if (keys is null) { AppendLog("读取配置失败", LogClass.Err); return; }
        ApplyKeys(keys);
        AppendLog("已读取当前配置", LogClass.Info);
    }

    private async Task OnSave(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var changed = _rows.Where(r => r.IsDirty).ToList();
        if (changed.Count == 0) { AppendLog("没有需要保存的修改", LogClass.Info); return; }
        foreach (var r in changed)
        {
            if (r.Cc < 0 || (r.Cc > 127 && r.Cc != Proto.DisabledCc)
                || r.Value < 0 || (r.Value > 127 && r.Value != Proto.CycleValue && r.Value != Proto.ToggleValue))
            {
                AppendLog($"KEY{r.Key} 取值越界，未发送", LogClass.Err);
                return;
            }
        }
        SetBusy(true);
        List<KeyConfig>? latest = null;
        bool allOk = true;
        foreach (var r in changed)
        {
            latest = await _session!.SetKeyAsync(new KeyConfig
            {
                Key = r.Key, Cc = r.Cc, Value = r.Value, Channel = r.Channel,
            });
            if (latest is null) { allOk = false; break; }
        }
        bool reloaded = allOk && await _session!.ReloadAsync();
        SetBusy(false);
        if (!allOk) { AppendLog("保存失败", LogClass.Err); return; }
        if (!reloaded) { AppendLog("即时生效失败（配置已写入，重启后生效）", LogClass.Err); return; }
        if (latest is not null) ApplyKeys(latest);
        AppendLog($"已保存 {changed.Count} 个按键，新配置已立即生效", LogClass.Ok);
    }

    private async Task OnReset(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await Confirm("恢复默认配置",
                "确定要恢复默认的按键配置？该操作会重置设备内已保存的按键功能，新配置将立即生效。", "恢复默认")) return;
        SetBusy(true);
        var keys = await _session!.ResetAsync();
        bool reloadOk = keys is not null && await _session.ReloadAsync();
        SetBusy(false);
        if (keys is null) { AppendLog("恢复默认失败", LogClass.Err); return; }
        ApplyKeys(keys);
        AppendLog(reloadOk ? "已恢复默认配置，新配置已立即生效" : "已恢复默认配置（即时生效失败，重启后仍会生效）",
            reloadOk ? LogClass.Ok : LogClass.Err);
    }

    private async Task OnForget(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await Confirm("清除配对信息",
                "确定要清除配对信息？该操作会删除设备已配对的 Pocket Master 蓝牙地址，设备将自动重启并重新搜索附近的 Pocket Master 蓝牙信号。已保存的按键配置不受影响。", "清除"))
            return;
        SetBusy(true);
        bool ok = await _session!.ForgetAsync();
        if (ok)
        {
            AppendLog("已删除配对地址，设备正在重启…", LogClass.Ok);
            _session.Disconnect("设备正在重启，正在重新查找…");
        }
        else AppendLog("清除配对信息失败", LogClass.Err);
        SetBusy(false);
    }

    private async Task OnVerbose(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        bool cur = VerboseButton.Content?.ToString()?.Contains("开") == true;
        SetBusy(true);
        var res = await _session!.SetVerboseAsync(!cur);
        SetBusy(false);
        if (res is bool on)
        {
            SetVerboseUi(on);
            AppendLog($"扫描详细日志已{(on ? "打开" : "关闭")}", LogClass.Info);
        }
        else AppendLog("详细日志切换失败", LogClass.Err);
    }

    // 对齐网页版 setVerboseState：文字 + active 高亮同步。
    private void SetVerboseUi(bool on)
    {
        VerboseButton.Content = $"详细日志：{(on ? "开" : "关")}";
        if (on) VerboseButton.Classes.Add("active");
        else VerboseButton.Classes.Remove("active");
    }

    // ---------- 日志区命令框 ----------
    // 与网页版一致：命令名 / 命令名 + on/off / JSON 附加字段 / 完整 JSON 请求。
    // 解析后交给 Session.SendAsync，收发原始行由会话层写进日志，这里只补错误提示。

    private static (string Input, string? Extra) ParseCommand(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0) throw new ArgumentException("请输入命令");
        if (text.StartsWith('{')) return (text, null);

        var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0];
        if (!System.Text.RegularExpressions.Regex.IsMatch(cmd, "^[A-Za-z][A-Za-z0-9_-]*$"))
            throw new ArgumentException("无法识别命令，输入 help 查看全部命令");
        if (parts.Length == 1) return (cmd, null);

        var rest = parts[1].Trim();
        if (rest.Equals("on", StringComparison.OrdinalIgnoreCase) || rest.Equals("true", StringComparison.OrdinalIgnoreCase))
            return (cmd, "{\"on\":true}");
        if (rest.Equals("off", StringComparison.OrdinalIgnoreCase) || rest.Equals("false", StringComparison.OrdinalIgnoreCase))
            return (cmd, "{\"on\":false}");
        if (rest.StartsWith('{')) return (cmd, rest);
        throw new ArgumentException("附加参数只支持 on/off 或 JSON 对象");
    }

    // 完整 JSON 写法下 cmd 藏在对象里，取出来用于 debug 开关识别。
    private static string? CommandName(string input)
    {
        if (!input.StartsWith('{')) return input;
        try
        {
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.TryGetProperty("cmd", out var c) ? c.GetString() : null;
        }
        catch { return null; }
    }

    // debug on / debug off 显式指定，debug 单独输入则取反。
    private static bool? ParseOnFlag(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra)) return null;
        try
        {
            using var doc = JsonDocument.Parse(extra);
            if (doc.RootElement.TryGetProperty("on", out var v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
            }
        }
        catch { /* 附加字段不合法时按取反处理 */ }
        return null;
    }

    private async Task SendCommandAsync()
    {
        if (_session is null || !_session.Connected || _busy) return;
        var raw = CmdInput.Text ?? "";
        (string input, string? extra) parsed;
        try { parsed = ParseCommand(raw); }
        catch (Exception ex) { AppendLog(_debugEnabled ? $"命令格式错误：{ex.Message}" : "无效指令", LogClass.Err); return; }

        var line = raw.Trim();
        if (_cmdHistory.Count == 0 || _cmdHistory[^1] != line)
        {
            _cmdHistory.Add(line);
            if (_cmdHistory.Count > 50) _cmdHistory.RemoveAt(0);
        }
        _cmdHistoryIndex = _cmdHistory.Count;
        CmdInput.Text = "";

        // debug 只切上位机开关，不发给设备；未开启前所有界面命令一律拦截。
        var cmdName = CommandName(parsed.input);
        if (string.Equals(cmdName, "debug", StringComparison.OrdinalIgnoreCase))
        {
            _debugEnabled = ParseOnFlag(parsed.extra) ?? !_debugEnabled;
            AppendLog(_debugEnabled ? "命令工具已开启" : "命令工具已关闭", LogClass.Info);
            return;
        }
        if (!_debugEnabled)
        {
            AppendLog("无效指令", LogClass.Err);
            return;
        }

        SetBusy(true);
        try
        {
            var res = await _session.SendAsync(parsed.input, parsed.extra);
            if (res is null)
            {
                AppendLog("命令无响应（超时或未连接）", LogClass.Err);
                return;
            }
            using (res)
            {
                var ok = res.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
                if (!ok)
                {
                    var err = res.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
                    AppendLog($"命令失败：{err ?? "未知错误"}", LogClass.Err);
                }
                else if (parsed.input.Equals("sleep", StringComparison.OrdinalIgnoreCase))
                {
                    // 对齐网页版：回包后进入暂停态，避免扫描端口时 DTR/RTS 抖动唤醒刚休眠的设备；
                    // 同时监听端口变化，重新插拔后自动恢复连接。
                    EnterPausedState("设备已进入休眠，等待重新插拔 USB 或手动连接");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"命令发送失败：{ex.Message}", LogClass.Err);
        }
        finally { SetBusy(false); }
    }

    private void OnCmdKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SendCommandAsync();
            return;
        }
        if (e.Key != Key.Up && e.Key != Key.Down || _cmdHistory.Count == 0) return;
        e.Handled = true;
        if (e.Key == Key.Up && _cmdHistoryIndex > 0) _cmdHistoryIndex--;
        else if (e.Key == Key.Down && _cmdHistoryIndex < _cmdHistory.Count - 1) _cmdHistoryIndex++;
        else if (e.Key == Key.Down) _cmdHistoryIndex = _cmdHistory.Count;
        CmdInput.Text = _cmdHistoryIndex < _cmdHistory.Count ? _cmdHistory[_cmdHistoryIndex] : "";
    }

    // ---------- 按键表 ----------

    private void ApplyKeys(List<KeyConfig> keys)
    {
        for (int i = 0; i < _rows.Count && i < keys.Count; i++)
            _rows[i].SetValue(keys[i].Cc, keys[i].Value, keys[i].Channel);
        UpdateDirty();
    }

    private void ScheduleDirtyCheck() => Dispatcher.UIThread.Post(UpdateDirty);

    private void UpdateDirty()
    {
        int n = 0;
        foreach (var r in _rows)
        {
            bool dirty = r.IsDirty;
            r.SetDirtyVisual(dirty);
            if (dirty) n++;
        }
        // 对齐网页版 refreshDirty 的措辞："N 个按键有未保存修改"。
        DirtyText.Text = n > 0 ? $"{n} 个按键有未保存修改" : "";
    }

    // ---------- 状态 / 日志 ----------

    private void SetStatus(string color, string text) => Dispatcher.UIThread.Post(() =>
    {
        StatusDot.Background = new SolidColorBrush(Color.Parse(color));
        StatusText.Text = text;
    });

    private void AppendLog(string line, LogClass cls)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var col = LogText.Inlines!;
            var ts = DateTime.Now.ToString("HH:mm:ss");
            col.Add(new Run($"[{ts}] ") { Foreground = new SolidColorBrush(Color.Parse("#8b93a1")) });
            col.Add(new Run(line + "\n") { Foreground = new SolidColorBrush(Color.Parse(LogClassifier.ToColor(cls))) });
            // 对齐网页版 MAX_LOG_LINES=300：每个日志由时间戳+内容两个 Run 组成。
            const int max = 300;
            while (col.Count > max * 2) col.RemoveAt(0);
            LogScroll.Offset = new Vector(0, double.MaxValue);
        });
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshButtons(_session?.Connected ?? false);
    }

    private void RefreshButtons(bool connected)
    {
        bool on = !_busy && connected;
        // 对齐网页版 syncConnectionButton：查找中禁用；主动断开/休眠的暂停态可点重连；已连接可断开。
        ConnectButton.IsEnabled = !_busy && (connected || _manualDisconnect);
        ConnectButton.Content = connected ? "断开设备" : "连接设备";
        ReadButton.IsEnabled = on;
        SaveButton.IsEnabled = on;
        ResetButton.IsEnabled = on;
        ForgetButton.IsEnabled = on;
        VerboseButton.IsEnabled = on;
        // 发送期间不禁用输入框，否则正在聚焦的输入框失焦（对齐网页版：此时只禁发送按钮）。
        CmdInput.IsEnabled = connected;
        CmdSendButton.IsEnabled = on;
        // 未连接或忙碌时禁止编辑按键表（对齐网页版 setConfigEnabled）。
        foreach (var r in _rows) r.SetEnabled(on);
    }

    // ---------- 确认框（原窗覆盖层，对齐网页版 HTML 弹窗） ----------

    private TaskCompletionSource<bool>? _confirmTcs;

    private Task<bool> Confirm(string title, string message, string okText)
    {
        ConfirmTitle.Text = title;
        ConfirmMessage.Text = message;
        ConfirmOk.Content = okText;
        ConfirmOverlay.IsVisible = true;
        _confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 对齐网页版 modalOk.focus()：回车默认落在确定按钮
        ConfirmOk.Focus();
        return _confirmTcs.Task;
    }

    private void FinishConfirm(bool result)
    {
        if (_confirmTcs is null) return;   // 防止重复点击/无操作时误触发
        ConfirmOverlay.IsVisible = false;
        var tcs = _confirmTcs;
        _confirmTcs = null;
        tcs.TrySetResult(result);
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    // ---------- 分步上手引导（对齐网页版 GUIDE_STEPS） ----------

    private sealed record GuideStepDef(Func<Control> Target, string Title, string Desc);

    private List<GuideStepDef> BuildGuideSteps() => new()
    {
        new(() => ConnectButton, "连接设备", "连接控制器，首次使用请确认 USB 线已接好。"),
        new(() => ReadButton, "读取配置", "配置工具会从设备读取当前保存的按键功能。"),
        new(() => SaveButton, "保存改动", "调整好每个按键的功能和取值，保存后立刻生效。"),
        new(() => HelpButton, "阅读用户手册", "了解更详细的用法和常见问题的解决办法。"),
    };

    private static string GuideDonePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "pocket-master-custom-control", "guide-done");

    private static bool GuideDone => File.Exists(GuideDonePath);

    private static void MarkGuideDone()
    {
        try
        {
            var dir = Path.GetDirectoryName(GuideDonePath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(GuideDonePath, "1");
        }
        catch { /* 无写权限时忽略，下次仍会弹，不影响功能 */ }
    }

    private void MaybeAutoOpenGuide()
    {
        if (!GuideDone) OpenGuide();
    }

    private void OpenGuide()
    {
        _guideStep = 0;
        GuideOverlay.IsVisible = true;
        RenderGuide();
    }

    // 完成或跳过都写持久化标记（对齐网页版 guideDone()）。
    private void FinishGuide(bool done)
    {
        if (done) MarkGuideDone();
        _guideStep = -1;
        GuideOverlay.IsVisible = false;
    }

    private void RenderGuide()
    {
        var steps = BuildGuideSteps();
        if (_guideStep < 0 || _guideStep >= steps.Count) return;
        var step = steps[_guideStep];
        GuideStep.Text = $"{_guideStep + 1} / {steps.Count}";
        GuideTitle.Text = step.Title;
        GuideDesc.Text = step.Desc;
        GuidePrev.IsEnabled = _guideStep > 0;
        GuideNext.Content = _guideStep == steps.Count - 1 ? "完成" : "下一步";
        PlaceGuide(step.Target());
    }

    // 把高亮圈与卡片摆到目标按钮附近：圈跟随按钮矩形，卡片优先放按钮下方，
    // 空间不够放上方，并夹在窗口范围内（对齐网页版 placeGuide 的定位逻辑）。
    private void PlaceGuide(Control target)
    {
        var pos = target.TranslatePoint(new Point(0, 0), RootGrid);
        if (pos is not Point p) return;
        double w = target.Bounds.Width, h = target.Bounds.Height;
        const double pad = 4;
        double hx = p.X - pad, hy = p.Y - pad, hw = w + pad * 2, hh = h + pad * 2;
        GuideHole.Margin = new Thickness(hx, hy, 0, 0);
        GuideHole.Width = hw;
        GuideHole.Height = hh;

        // 四块遮罩围出高亮洞：上/下横跨整窗，左/右只覆盖洞的纵向范围。
        // 洞内由 GuideHole（全透明背景 + 命中测试）拦截点击，对齐网页版：
        // 高亮的控件看得见但点不动，整个界面只能操作卡片上的上一步/下一步/跳过。
        double vw = RootGrid.Bounds.Width, vh = RootGrid.Bounds.Height;
        GuideMaskTop.Margin = new Thickness(0, 0, 0, 0);
        GuideMaskTop.Width = vw; GuideMaskTop.Height = Math.Max(0, hy);
        GuideMaskBottom.Margin = new Thickness(0, hy + hh, 0, 0);
        GuideMaskBottom.Width = vw; GuideMaskBottom.Height = Math.Max(0, vh - hy - hh);
        GuideMaskLeft.Margin = new Thickness(0, hy, 0, 0);
        GuideMaskLeft.Width = Math.Max(0, hx); GuideMaskLeft.Height = hh;
        GuideMaskRight.Margin = new Thickness(hx + hw, hy, 0, 0);
        GuideMaskRight.Width = Math.Max(0, vw - hx - hw); GuideMaskRight.Height = hh;

        double cardW = 320, cardH = 170;
        double left = p.X + w / 2 - cardW / 2;
        left = Math.Max(8, Math.Min(left, RootGrid.Bounds.Width - cardW - 8));
        double top = p.Y + h + 10;
        if (top + cardH > RootGrid.Bounds.Height - 8) top = p.Y - cardH - 10;
        top = Math.Max(8, top);
        GuideCard.Margin = new Thickness(left, top, 0, 0);
    }
}

/// 单行按键 UI：KEYn + 功能下拉 + 取值控件（下拉/滑块/隐藏），持有设备快照做 dirty 判断。
internal sealed class KeyRowUi
{
    private readonly int _key;
    private readonly List<CcItem> _ccTable;
    private readonly Action _onChanged;
    private readonly ComboBox _ccBox;
    private readonly ComboBox _valueBox;
    private readonly Slider _valueSlider;
    private readonly TextBlock _valueLabel;
    private readonly Grid _rangeHost;   // range 模式：滑块 + 数值标签
    private readonly Grid _valueHost;   // 取值列容器，需让子元素撑满列宽
    private readonly TextBlock _keyLabel; // KEYn 文字：修改后变警示黄（对齐网页版 tr.changed td:first-child）
    private int _devCc = -1, _devValue = -1, _devChannel = 1;
    private bool _setting; // 程序填充时抑制变更回调

    public int Key => _key;
    public int Cc { get; private set; }
    public int Value { get; private set; }
    public int Channel { get; private set; } = 1;
    // 未读取过设备配置（_devCc=-1）时不算修改，对齐网页版 isRowChanged 的 !dev 分支。
    public bool IsDirty => _devCc >= 0 && (Cc != _devCc || Value != _devValue || Channel != _devChannel);

    // 网页版 tr.changed td:first-child 变警示黄；未连接/未读配置时恢复常态色。
    public void SetDirtyVisual(bool dirty) =>
        _keyLabel.Foreground = new SolidColorBrush(Color.Parse(dirty ? "#f0b429" : "#e6e8eb"));

    public KeyRowUi(int key, List<CcItem> ccTable, Action onChanged)
    {
        _key = key;
        _ccTable = ccTable;
        _onChanged = onChanged;

        _ccBox = new ComboBox
        {
            HorizontalAlignment = HAlign.Stretch, FontSize = 13,
            ItemsSource = ccTable.Select(c => c.Label).ToList(),
        };
        _valueBox = new ComboBox { HorizontalAlignment = HAlign.Stretch, FontSize = 13 };
        // 子控件可见性由父容器 _rangeHost 统一控制，这里不能再设 IsVisible=false，
        // 否则 range 模式下父容器显示、滑块/数值仍隐藏，表现为"range 没有取值控件"。
        // 高度给足到能完整放下 thumb（20px 太矮会把圆形 thumb 裁掉一截）。
        // 32px 略小于功能列 ComboBox 高度（~33px），既不撑高整行，也给 thumb 留出上下空间。
        _valueSlider = new Slider
        {
            Minimum = 0, Maximum = 100, HorizontalAlignment = HAlign.Stretch,
            VerticalAlignment = VAlign.Center, Height = 32,
        };
        _valueSlider.Classes.Add("keyRange");
        _valueLabel = new TextBlock
        {
            FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#8b93a1")),
            VerticalAlignment = VAlign.Center, MinWidth = 28,
            TextAlignment = TextAlignment.Right,
        };
        // 原用水平 StackPanel：排列方向上子元素按内容宽度测量，ComboBox 的 Stretch 不生效，
        // 取值控件不会随列宽变化。改用 Grid + "*,Auto"，下拉/滑块占满列，数值标签固定宽度靠右。
        // 同样垂直居中，避免滑块行与其它行高度不一致。
        _rangeHost = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HAlign.Stretch, VerticalAlignment = VAlign.Center,
            IsVisible = false,
        };
        Grid.SetColumn(_valueSlider, 0);
        Grid.SetColumn(_valueLabel, 1);
        _rangeHost.Children.Add(_valueSlider);
        _rangeHost.Children.Add(_valueLabel);

        _valueHost = new Grid { HorizontalAlignment = HAlign.Stretch, VerticalAlignment = VAlign.Center };
        _valueHost.Children.Add(_valueBox);
        _valueHost.Children.Add(_rangeHost);

        _keyLabel = new TextBlock
        {
            Text = $"KEY{_key}", FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#e6e8eb")),
            VerticalAlignment = VAlign.Center,
        };

        _ccBox.SelectionChanged += (_, _) =>
        {
            if (_setting || _ccBox.SelectedIndex < 0 || _ccBox.SelectedIndex >= ccTable.Count) return;
            Cc = ccTable[_ccBox.SelectedIndex].Cc;
            RefreshValueControl();
            _onChanged();
        };
        _valueBox.SelectionChanged += (_, _) =>
        {
            if (_setting || _valueBox.Tag is not List<int> vals) return;
            if (_valueBox.SelectedIndex >= 0 && _valueBox.SelectedIndex < vals.Count)
            {
                Value = vals[_valueBox.SelectedIndex];
                _onChanged();
            }
        };
        _valueSlider.ValueChanged += (_, _) =>
        {
            if (_setting) return;
            Value = (int)Math.Round(_valueSlider.Value);
            _valueLabel.Text = Value.ToString();
            _onChanged();
        };
    }

    public Control Build()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,5*,3*"),
            Margin = new Thickness(0, 2),
        };

        var keyCell = new StackPanel
        {
            Orientation = Orient.Horizontal,
            VerticalAlignment = VAlign.Center,
            Margin = new Thickness(10, 0, 10, 0),
        };
        keyCell.Children.Add(_keyLabel);
        // 左边距放在圆圈外层：若放在问号 TextBlock 上，会把文字挤出 14px 圆，导致 ? 与圆不居中。
        var helpBorder = new Border
        {
            Width = 16, Height = 16,
            CornerRadius = new CornerRadius(8),
            // Avalonia 中无 Background 的 Border 只有边框参与命中测试，Tooltip 只会在正好压到 ? 时触发；
            // 给整圆填充背景色后，整个圆圈范围都能触发悬浮提示。
            Background = new SolidColorBrush(Color.Parse("#1c1f26")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2b3038")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = new Cursor(StandardCursorType.Help),
            Child = new TextBlock
            {
                Text = "?", FontSize = 10,
                HorizontalAlignment = HAlign.Center,
                VerticalAlignment = VAlign.Center,
                Foreground = new SolidColorBrush(Color.Parse("#8b93a1")),
            },
        };
        ToolTip.SetTip(helpBorder, BuildKeyMapTip(_key));
        keyCell.Children.Add(helpBorder);
        grid.Children.Add(keyCell);

        _ccBox.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(_ccBox, 1);
        grid.Children.Add(_ccBox);
        _valueHost.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(_valueHost, 2);
        grid.Children.Add(_valueHost);
        return grid;
    }

    // 悬停 ? 显示 8 键位置图，当前键高亮（对齐网页版 keyMapTpl）。
    private static Control BuildKeyMapTip(int active)
    {
        var canvas = new Canvas { Width = 120, Height = 68 };
        var body = new Border
        {
            Width = 118, Height = 66,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.Parse("#0f1115")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2b3038")),
            BorderThickness = new Thickness(1),
        };
        Canvas.SetLeft(body, 1);
        Canvas.SetTop(body, 1);
        canvas.Children.Add(body);

        // 上排 5,6,7,8；下排 1,2,3,4
        var keys = new[]
        {
            (5, 21, 20), (6, 47, 20), (7, 73, 20), (8, 99, 20),
            (1, 21, 48), (2, 47, 48), (3, 73, 48), (4, 99, 48),
        };
        foreach (var (key, cx, cy) in keys)
        {
            bool on = key == active;
            var num = new TextBlock
            {
                Text = key.ToString(), FontSize = 11,
                HorizontalAlignment = HAlign.Center,
                VerticalAlignment = VAlign.Center,
                Foreground = new SolidColorBrush(Color.Parse(on ? "#ffffff" : "#e6e8eb")),
                FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal,
            };
            var dot = new Border
            {
                Width = 22, Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.Parse(on ? "#ef5b5b" : "#242932")),
                BorderBrush = new SolidColorBrush(Color.Parse(on ? "#ef5b5b" : "#2b3038")),
                BorderThickness = new Thickness(1),
                Child = num,
            };
            Canvas.SetLeft(dot, cx - 11);
            Canvas.SetTop(dot, cy - 11);
            canvas.Children.Add(dot);
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1c1f26")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2b3038")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            Child = canvas,
        };
    }

    private CcItem? CurrentItem => _ccBox.SelectedIndex >= 0 && _ccBox.SelectedIndex < _ccTable.Count
        ? _ccTable[_ccBox.SelectedIndex] : null;

    private void RefreshValueControl()
    {
        _valueHost.IsVisible = true;
        var item = CurrentItem;
        if (item is null) return;
        _setting = true;
        switch (item.ValueKind)
        {
            case "select":
                _valueBox.IsVisible = true; _rangeHost.IsVisible = false;
                var vals = item.Values.Select(v => v.Value).ToList();
                _valueBox.Tag = vals;
                _valueBox.ItemsSource = item.Values.Select(v => v.Label).ToList();
                int vi = vals.IndexOf(Value);
                _valueBox.SelectedIndex = vi >= 0 ? vi : 0;
                if (vi >= 0) Value = vals[vi]; else if (vals.Count > 0) Value = vals[0];
                break;
            case "range":
                _valueBox.IsVisible = false; _rangeHost.IsVisible = true;
                var (lo, hi) = item.Range!.Value;
                _valueSlider.Minimum = lo; _valueSlider.Maximum = hi;
                _valueSlider.Value = Math.Max(lo, Math.Min(hi, Value));
                Value = (int)Math.Round(_valueSlider.Value);
                _valueLabel.Text = Value.ToString();
                break;
            default: // none：取值无意义，隐藏控件，固定 0
                _valueBox.IsVisible = false; _rangeHost.IsVisible = false;
                Value = 0;
                break;
        }
        _setting = false;
    }

    public void SetValue(int cc, int value, int channel)
    {
        int idx = _ccTable.FindIndex(c => c.Cc == cc);
        if (idx < 0) idx = 0;
        _setting = true;
        _ccBox.SelectedIndex = idx;
        _setting = false;
        Cc = cc; Value = value; Channel = channel;
        RefreshValueControl();
        if (CurrentItem?.ValueKind == "none") Value = 0;
        _devCc = Cc; _devValue = Value; _devChannel = Channel;
    }

    public void Accept()
    {
        _devCc = Cc; _devValue = Value; _devChannel = Channel;
    }

    // 断开设备时清空选择，隐藏取值控件（对齐网页版 blankRows）。
    public void Blank()
    {
        _setting = true;
        _ccBox.SelectedIndex = -1;
        _valueBox.SelectedIndex = -1;
        _rangeHost.IsVisible = false;
        _valueHost.IsVisible = false;
        _setting = false;
        Cc = -1; Value = -1; Channel = 1;
        _devCc = -1; _devValue = -1; _devChannel = 1;
    }

    // 未连接时禁止交互（对齐网页版 setConfigEnabled(false)）。
    public void SetEnabled(bool value)
    {
        _ccBox.IsEnabled = value;
        _valueBox.IsEnabled = value;
        _valueSlider.IsEnabled = value;
    }
}
