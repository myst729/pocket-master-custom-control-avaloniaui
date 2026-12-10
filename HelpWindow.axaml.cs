// 用户手册窗口：内容来自主仓库 USAGE.md（编译期嵌入，唯一内容源）。
// 轻量 markdown 渲染器，覆盖 USAGE.md 用到的语法：h1/h2/h3、段落（行内粗体/代码/链接）、
// 有序/无序列表、表格、引用、代码块、分隔线。配色对齐网页版 style.css 的 .help-body。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using HAlign = Avalonia.Layout.HorizontalAlignment;
using VAlign = Avalonia.Layout.VerticalAlignment;

namespace PocketAvalon;

public partial class HelpWindow : UserControl
{
    // 章节锚点：h2 标题控件，供目录跳转
    private readonly List<TextBlock> _anchors = new();
    private readonly List<string> _anchorTitles = new();
    private readonly List<Button> _tocButtons = new();   // 目录按钮，供滚动高亮
    private static readonly Regex InlineRe = new(
        @"(\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\([^)]+\)|<https?://[^>]+>)",
        RegexOptions.Compiled);

    // 手动渲染器每次实例都往这些控件里追加内容，重建视图时由宿主负责新建实例。
    public event EventHandler? CloseRequested;

    public HelpWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        var md = LoadUsage();
        Render(md);
        BuildToc();
    }

    // 每次打开手册都回到顶部（对齐网页版：关闭再打开时重新渲染，滚动归零）。
    // 覆盖层复用同一实例，只切换 IsVisible，故需显式复位滚动与目录高亮。
    public void ResetToTop()
    {
        BodyScroll.Offset = new Vector(0, 0);
        MarkTocActive(0);
    }

    private static string LoadUsage()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PocketAvalon.USAGE.md")
            ?? throw new InvalidOperationException("未找到嵌入的 USAGE.md");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // ---------- 渲染主循环 ----------

    private void Render(string md)
    {
        var lines = md.Replace("\r\n", "\n").Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            if (line.StartsWith("### ")) { AddHeading(line[4..], 15, isAnchor: false); i++; continue; }
            if (line.StartsWith("## ")) { AddHeading(line[3..], 17, isAnchor: true); i++; continue; }
            if (line.StartsWith("# ")) { AddHeading(line[2..], 24, isAnchor: false); i++; continue; }

            if (line.Trim() == "---")
            {
                BodyPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = Br("#2b3038"),
                    Margin = new Thickness(0, 18, 0, 18),
                });
                i++;
                continue;
            }

            if (line.StartsWith("```"))
            {
                var block = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].StartsWith("```")) { block.Add(lines[i]); i++; }
                if (i < lines.Length) i++; // 跳过结束的 ```
                AddCodeBlock(string.Join("\n", block));
                continue;
            }

            if (line.StartsWith("> "))
            {
                var quote = new List<string>();
                while (i < lines.Length && lines[i].StartsWith("> "))
                {
                    quote.Add(lines[i][2..]);
                    i++;
                }
                AddQuote(string.Join("\n", quote));
                continue;
            }

            if (line.TrimStart().StartsWith("|"))
            {
                var rows = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith("|"))
                {
                    rows.Add(lines[i].Trim());
                    i++;
                }
                AddTable(rows);
                continue;
            }

            if (TryOrderedItem(line, out var num, out var otext))
            {
                AddListItem(num + ".", otext);
                i++;
                continue;
            }

            if (line.StartsWith("- "))
            {
                AddListItem("•", line[2..]);
                i++;
                continue;
            }

            // 普通段落：合并相邻的非结构行
            var para = new List<string> { line };
            i++;
            while (i < lines.Length && IsPlainParagraph(lines[i]))
            {
                para.Add(lines[i]);
                i++;
            }
            AddParagraph(string.Join(" ", para));
        }
    }

    private static bool IsPlainParagraph(string s) =>
        !string.IsNullOrWhiteSpace(s)
        && !s.StartsWith("#") && !s.StartsWith("> ") && !s.StartsWith("- ")
        && !s.StartsWith("```") && s.Trim() != "---"
        && !s.TrimStart().StartsWith("|")
        && !TryOrderedItem(s, out _, out _);

    private static bool TryOrderedItem(string s, out string num, out string text)
    {
        num = ""; text = "";
        var m = Regex.Match(s, @"^(\d+)\.\s+(.*)$");
        if (!m.Success) return false;
        num = m.Groups[1].Value;
        text = m.Groups[2].Value;
        return true;
    }

    // ---------- 各类块 ----------

    private void AddHeading(string text, double size, bool isAnchor)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = FontWeight.SemiBold,
            Foreground = Br(isAnchor ? "#e6e8eb" : "#e6e8eb"),
            Margin = new Thickness(0, size >= 17 ? 24 : 16, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        };
        BodyPanel.Children.Add(tb);
        if (isAnchor) { _anchors.Add(tb); _anchorTitles.Add(text); }
    }

    private void AddParagraph(string text)
    {
        var tb = new TextBlock
        {
            FontSize = 13,
            LineHeight = 22,
            Foreground = Br("#c8ced8"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        AddRichInlines(tb.Inlines!, text, 13, "#c8ced8");
        BodyPanel.Children.Add(tb);
    }

    private void AddListItem(string bullet, string text)
    {
        var host = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("26,*"),
            Margin = new Thickness(6, 0, 0, 4),
        };
        host.Children.Add(new TextBlock
        {
            Text = bullet,
            FontSize = 13,
            LineHeight = 22,
            Foreground = Br("#4f8cff"),
            VerticalAlignment = VAlign.Top,
        });
        var tb = new TextBlock
        {
            FontSize = 13,
            LineHeight = 22,
            Foreground = Br("#c8ced8"),
            TextWrapping = TextWrapping.Wrap,
        };
        AddRichInlines(tb.Inlines!, text, 13, "#c8ced8");
        Grid.SetColumn(tb, 1);
        host.Children.Add(tb);
        BodyPanel.Children.Add(host);
    }

    private void AddCodeBlock(string code)
    {
        var border = new Border
        {
            Background = Br("#0f1115"),
            BorderBrush = Br("#2b3038"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 8, 0, 12),
        };
        border.Child = new TextBlock
        {
            Text = code,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 12.5,
            LineHeight = 20,
            Foreground = Br("#9ed8ff"),
        };
        BodyPanel.Children.Add(border);
    }

    private void AddQuote(string text)
    {
        var border = new Border
        {
            Background = Br("#1c2c46"),
            BorderBrush = Br("#4f8cff"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Padding = new Thickness(14, 9, 14, 9),
            Margin = new Thickness(0, 8, 0, 12),
        };
        var tb = new TextBlock
        {
            FontSize = 13,
            LineHeight = 21,
            Foreground = Br("#b8c6db"),
            TextWrapping = TextWrapping.Wrap,
        };
        AddRichInlines(tb.Inlines!, text.Replace("\n", " "), 13, "#b8c6db");
        border.Child = tb;
        BodyPanel.Children.Add(border);
    }

    private void AddTable(List<string> rows)
    {
        if (rows.Count < 2) return;
        var parsed = rows.Select(SplitRow).ToList();
        int cols = parsed[0].Count;
        var header = parsed[0];
        var body = parsed.Skip(2).Where(r => r.Count == cols).ToList(); // 跳过分隔行

        var grid = new Grid { Margin = new Thickness(0, 8, 0, 14) };
        // 按各列内容长度分配星号宽度，末列通常最宽
        var weights = Enumerable.Range(0, cols)
            .Select(c => Math.Max(6, Math.Max(header[c].Length, body.Count > 0 ? body.Max(r => r[c].Length) : 0)))
            .Select(w => new ColumnDefinition(w, GridUnitType.Star))
            .ToArray();
        foreach (var c in weights) grid.ColumnDefinitions.Add(c);

        int rowIdx = 0;
        foreach (var row in new[] { header }.Concat(body))
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int c = 0; c < cols; c++)
            {
                var cell = new Border
                {
                    BorderBrush = Br("#2b3038"),
                    // 每格只画右/下边，内部保持单线；首列补左边、首行补上边，使整表外框完整
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, rowIdx == 0 ? 1 : 0, 1, 1),
                    Background = rowIdx == 0 ? Br("#222730") : Br_transparent(),
                    Padding = new Thickness(10, 7),
                };
                var tb = new TextBlock
                {
                    FontSize = 12.5,
                    LineHeight = 19,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Br(rowIdx == 0 ? "#e6e8eb" : "#c8ced8"),
                };
                AddRichInlines(tb.Inlines!, row[c], 12.5, rowIdx == 0 ? "#e6e8eb" : "#c8ced8");
                cell.Child = tb;
                Grid.SetColumn(cell, c);
                Grid.SetRow(cell, rowIdx);
                grid.Children.Add(cell);
            }
            rowIdx++;
        }
        BodyPanel.Children.Add(grid);
    }

    private static List<string> SplitRow(string row)
    {
        var s = row.Trim();
        if (s.StartsWith("|")) s = s[1..];
        if (s.EndsWith("|")) s = s[..^1];
        return s.Split('|').Select(x => x.Trim()).ToList();
    }

    // ---------- 行内富文本 ----------

    private void AddRichInlines(InlineCollection col, string text, double size, string baseColor)
    {
        int pos = 0;
        foreach (Match m in InlineRe.Matches(text))
        {
            if (m.Index > pos)
                col.Add(new Run { Text = text[pos..m.Index], FontSize = size, Foreground = Br(baseColor) });
            var token = m.Value;
            if (token.StartsWith("**") && token.EndsWith("**"))
            {
                col.Add(new Run
                {
                    Text = token[2..^2],
                    FontSize = size,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Br("#e6e8eb"),
                });
            }
            else if (token.StartsWith("`") && token.EndsWith("`"))
            {
                col.Add(new Run
                {
                    Text = token[1..^1],
                    FontSize = size - 0.5,
                    FontFamily = new FontFamily("Consolas, monospace"),
                    Foreground = Br("#9ed8ff"),
                    Background = Br("#0f1115"),
                });
            }
            else if (token.StartsWith("["))
            {
                var mm = Regex.Match(token, @"^\[([^\]]+)\]\(([^)]+)\)$");
                if (mm.Success) AddLink(col, mm.Groups[1].Value, mm.Groups[2].Value, size);
            }
            else if (token.StartsWith("<http"))
            {
                var url = token[1..^1];
                AddLink(col, url, url, size);
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length)
            col.Add(new Run { Text = text[pos..], FontSize = size, Foreground = Br(baseColor) });
    }

    private void AddLink(InlineCollection col, string label, string url, double size)
    {
        // Avalonia 12 没有 inline Hyperlink，用 InlineUIContainer 包一个可点的 TextBlock。
        // InlineUIContainer 内嵌 TextBlock 的行盒比外层 Run 高，基线偏高；
        // 用 RenderTransform 下移绘制位置，不影响布局行盒。
        var text = new TextBlock
        {
            Text = label,
            FontSize = size,
            LineHeight = size * 1.6,
            RenderTransform = new TranslateTransform(0, size * 0.38),
            Foreground = Br("#7fb2ff"),
            TextDecorations = TextDecorations.Underline,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        text.PointerPressed += (_, _) => OpenUrl(url);
        col.Add(new InlineUIContainer { Child = text });
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    // ---------- 目录 ----------

    private void BuildToc()
    {
        TocPanel.Children.Clear();
        _tocButtons.Clear();
        for (int i = 0; i < _anchorTitles.Count; i++)
        {
            var label = new TextBlock
            {
                Text = _anchorTitles[i],
                FontSize = 12.5,
                VerticalAlignment = VAlign.Center,
            };
            var btn = new Button
            {
                Content = label,
                Background = Br_transparent(),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 7),
                HorizontalAlignment = HAlign.Stretch,
                HorizontalContentAlignment = HAlign.Left,
                Cursor = Cursor.Default,
                Tag = i,
            };
            btn.Click += OnTocClick;
            TocPanel.Children.Add(btn);
            _tocButtons.Add(btn);
        }
        BodyScroll.ScrollChanged += OnBodyScrolled;
        MarkTocActive(0);
    }

    // 滚动时高亮当前章节：判定线取正文视口顶部下方一点，最后一个越过该线的章节即为当前。
    // 滚到容器底部时直接高亮末章，避免末节太短、标题越不过判定线而回退到上一章。
    private void OnBodyScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_anchors.Count == 0) return;
        double viewport = BodyScroll.Viewport.Height;
        double extent = BodyScroll.Extent.Height;
        if (BodyScroll.Offset.Y + viewport >= extent - 2)
        {
            MarkTocActive(_anchors.Count - 1);
            return;
        }
        // 判定线：视口顶部下方约 1/6 高度。手册标题字号大、上边距宽，
        // 固定 24px 要等标题贴住视口顶才切换，会落后于正文内容，故按视口比例取值。
        double line = Math.Max(60, BodyScroll.Viewport.Height / 6);
        int active = 0;
        for (int i = 0; i < _anchors.Count; i++)
        {
            var pt = _anchors[i].TranslatePoint(new Point(0, 0), BodyScroll);
            if (pt is null) continue;
            if (pt.Value.Y <= line) active = i;
        }
        MarkTocActive(active);
    }

    // 高亮样式对齐网页版 .toc-btn.active：蓝色边框 + 淡蓝底 + 蓝色文字。
    private void MarkTocActive(int idx)
    {
        for (int i = 0; i < _tocButtons.Count; i++)
        {
            var btn = _tocButtons[i];
            bool on = i == idx;
            // Fluent 主题会覆盖 Button.Foreground，故把颜色设在内容 TextBlock 上。
            if (btn.Content is TextBlock label)
                label.Foreground = Br(on ? "#4f8cff" : "#8b93a1");
            btn.Background = on ? Br("#1c2c46") : Br_transparent();
            btn.BorderBrush = on ? Br("#4f8cff") : Br_transparent();
            btn.BorderThickness = on ? new Thickness(1) : new Thickness(0);
        }
    }

    private void OnTocClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not int idx || idx < 0 || idx >= _anchors.Count) return;
        var anchor = _anchors[idx];

        // 让章节标题对齐到正文视口顶部，并留出上间距（对齐网页 scroll-margin-top）。
        // BringIntoView 只在标题完全离开视口时才滚动，且滚动量不确定，故改用精确 Offset。
        // 用相对视口的当前位置做增量，自动计入 ScrollViewer 的 Padding，避免偏差。
        const double topGap = 16.0;
        var pt = anchor.TranslatePoint(new Point(0, 0), BodyScroll);
        if (pt is null) return;
        double targetOffset = Math.Max(0, BodyScroll.Offset.Y + pt.Value.Y - topGap);
        // 末章剩余内容不足一屏时，设再大也会被 clamp 到底部，即“显示到视口底部为止”。
        BodyScroll.Offset = new Vector(0, targetOffset);
        MarkTocActive(idx);
        // 末章点击会滚到底部，滚动事件已高亮末章；其余章节滚动事件随后按判定线校正。
    }

    // ---------- 工具 ----------

    private static SolidColorBrush Br(string hex) => new(Color.Parse(hex));
    private static SolidColorBrush Br_transparent() => new(Colors.Transparent);
}
