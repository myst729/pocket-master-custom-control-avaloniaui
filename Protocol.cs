// 协议层：从主仓库 src/protocol.js 与 native/src/protocol.rs 移植。
// 纯数据 + 纯函数，不碰串口、不碰 UI，方便单独核对。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PocketAvalon;

internal sealed record CbOption(int Value, string Label);

internal sealed record CcItem(int Cc, string Name, List<CbOption> Values, (int Min, int Max)? Range)
{
    // 取值控件类型：range 滑块 / select 下拉 / none 无控件（固定发 0）
    public string ValueKind => Range.HasValue ? "range" : Values.Count > 0 ? "select" : "none";
    public string Label => $"{Cc} · {Name}";
}

internal sealed class KeyConfig
{
    public int Key { get; set; }
    public int Cc { get; set; }
    public int Value { get; set; }
    public int Channel { get; set; } = 1;
}

internal static class Proto
{
    public const int Baud = 115200;
    public const string ProductId = "pocket-master-custom-control";
    public const int VidWch = 0x1a86;      // CH343P / CH340（本板载 CH343P）
    public const int VidEspressif = 0x303a; // ESP32-C3 原生 USB CDC

    public const int DisabledCc = 255;  // 禁用：该键按下不发送任何 MIDI
    public const int CycleValue = 254;  // 循环：仅 cc=94 鼓机节奏型支持
    public const int ToggleValue = 255; // 切换：每次在 0 / 127 之间翻转

    private static List<CbOption> OnOff(string off = "关", string on = "开") => new()
    {
        new(0, off), new(127, on), new(ToggleValue, "切换"),
    };

    public static List<CcItem> BuildCcTable()
    {
        var v = new List<CcItem>();
        void Push(int cc, string name, List<CbOption>? values = null, (int, int)? range = null)
            => v.Add(new CcItem(cc, name, values ?? new(), range));

        var preset = new List<CbOption>();
        for (int i = 1; i <= 50; i++) preset.Add(new(i, $"P{i:00}"));
        for (int i = 1; i <= 50; i++) preset.Add(new(i + 50, $"F{i:00}"));
        Push(1, "预设选择", preset);

        Push(6, "总音量", range: (0, 100));
        Push(7, "预设音量", range: (0, 100));
        Push(22, "预设组 -");
        Push(23, "预设组 +");
        Push(24, "预设 -");
        Push(25, "预设 +");
        Push(43, "NR 模块开关", OnOff());
        Push(44, "FX1 模块开关", OnOff());
        Push(45, "DRV 模块开关", OnOff());
        Push(46, "AMP 模块开关", OnOff());
        Push(47, "IR 模块开关", OnOff());
        Push(48, "EQ 模块开关", OnOff());
        Push(49, "FX2 模块开关", OnOff());
        Push(50, "DLY 模块开关", OnOff());
        Push(51, "RVB 模块开关", OnOff());
        Push(58, "调音表开关", OnOff());
        Push(59, "乐句循环器开关", OnOff());
        Push(60, "乐句循环器录制");
        Push(62, "乐句循环器播放 / 停止", OnOff("停止", "播放"));
        Push(64, "清空乐句");
        Push(65, "乐句循环器录制音量", range: (0, 100));
        Push(66, "乐句循环器播放音量", range: (0, 100));
        Push(67, "乐句循环器位置", OnOff("后置", "前置"));
        Push(92, "鼓机界面开关", OnOff());
        Push(93, "鼓机播放 / 停止", OnOff("停止", "播放"));

        var rhythms = new[] { "1/4", "2/4", "3/4", "4/4", "5/4", "6/4", "7/4", "6/8", "7/8", "9/8" };
        var rhythmVals = rhythms.Select((s, i) => new CbOption(i, s)).ToList();
        rhythmVals.Add(new(CycleValue, "循环"));
        Push(94, "鼓机节奏型", rhythmVals);

        Push(95, "鼓机音量", range: (0, 100));
        Push(DisabledCc, "禁用");
        return v;
    }
}

