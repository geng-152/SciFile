using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SciFile.App.Services;

/// <summary>
/// 离线 Markdown、二维科研数学公式与对象内部引用渲染器（零网络请求、零脚本执行，自适应浅色/深色主题）。
/// 支持标题层级、引用块、代码块、斑马纹表格、任务清单、LaTeX 二维分式/根号/上下标/算子以及 [[名称|guid]] 内部跳转胶囊。
/// </summary>
public static class MarkdownMathRenderer
{
    private static readonly Dictionary<string, string> MathMacros = new(StringComparer.Ordinal)
    {
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε",
        ["varepsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ", ["vartheta"] = "ϑ",
        ["iota"] = "ι", ["kappa"] = "κ", ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν", ["xi"] = "ξ",
        ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ", ["upsilon"] = "υ",
        ["phi"] = "φ", ["varphi"] = "φ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ", ["Sigma"] = "Σ",
        ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
        ["times"] = "×", ["cdot"] = "·", ["pm"] = "±", ["mp"] = "∓", ["div"] = "÷", ["ast"] = "∗",
        ["leq"] = "≤", ["le"] = "≤", ["geq"] = "≥", ["ge"] = "≥", ["neq"] = "≠", ["ne"] = "≠",
        ["approx"] = "≈", ["equiv"] = "≡", ["sim"] = "∼", ["simeq"] = "≃", ["propto"] = "∝",
        ["ll"] = "≪", ["gg"] = "≫",
        ["infty"] = "∞", ["partial"] = "∂", ["nabla"] = "∇", ["sum"] = "∑", ["prod"] = "∏",
        ["int"] = "∫", ["oint"] = "∮", ["sqrt"] = "√", ["circ"] = "°", ["degree"] = "°", ["angstrom"] = "Å",
        ["rightarrow"] = "→", ["to"] = "→", ["leftarrow"] = "←", ["leftrightarrow"] = "↔",
        ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔",
        ["rightleftharpoons"] = "⇌", ["uparrow"] = "↑", ["downarrow"] = "↓",
        ["in"] = "∈", ["notin"] = "∉", ["subset"] = "⊂", ["subseteq"] = "⊆", ["forall"] = "∀", ["exists"] = "∃",
        ["perp"] = "⊥", ["parallel"] = "∥", ["angle"] = "∠", ["hbar"] = "ℏ", ["ell"] = "ℓ",
        ["dots"] = "…", ["cdots"] = "⋯", ["ldots"] = "…"
    };

    private static readonly Regex InternalRefRegex = new(
        @"\[\[(?<ref>[^\]\r\n]+)\]\]|@\[(?<label>[^\]\r\n]+)\]\(scifile://(?<guid>[A-Za-z0-9\-]+)\)",
        RegexOptions.Compiled);

    public static FlowDocument RenderToFlowDocument(
        string? markdown,
        Action<string>? onInternalGuidClicked,
        Brush? defaultForeground = null,
        double baseFontSize = 13.0,
        bool compactSingleBlock = false)
    {
        Brush fg = defaultForeground ?? (Application.Current?.TryFindResource("App.Button.Foreground") as Brush) ?? SystemColors.ControlTextBrush;
        bool isDark = IsLightBrush(fg);
        Brush mutedFg = CreateOpacityBrush(fg, 0.72);
        Brush accentBrush = (Application.Current?.TryFindResource("App.Link.Brush") as Brush)
            ?? new SolidColorBrush(isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(9, 105, 218));
        Brush codeBg = new SolidColorBrush(isDark ? Color.FromArgb(46, 128, 128, 128) : Color.FromArgb(24, 128, 128, 128));
        Brush codeBorder = new SolidColorBrush(isDark ? Color.FromArgb(80, 128, 128, 128) : Color.FromArgb(65, 128, 128, 128));
        Brush quoteBg = (Application.Current?.TryFindResource("App.Navigation.Background") as Brush) ?? Brushes.Transparent;
        Brush mathBg = (Application.Current?.TryFindResource("App.Surface.Preview") as Brush) ?? Brushes.Transparent;
        Brush tableHeaderBg = (Application.Current?.TryFindResource("App.Header.Background") as Brush) ?? Brushes.Transparent;
        Brush tableAltBg = new SolidColorBrush(isDark ? Color.FromArgb(22, 128, 128, 128) : Color.FromArgb(12, 128, 128, 128));

        var doc = new FlowDocument
        {
            PagePadding = compactSingleBlock ? new Thickness(2, 1, 2, 1) : new Thickness(4, 2, 4, 2),
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = baseFontSize,
            LineHeight = baseFontSize * 1.55,
            Foreground = fg,
            TextAlignment = TextAlignment.Left
        };

        string raw = (markdown ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            var emptyP = new Paragraph(new Run("暂无内容")
            {
                Foreground = mutedFg,
                FontStyle = FontStyles.Italic
            })
            {
                Margin = new Thickness(0)
            };
            doc.Blocks.Add(emptyP);
            return doc;
        }

        Thickness paraMargin = compactSingleBlock ? new Thickness(0, 1, 0, 2) : new Thickness(0, 0, 0, 8);
        Thickness blockMargin = compactSingleBlock ? new Thickness(0, 1, 0, 3) : new Thickness(0, 2, 0, 9);

        string[] lines = raw.Split('\n');
        int i = 0;
        var paragraphBuffer = new List<string>();

        void FlushParagraph()
        {
            if (paragraphBuffer.Count == 0) return;
            string joined = string.Join(" ", paragraphBuffer.Select(l => l.TrimEnd()));
            paragraphBuffer.Clear();
            var p = new Paragraph { Margin = paraMargin };
            AppendInlines(p.Inlines, joined, baseFontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
            doc.Blocks.Add(p);
        }

        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                FlushParagraph();
                i++;
                continue;
            }

            // 1. 围栏代码块 ```
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                string lang = trimmed[3..].Trim();
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;

                var codePanel = new StackPanel();
                if (!string.IsNullOrEmpty(lang))
                {
                    codePanel.Children.Add(new TextBlock
                    {
                        Text = lang.ToUpperInvariant(),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = mutedFg,
                        Margin = new Thickness(0, 0, 0, 4)
                    });
                }
                codePanel.Children.Add(new TextBlock
                {
                    Text = string.Join(Environment.NewLine, codeLines),
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = baseFontSize - 1,
                    Foreground = fg,
                    TextWrapping = TextWrapping.Wrap
                });

                var codeCard = new Border
                {
                    Background = codeBg,
                    BorderBrush = codeBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = blockMargin,
                    Child = codePanel
                };
                doc.Blocks.Add(new BlockUIContainer(codeCard));
                continue;
            }

            // 2. 块级数学公式 $$ ... $$（采用圆角卡片 + 真正二维排版）
            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                FlushParagraph();
                string mathBody;
                if (trimmed.Length > 4 && trimmed.EndsWith("$$", StringComparison.Ordinal))
                {
                    mathBody = trimmed[2..^2].Trim();
                    i++;
                }
                else
                {
                    var mb = new List<string>();
                    string firstRest = trimmed[2..].Trim();
                    if (!string.IsNullOrEmpty(firstRest)) mb.Add(firstRest);
                    i++;
                    while (i < lines.Length && !lines[i].Trim().EndsWith("$$", StringComparison.Ordinal))
                    {
                        mb.Add(lines[i]);
                        i++;
                    }
                    if (i < lines.Length)
                    {
                        string lastTrim = lines[i].Trim();
                        string lastPart = lastTrim[..^2].Trim();
                        if (!string.IsNullOrEmpty(lastPart)) mb.Add(lastPart);
                        i++;
                    }
                    mathBody = string.Join(" ", mb);
                }

                FrameworkElement mathVisual = BuildMathElement(mathBody, baseFontSize + 2.5, fg, displayMode: true);
                mathVisual.HorizontalAlignment = HorizontalAlignment.Center;
                var mathCard = new Border
                {
                    Background = mathBg,
                    BorderBrush = codeBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = blockMargin,
                    Child = mathVisual
                };
                doc.Blocks.Add(new BlockUIContainer(mathCard));
                continue;
            }

            // 3. 分割线 --- / ***
            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                doc.Blocks.Add(new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = codeBorder,
                    Margin = compactSingleBlock ? new Thickness(0, 4, 0, 4) : new Thickness(0, 8, 0, 8)
                }));
                i++;
                continue;
            }

            // 4. 标题 #..####
            int headingLevel = CountLeadingHashes(trimmed);
            if (headingLevel is >= 1 and <= 4)
            {
                FlushParagraph();
                string hText = trimmed[headingLevel..].Trim();
                double hSize = headingLevel switch
                {
                    1 => baseFontSize + 6,
                    2 => baseFontSize + 4,
                    3 => baseFontSize + 2,
                    _ => baseFontSize + 0.5
                };
                var hp = new Paragraph
                {
                    FontSize = hSize,
                    FontWeight = FontWeights.Bold,
                    Margin = compactSingleBlock
                        ? new Thickness(0, 2, 0, 2)
                        : new Thickness(0, headingLevel == 1 ? 6 : 8, 0, 4)
                };
                AppendInlines(hp.Inlines, hText, hSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                if (headingLevel <= 2)
                {
                    hp.BorderBrush = codeBorder;
                    hp.BorderThickness = new Thickness(0, 0, 0, 1);
                    hp.Padding = new Thickness(0, 0, 0, 3);
                }
                doc.Blocks.Add(hp);
                i++;
                continue;
            }

            // 5. 引用块 >
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                FlushParagraph();
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith(">", StringComparison.Ordinal))
                {
                    quoteLines.Add(lines[i].Trim()[1..].TrimStart());
                    i++;
                }

                var qp = new Paragraph { Margin = new Thickness(0) };
                AppendInlines(qp.Inlines, string.Join("\n", quoteLines), baseFontSize, mutedFg, accentBrush, codeBg, onInternalGuidClicked);
                var qSec = new Section
                {
                    Background = quoteBg,
                    BorderBrush = accentBrush,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 6, 8, 6),
                    Margin = blockMargin
                };
                qSec.Blocks.Add(qp);
                doc.Blocks.Add(qSec);
                continue;
            }

            // 6. Markdown 表格 | ... |
            if (trimmed.StartsWith("|", StringComparison.Ordinal) &&
                i + 1 < lines.Length &&
                IsTableSeparatorLine(lines[i + 1].Trim()))
            {
                FlushParagraph();
                List<string> headers = SplitTableCells(trimmed);
                i += 2;
                var tableRows = new List<List<string>>();
                while (i < lines.Length && lines[i].Trim().StartsWith("|", StringComparison.Ordinal))
                {
                    tableRows.Add(SplitTableCells(lines[i].Trim()));
                    i++;
                }

                var tbl = new Table
                {
                    CellSpacing = 0,
                    Margin = blockMargin,
                    BorderBrush = codeBorder,
                    BorderThickness = new Thickness(1)
                };
                for (int c = 0; c < headers.Count; c++)
                {
                    tbl.Columns.Add(new TableColumn());
                }

                var group = new TableRowGroup();
                var headerTr = new TableRow { Background = tableHeaderBg };
                for (int c = 0; c < headers.Count; c++)
                {
                    var hp = new Paragraph { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0) };
                    AppendInlines(hp.Inlines, headers[c], baseFontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                    headerTr.Cells.Add(new TableCell(hp)
                    {
                        Padding = new Thickness(8, 5, 8, 5),
                        BorderBrush = codeBorder,
                        BorderThickness = new Thickness(0, 0, 1, 1)
                    });
                }
                group.Rows.Add(headerTr);

                for (int rIdx = 0; rIdx < tableRows.Count; rIdx++)
                {
                    var tr = new TableRow { Background = rIdx % 2 == 1 ? tableAltBg : Brushes.Transparent };
                    List<string> rowCells = tableRows[rIdx];
                    for (int c = 0; c < headers.Count; c++)
                    {
                        string val = c < rowCells.Count ? rowCells[c] : string.Empty;
                        var cp = new Paragraph { Margin = new Thickness(0) };
                        AppendInlines(cp.Inlines, val, baseFontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                        tr.Cells.Add(new TableCell(cp)
                        {
                            Padding = new Thickness(8, 4, 8, 4),
                            BorderBrush = codeBorder,
                            BorderThickness = new Thickness(0, 0, 1, 1)
                        });
                    }
                    group.Rows.Add(tr);
                }
                tbl.RowGroups.Add(group);
                doc.Blocks.Add(tbl);
                continue;
            }

            // 7. 无序/任务/有序列表
            if (TryMatchListLine(trimmed, out bool isOrdered, out _, out _))
            {
                FlushParagraph();
                var list = new List
                {
                    MarkerStyle = isOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    MarkerOffset = 14,
                    Padding = new Thickness(18, 0, 0, 0),
                    Margin = blockMargin
                };

                while (i < lines.Length && TryMatchListLine(lines[i].Trim(), out bool nextOrdered, out string? nextTaskBox, out string nextBody) && nextOrdered == isOrdered)
                {
                    var lp = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    if (nextTaskBox is not null)
                    {
                        list.MarkerStyle = TextMarkerStyle.None;
                        lp.Inlines.Add(new Run(nextTaskBox + " ")
                        {
                            Foreground = nextTaskBox == "☑" ? accentBrush : mutedFg,
                            FontWeight = FontWeights.Bold
                        });
                    }
                    AppendInlines(lp.Inlines, nextBody, baseFontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                    list.ListItems.Add(new ListItem(lp));
                    i++;
                }

                doc.Blocks.Add(list);
                continue;
            }

            paragraphBuffer.Add(line);
            i++;
        }

        FlushParagraph();
        return doc;
    }

    private static void AppendInlines(
        InlineCollection target,
        string text,
        double fontSize,
        Brush fg,
        Brush accentBrush,
        Brush codeBg,
        Action<string>? onInternalGuidClicked)
    {
        if (string.IsNullOrEmpty(text)) return;

        int pos = 0;
        while (pos < text.Length)
        {
            Match refMatch = InternalRefRegex.Match(text, pos);
            int dollarIdx = FindUnescapedDollar(text, pos);
            int tickIdx = text.IndexOf('`', pos);
            int fmtIdx = FindNextFormatMarker(text, pos);
            int mdLinkIdx = text.IndexOf('[', pos);

            int nextSpecial = text.Length;
            if (refMatch.Success) nextSpecial = Math.Min(nextSpecial, refMatch.Index);
            if (dollarIdx >= 0) nextSpecial = Math.Min(nextSpecial, dollarIdx);
            if (tickIdx >= 0) nextSpecial = Math.Min(nextSpecial, tickIdx);
            if (fmtIdx >= 0) nextSpecial = Math.Min(nextSpecial, fmtIdx);
            if (mdLinkIdx >= 0) nextSpecial = Math.Min(nextSpecial, mdLinkIdx);

            if (nextSpecial > pos)
            {
                target.Add(new Run(text[pos..nextSpecial]));
                pos = nextSpecial;
                if (pos >= text.Length) break;
            }

            if (refMatch.Success && refMatch.Index == pos)
            {
                string label;
                string guid;
                if (refMatch.Groups["ref"].Success)
                {
                    string rawRef = refMatch.Groups["ref"].Value.Trim();
                    int bar = rawRef.IndexOf('|');
                    if (bar >= 0)
                    {
                        label = rawRef[..bar].Trim();
                        guid = rawRef[(bar + 1)..].Trim();
                    }
                    else
                    {
                        label = rawRef;
                        guid = rawRef;
                    }
                }
                else
                {
                    label = refMatch.Groups["label"].Value.Trim();
                    guid = refMatch.Groups["guid"].Value.Trim();
                }

                var link = new Hyperlink(new Run($"🔗 {label}"))
                {
                    Foreground = accentBrush,
                    FontWeight = FontWeights.SemiBold,
                    TextDecorations = null,
                    ToolTip = $"点击查看引用的记录：{guid}"
                };
                link.Click += (_, _) => onInternalGuidClicked?.Invoke(guid);
                target.Add(link);
                pos = refMatch.Index + refMatch.Length;
                continue;
            }

            if (pos == dollarIdx)
            {
                int closeDollar = FindUnescapedDollar(text, pos + 1);
                if (closeDollar > pos + 1)
                {
                    string mathExpr = text[(pos + 1)..closeDollar];
                    AppendMathInlines(target, mathExpr, fontSize, fg);
                    pos = closeDollar + 1;
                    continue;
                }
            }

            if (pos == tickIdx)
            {
                int closeTick = text.IndexOf('`', pos + 1);
                if (closeTick > pos)
                {
                    string code = text[(pos + 1)..closeTick];
                    target.Add(new Run($" {code} ")
                    {
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = Math.Max(10, fontSize - 1),
                        Background = codeBg
                    });
                    pos = closeTick + 1;
                    continue;
                }
            }

            if (pos == mdLinkIdx)
            {
                Match urlMatch = Regex.Match(text[pos..], @"^\[(?<txt>[^\]\r\n]+)\]\((?<url>https?://[^\s\)]+)\)");
                if (urlMatch.Success)
                {
                    string linkLabel = urlMatch.Groups["txt"].Value;
                    string url = urlMatch.Groups["url"].Value;
                    var link = new Hyperlink(new Run(linkLabel)) { Foreground = accentBrush, ToolTip = url };
                    link.Click += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                    };
                    target.Add(link);
                    pos += urlMatch.Length;
                    continue;
                }
            }

            if (pos == fmtIdx)
            {
                if (text[pos..].StartsWith("***", StringComparison.Ordinal))
                {
                    int end = text.IndexOf("***", pos + 3, StringComparison.Ordinal);
                    if (end > pos + 3)
                    {
                        var span = new Span { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic };
                        AppendInlines(span.Inlines, text[(pos + 3)..end], fontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                        target.Add(span);
                        pos = end + 3;
                        continue;
                    }
                }
                if (text[pos..].StartsWith("**", StringComparison.Ordinal))
                {
                    int end = text.IndexOf("**", pos + 2, StringComparison.Ordinal);
                    if (end > pos + 2)
                    {
                        var span = new Bold();
                        AppendInlines(span.Inlines, text[(pos + 2)..end], fontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                        target.Add(span);
                        pos = end + 2;
                        continue;
                    }
                }
                if (text[pos..].StartsWith("~~", StringComparison.Ordinal))
                {
                    int end = text.IndexOf("~~", pos + 2, StringComparison.Ordinal);
                    if (end > pos + 2)
                    {
                        var span = new Span { TextDecorations = TextDecorations.Strikethrough };
                        AppendInlines(span.Inlines, text[(pos + 2)..end], fontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                        target.Add(span);
                        pos = end + 2;
                        continue;
                    }
                }
                if (text[pos] == '*')
                {
                    int end = text.IndexOf('*', pos + 1);
                    if (end > pos + 1)
                    {
                        var span = new Italic();
                        AppendInlines(span.Inlines, text[(pos + 1)..end], fontSize, fg, accentBrush, codeBg, onInternalGuidClicked);
                        target.Add(span);
                        pos = end + 1;
                        continue;
                    }
                }
            }

            target.Add(new Run(text[pos].ToString()));
            pos++;
        }
    }

    private static void AppendMathInlines(InlineCollection target, string expr, double fontSize, Brush fg)
    {
        if (ContainsTwoDimensionalConstruct(expr))
        {
            FrameworkElement visual = BuildMathElement(expr, fontSize, fg, displayMode: false);
            target.Add(new InlineUIContainer(visual) { BaselineAlignment = BaselineAlignment.Center });
            return;
        }

        AppendSimpleMathInlines(target, expr, fontSize, fg);
    }

    private static bool ContainsTwoDimensionalConstruct(string expr)
        => expr.Contains(@"\frac", StringComparison.Ordinal) ||
           expr.Contains(@"\dfrac", StringComparison.Ordinal) ||
           expr.Contains(@"\tfrac", StringComparison.Ordinal) ||
           expr.Contains(@"\sqrt", StringComparison.Ordinal) ||
           expr.Contains(@"\overline", StringComparison.Ordinal) ||
           expr.Contains(@"\bar", StringComparison.Ordinal) ||
           expr.Contains(@"\hat", StringComparison.Ordinal) ||
           expr.Contains(@"\vec", StringComparison.Ordinal);

    /// <summary>
    /// 递归构建真正二维排版的 WPF 数学表达式控件（分式横线上下堆叠、自适应高度矢量根号+顶横杠、上下标等）。
    /// </summary>
    public static FrameworkElement BuildMathElement(string expr, double fontSize, Brush fg, bool displayMode)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var mathFont = new FontFamily("Cambria Math, Times New Roman, Microsoft YaHei UI");
        var textFont = new FontFamily("Microsoft YaHei UI, Segoe UI");

        int i = 0;
        while (i < expr.Length)
        {
            char c = expr[i];
            if (c == '\\')
            {
                i++;
                int start = i;
                while (i < expr.Length && char.IsLetter(expr[i])) i++;
                string cmd = expr[start..i];

                if (cmd is "left" or "right")
                {
                    if (i < expr.Length && expr[i] == '.')
                    {
                        i++;
                    }
                    continue;
                }

                if (cmd is "text" or "mathrm" or "mathbf")
                {
                    string arg = ReadBracedArg(expr, ref i);
                    panel.Children.Add(new TextBlock
                    {
                        Text = arg,
                        FontFamily = textFont,
                        FontSize = fontSize,
                        FontWeight = cmd == "mathbf" ? FontWeights.Bold : FontWeights.Normal,
                        FontStyle = FontStyles.Normal,
                        Foreground = fg,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    continue;
                }

                if (cmd is "frac" or "dfrac" or "tfrac")
                {
                    string num = ReadBracedArg(expr, ref i);
                    string den = ReadBracedArg(expr, ref i);
                    double childScale = cmd == "dfrac" ? 0.90 : cmd == "tfrac" ? 0.78 : (displayMode ? 0.88 : 0.82);
                    double childSize = Math.Max(9.5, fontSize * childScale);
                    panel.Children.Add(BuildFractionElement(num, den, childSize, fg, displayMode));
                    continue;
                }

                if (cmd == "sqrt")
                {
                    string? indexExpr = null;
                    while (i < expr.Length && char.IsWhiteSpace(expr[i])) i++;
                    if (i < expr.Length && expr[i] == '[')
                    {
                        indexExpr = ReadBracketArg(expr, ref i);
                    }
                    string body = ReadBracedArg(expr, ref i);
                    panel.Children.Add(BuildRadicalElement(body, indexExpr, fontSize, fg, displayMode));
                    continue;
                }

                if (cmd is "overline" or "bar" or "hat" or "vec")
                {
                    string body = ReadBracedArg(expr, ref i);
                    panel.Children.Add(BuildOverDecoratedElement(cmd, body, fontSize, fg, displayMode));
                    continue;
                }

                if (cmd is "sum" or "prod" or "int" or "lim" && displayMode)
                {
                    string opText = cmd == "lim" ? "lim" : (MathMacros.TryGetValue(cmd, out string? s) ? s : cmd);
                    string? lower = null;
                    string? upper = null;
                    ReadSubAndSupArgs(expr, ref i, ref lower, ref upper);
                    if (lower is not null || upper is not null)
                    {
                        panel.Children.Add(BuildBigOperatorElement(opText, lower, upper, fontSize, fg, cmd == "lim"));
                        continue;
                    }
                }

                string mapped = MathMacros.TryGetValue(cmd, out string? sym) ? sym : $"\\{cmd}";
                var symBlock = new TextBlock
                {
                    Text = mapped,
                    FontFamily = mathFont,
                    FontSize = cmd is "sum" or "prod" or "int" ? fontSize * 1.2 : fontSize,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0.5, 0, 0.5, 0)
                };
                AttachTrailingScriptsIfAny(panel, symBlock, expr, ref i, fontSize, fg, displayMode);
                continue;
            }

            if (c is '^' or '_')
            {
                string? sub = null;
                string? sup = null;
                ReadSubAndSupArgs(expr, ref i, ref sub, ref sup);
                panel.Children.Add(BuildStandaloneScripts(sub, sup, fontSize, fg, displayMode));
                continue;
            }

            if (c == '{')
            {
                string inner = ReadBracedArg(expr, ref i);
                FrameworkElement group = BuildMathElement(inner, fontSize, fg, displayMode);
                AttachTrailingScriptsIfAny(panel, group, expr, ref i, fontSize, fg, displayMode);
                continue;
            }

            if (c == '}')
            {
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                while (i < expr.Length && char.IsWhiteSpace(expr[i])) i++;
                panel.Children.Add(new TextBlock
                {
                    Text = " ",
                    FontFamily = mathFont,
                    FontSize = fontSize,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center
                });
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                int start = i;
                while (i < expr.Length && char.IsLetterOrDigit(expr[i]) && !(i + 1 < expr.Length && expr[i + 1] is '^' or '_'))
                {
                    i++;
                }
                if (i == start) i++;
                string token = expr[start..i];
                bool numericOrParen = token.All(char.IsDigit);
                var tb = new TextBlock
                {
                    Text = token,
                    FontFamily = mathFont,
                    FontSize = fontSize,
                    FontStyle = numericOrParen ? FontStyles.Normal : FontStyles.Italic,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AttachTrailingScriptsIfAny(panel, tb, expr, ref i, fontSize, fg, displayMode);
                continue;
            }

            // 运算符与标点（保留前后紧凑可读间距）
            i++;
            bool binaryOp = c is '+' or '-' or '=' or '<' or '>' or '×' or '÷' or '±';
            var opTb = new TextBlock
            {
                Text = c.ToString(),
                FontFamily = mathFont,
                FontSize = fontSize,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = binaryOp ? new Thickness(2.5, 0, 2.5, 0) : new Thickness(0.5, 0, 0.5, 0)
            };
            AttachTrailingScriptsIfAny(panel, opTb, expr, ref i, fontSize, fg, displayMode);
        }

        return panel;
    }

    private static void AttachTrailingScriptsIfAny(
        StackPanel panel,
        FrameworkElement baseElement,
        string expr,
        ref int i,
        double fontSize,
        Brush fg,
        bool displayMode)
    {
        panel.Children.Add(baseElement);
        string? sub = null;
        string? sup = null;
        ReadSubAndSupArgs(expr, ref i, ref sub, ref sup);
        if (sub is not null || sup is not null)
        {
            panel.Children.Add(BuildStandaloneScripts(sub, sup, fontSize, fg, displayMode));
        }
    }

    private static void ReadSubAndSupArgs(string expr, ref int i, ref string? sub, ref string? sup)
    {
        while (i < expr.Length)
        {
            int save = i;
            while (save < expr.Length && char.IsWhiteSpace(expr[save])) save++;
            if (save >= expr.Length || expr[save] is not ('^' or '_'))
            {
                break;
            }
            bool isSup = expr[save] == '^';
            i = save + 1;
            string arg = ReadScriptToken(expr, ref i);
            if (isSup) sup = arg;
            else sub = arg;
        }
    }

    private static FrameworkElement BuildStandaloneScripts(string? sub, string? sup, double fontSize, Brush fg, bool displayMode)
    {
        double scriptSize = Math.Max(8.5, fontSize * 0.70);
        if (sub is not null && sup is not null)
        {
            var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 1.5, 0) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            FrameworkElement supEl = BuildMathElement(sup, scriptSize, fg, displayMode);
            FrameworkElement subEl = BuildMathElement(sub, scriptSize, fg, displayMode);
            supEl.Margin = new Thickness(0, -3, 0, 0);
            subEl.Margin = new Thickness(0, 0, 0, -3);
            Grid.SetRow(supEl, 0);
            Grid.SetRow(subEl, 1);
            grid.Children.Add(supEl);
            grid.Children.Add(subEl);
            return grid;
        }

        if (sup is not null)
        {
            FrameworkElement supEl = BuildMathElement(sup, scriptSize, fg, displayMode);
            supEl.VerticalAlignment = VerticalAlignment.Top;
            supEl.Margin = new Thickness(0.5, -2, 1.5, 4);
            return supEl;
        }

        FrameworkElement subElOnly = BuildMathElement(sub ?? string.Empty, scriptSize, fg, displayMode);
        subElOnly.VerticalAlignment = VerticalAlignment.Bottom;
        subElOnly.Margin = new Thickness(0.5, 4, 1.5, -2);
        return subElOnly;
    }

    private static FrameworkElement BuildFractionElement(string num, string den, double childSize, Brush fg, bool displayMode)
    {
        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 1, 3, 1)
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        FrameworkElement numEl = BuildMathElement(num, childSize, fg, displayMode);
        numEl.HorizontalAlignment = HorizontalAlignment.Center;
        numEl.Margin = new Thickness(3, 0, 3, 1.5);
        Grid.SetRow(numEl, 0);

        var bar = new Border
        {
            Height = 1.15,
            Background = fg,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(1, 0, 1, 0)
        };
        Grid.SetRow(bar, 1);

        FrameworkElement denEl = BuildMathElement(den, childSize, fg, displayMode);
        denEl.HorizontalAlignment = HorizontalAlignment.Center;
        denEl.Margin = new Thickness(3, 1.5, 3, 0);
        Grid.SetRow(denEl, 2);

        grid.Children.Add(numEl);
        grid.Children.Add(bar);
        grid.Children.Add(denEl);
        return grid;
    }

    private static FrameworkElement BuildRadicalElement(string body, string? indexExpr, double fontSize, Brush fg, bool displayMode)
    {
        var outer = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 1, 2, 1)
        };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 矢量根号钩：随被开方表达式真实高度缩放，顶部末端精准衔接右侧横线
        var hookGrid = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        var radicalHook = new System.Windows.Shapes.Path
        {
            Stroke = fg,
            StrokeThickness = 1.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Square,
            StrokeLineJoin = PenLineJoin.Miter,
            Stretch = Stretch.Fill,
            Width = Math.Max(9, fontSize * 0.68),
            VerticalAlignment = VerticalAlignment.Stretch,
            Data = Geometry.Parse("M 0,11 L 2.8,10 L 5.8,19 L 10.5,0.6")
        };
        hookGrid.Children.Add(radicalHook);

        if (!string.IsNullOrWhiteSpace(indexExpr))
        {
            FrameworkElement idxEl = BuildMathElement(indexExpr, Math.Max(8, fontSize * 0.56), fg, displayMode);
            idxEl.HorizontalAlignment = HorizontalAlignment.Left;
            idxEl.VerticalAlignment = VerticalAlignment.Top;
            idxEl.Margin = new Thickness(0, -1, 2, 0);
            hookGrid.Children.Add(idxEl);
        }
        Grid.SetColumn(hookGrid, 0);

        FrameworkElement bodyEl = BuildMathElement(body, fontSize, fg, displayMode);
        var radicandBox = new Border
        {
            BorderBrush = fg,
            BorderThickness = new Thickness(0, 1.2, 0, 0),
            Padding = new Thickness(2.5, 2, 3, 0.5),
            Child = bodyEl,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(radicandBox, 1);

        outer.Children.Add(hookGrid);
        outer.Children.Add(radicandBox);
        return outer;
    }

    private static FrameworkElement BuildOverDecoratedElement(string cmd, string body, double fontSize, Brush fg, bool displayMode)
    {
        FrameworkElement bodyEl = BuildMathElement(body, fontSize, fg, displayMode);
        if (cmd is "overline" or "bar")
        {
            return new Border
            {
                BorderBrush = fg,
                BorderThickness = new Thickness(0, 1.1, 0, 0),
                Padding = new Thickness(1, 1.5, 1, 0),
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = bodyEl
            };
        }

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 1, 0)
        };
        stack.Children.Add(new TextBlock
        {
            Text = cmd == "vec" ? "→" : "^",
            FontFamily = new FontFamily("Cambria Math, Microsoft YaHei UI"),
            FontSize = Math.Max(8.5, fontSize * 0.65),
            Foreground = fg,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, -3, 0, -5)
        });
        stack.Children.Add(bodyEl);
        return stack;
    }

    private static FrameworkElement BuildBigOperatorElement(
        string opText,
        string? lower,
        string? upper,
        double fontSize,
        Brush fg,
        bool romanFont)
    {
        double limitSize = Math.Max(8.5, fontSize * 0.68);
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 3, 0)
        };

        if (upper is not null)
        {
            FrameworkElement upEl = BuildMathElement(upper, limitSize, fg, displayMode: true);
            upEl.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(upEl);
        }

        stack.Children.Add(new TextBlock
        {
            Text = opText,
            FontFamily = romanFont ? new FontFamily("Microsoft YaHei UI, Segoe UI") : new FontFamily("Cambria Math, Times New Roman"),
            FontSize = romanFont ? fontSize : fontSize * 1.35,
            Foreground = fg,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        if (lower is not null)
        {
            FrameworkElement lowEl = BuildMathElement(lower, limitSize, fg, displayMode: true);
            lowEl.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(lowEl);
        }

        return stack;
    }

    private static void AppendSimpleMathInlines(InlineCollection target, string expr, double fontSize, Brush fg)
    {
        var mathFont = new FontFamily("Cambria Math, Times New Roman, Microsoft YaHei UI");
        var container = new Span
        {
            FontFamily = mathFont,
            FontSize = fontSize,
            Foreground = fg
        };

        int i = 0;
        while (i < expr.Length)
        {
            char c = expr[i];
            if (c == '\\')
            {
                i++;
                int start = i;
                while (i < expr.Length && char.IsLetter(expr[i])) i++;
                string cmd = expr[start..i];
                if (cmd is "left" or "right")
                {
                    if (i < expr.Length && expr[i] == '.') i++;
                    continue;
                }
                if (cmd is "text" or "mathrm" or "mathbf")
                {
                    string arg = ReadBracedArg(expr, ref i);
                    container.Inlines.Add(new Run(arg)
                    {
                        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                        FontStyle = FontStyles.Normal,
                        FontWeight = cmd == "mathbf" ? FontWeights.Bold : FontWeights.Normal
                    });
                    continue;
                }

                string mapped = MathMacros.TryGetValue(cmd, out string? sym) ? sym : $"\\{cmd}";
                container.Inlines.Add(new Run(mapped));
                continue;
            }

            if (c is '^' or '_')
            {
                bool isSup = c == '^';
                i++;
                string scriptText = ReadScriptToken(expr, ref i);
                var scriptSpan = new Span
                {
                    BaselineAlignment = isSup ? BaselineAlignment.Superscript : BaselineAlignment.Subscript,
                    FontSize = Math.Max(9, fontSize * 0.72)
                };
                AppendSimpleMathInlines(scriptSpan.Inlines, scriptText, Math.Max(9, fontSize * 0.72), fg);
                container.Inlines.Add(scriptSpan);
                continue;
            }

            if (c is '{' or '}')
            {
                i++;
                continue;
            }

            int runStart = i;
            while (i < expr.Length && expr[i] is not ('\\' or '^' or '_' or '{' or '}')) i++;
            string literal = expr[runStart..i];
            container.Inlines.Add(new Run(literal)
            {
                FontStyle = literal.All(ch => char.IsDigit(ch) || char.IsWhiteSpace(ch) || ch is '+' or '-' or '=' or '.' or '(' or ')' or ',')
                    ? FontStyles.Normal
                    : FontStyles.Italic
            });
        }

        target.Add(container);
    }

    private static string ReadBracedArg(string expr, ref int idx)
    {
        while (idx < expr.Length && char.IsWhiteSpace(expr[idx])) idx++;
        if (idx >= expr.Length) return string.Empty;
        if (expr[idx] != '{')
        {
            return expr[idx++].ToString();
        }
        idx++;
        int depth = 1;
        int start = idx;
        while (idx < expr.Length && depth > 0)
        {
            if (expr[idx] == '{') depth++;
            else if (expr[idx] == '}') depth--;
            if (depth > 0) idx++;
        }
        string content = expr[start..idx];
        if (idx < expr.Length && expr[idx] == '}') idx++;
        return content;
    }

    private static string ReadBracketArg(string expr, ref int idx)
    {
        if (idx >= expr.Length || expr[idx] != '[') return string.Empty;
        idx++;
        int start = idx;
        while (idx < expr.Length && expr[idx] != ']') idx++;
        string content = expr[start..idx];
        if (idx < expr.Length && expr[idx] == ']') idx++;
        return content;
    }

    private static string ReadScriptToken(string expr, ref int idx)
    {
        if (idx >= expr.Length) return string.Empty;
        if (expr[idx] == '{') return ReadBracedArg(expr, ref idx);
        if (expr[idx] == '\\')
        {
            int start = idx++;
            while (idx < expr.Length && char.IsLetter(expr[idx])) idx++;
            return expr[start..idx];
        }
        return expr[idx++].ToString();
    }

    private static int FindUnescapedDollar(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] == '$' && (i == 0 || text[i - 1] != '\\'))
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindNextFormatMarker(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] == '*') return i;
            if (text[i] == '~' && i + 1 < text.Length && text[i + 1] == '~') return i;
        }
        return -1;
    }

    private static int CountLeadingHashes(string trimmed)
    {
        int count = 0;
        while (count < trimmed.Length && count < 6 && trimmed[count] == '#') count++;
        return count > 0 && count < trimmed.Length && trimmed[count] == ' ' ? count : 0;
    }

    private static bool TryMatchListLine(string trimmed, out bool isOrdered, out string? taskBox, out string body)
    {
        isOrdered = false;
        taskBox = null;
        body = string.Empty;

        if (trimmed.StartsWith("- [ ] ", StringComparison.Ordinal))
        {
            taskBox = "☐";
            body = trimmed[6..];
            return true;
        }
        if (trimmed.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
        {
            taskBox = "☑";
            body = trimmed[6..];
            return true;
        }
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
        {
            body = trimmed[2..];
            return true;
        }

        Match om = Regex.Match(trimmed, @"^\d+\.\s+(?<body>.+)$");
        if (om.Success)
        {
            isOrdered = true;
            body = om.Groups["body"].Value;
            return true;
        }
        return false;
    }

    private static bool IsTableSeparatorLine(string line)
    {
        if (!line.StartsWith("|", StringComparison.Ordinal)) return false;
        string stripped = line.Replace("|", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Trim();
        return stripped.Length == 0 && line.Contains('-', StringComparison.Ordinal);
    }

    private static List<string> SplitTableCells(string line)
    {
        string trimmed = line.Trim().Trim('|');
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static bool IsLightBrush(Brush brush)
    {
        if (brush is SolidColorBrush scb)
        {
            Color c = scb.Color;
            double luminance = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
            return luminance > 140;
        }
        return false;
    }

    private static Brush CreateOpacityBrush(Brush source, double opacity)
    {
        Brush clone = source.CloneCurrentValue();
        clone.Opacity = opacity;
        if (clone.CanFreeze) clone.Freeze();
        return clone;
    }

    public static readonly DependencyProperty BindableMarkdownProperty =
        DependencyProperty.RegisterAttached(
            "BindableMarkdown",
            typeof(string),
            typeof(MarkdownMathRenderer),
            new PropertyMetadata(null, OnMarkdownPropsChanged));

    public static readonly DependencyProperty GuidClickedHandlerProperty =
        DependencyProperty.RegisterAttached(
            "GuidClickedHandler",
            typeof(Action<string>),
            typeof(MarkdownMathRenderer),
            new PropertyMetadata(null, OnMarkdownPropsChanged));

    public static string? GetBindableMarkdown(DependencyObject obj) => (string?)obj.GetValue(BindableMarkdownProperty);
    public static void SetBindableMarkdown(DependencyObject obj, string? value) => obj.SetValue(BindableMarkdownProperty, value);

    public static Action<string>? GetGuidClickedHandler(DependencyObject obj) => (Action<string>?)obj.GetValue(GuidClickedHandlerProperty);
    public static void SetGuidClickedHandler(DependencyObject obj, Action<string>? value) => obj.SetValue(GuidClickedHandlerProperty, value);

    private static void OnMarkdownPropsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBox rtb)
        {
            string? text = GetBindableMarkdown(rtb);
            Action<string>? handler = GetGuidClickedHandler(rtb);
            rtb.Document = RenderToFlowDocument(text, handler, rtb.Foreground, rtb.FontSize > 0 ? rtb.FontSize : 13.0);
        }
    }
}