/// 增量分行器：串口数据可能在任意位置切断，缓存不完整的尾巴。
internal sealed class LineReader
{
    private readonly StringBuilder _buf = new();

    public List<string> Push(string chunk)
    {
        _buf.Append(chunk);
        var lines = new List<string>();
        int idx;
        while ((idx = IndexOf(_buf, '\n')) >= 0)
        {
            var raw = _buf.ToString(0, idx).Replace("\r", "").Replace("\0", "").Trim();
            _buf.Remove(0, idx + 1);
            if (raw.Length > 0) lines.Add(raw);
        }
        return lines;
    }

    public void Reset() => _buf.Clear();

    private static int IndexOf(StringBuilder sb, char c)
    {
        for (int i = 0; i < sb.Length; i++) if (sb[i] == c) return i;
        return -1;
    }
}

internal static class Resp
{
    public static bool IsResponseLine(string line)
        => line.StartsWith("{", StringComparison.Ordinal) && line.Contains("\"ok\"", StringComparison.Ordinal);

    public static JsonDocument? Parse(string line)
    {
        if (!IsResponseLine(line)) return null;
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; }
    }

    public static bool IsTarget(JsonElement obj) =>
        obj.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
        && obj.TryGetProperty("product", out var p) && p.GetString() == Proto.ProductId;

    /// 把 get/reset 返回的 keys 数组解析成按键表（必须 8 项，字段非法则返回 null）。
    public static List<KeyConfig>? ParseKeys(JsonElement obj)
    {
        if (!obj.TryGetProperty("keys", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var result = new List<KeyConfig>();
        int idx = 0;
        foreach (var k in arr.EnumerateArray())
        {
            idx++;
            if (idx > 8) return null;
            if (!k.TryGetProperty("cc", out var ccEl) || !ccEl.TryGetInt32(out var cc)) return null;
            if (!k.TryGetProperty("value", out var valEl) || !valEl.TryGetInt32(out var value)) return null;
            int channel = 1;
            if (k.TryGetProperty("channel", out var chEl) && chEl.TryGetInt32(out var channelVal)) channel = channelVal;
            result.Add(new KeyConfig { Key = idx, Cc = cc, Value = value, Channel = channel });
        }
        return result.Count == 8 ? result : null;
    }
}

internal enum LogClass { Fw, Err, Cfg, Key, Pwr, Ble, Tx, Rx, Ok, Info }

internal static class LogClassifier
{
    public static LogClass Classify(string line)
    {
        if (line.Contains("[固件]", StringComparison.Ordinal)) return LogClass.Fw;
        if (line.Contains("错误") || line.Contains("失败") || line.Contains("超时")
            || line.Contains("error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("invalid", StringComparison.OrdinalIgnoreCase)
            || line.Contains("unknown cmd", StringComparison.OrdinalIgnoreCase)) return LogClass.Err;
        if (line.Contains("[存储]", StringComparison.Ordinal)) return LogClass.Cfg;
        if (line.Contains("[按键]", StringComparison.Ordinal)) return LogClass.Key;
        if (line.Contains("[电源]", StringComparison.Ordinal)) return LogClass.Pwr;
        if (line.Contains("[蓝牙]", StringComparison.Ordinal)
            || line.Contains("Connected to:", StringComparison.Ordinal)
            || line.Contains("Found MIDI Service", StringComparison.Ordinal)) return LogClass.Ble;
        if (line.Contains("[串口]", StringComparison.Ordinal)) return LogClass.Tx;
        if (line.StartsWith("{", StringComparison.Ordinal)) return LogClass.Rx;
        return LogClass.Info;
    }

    public static string ToColor(LogClass c) => c switch
    {
        LogClass.Err => "#ef5b5b",
        LogClass.Fw => "#c792ea",
        LogClass.Cfg => "#ffcb6b",
        LogClass.Key => "#4dd0e1",
        LogClass.Pwr => "#ff9e64",
        LogClass.Ble => "#82d2ff",
        LogClass.Tx => "#6fd39b",
        LogClass.Rx => "#82d2ff",
        LogClass.Ok => "#35c07a",
        _ => "#b8bfca",
    };
}
