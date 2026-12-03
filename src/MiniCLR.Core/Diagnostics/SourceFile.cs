namespace MiniCLR.Core.Diagnostics;

/// <summary>
/// 源码中的一个区间。起止偏移均为 0 基字符偏移，<see cref="End"/> 指向区间之后的位置。
/// 行/列信息在 <see cref="SourceFile"/> 的帮助下按需计算，避免 lexer 每产出一个 token 都做开销计算。
/// </summary>
public readonly record struct SourceSpan(int Start, int Length, int Line, int Column)
{
    /// <summary>区间结束位置（不含）。</summary>
    public int End => Start + Length;

    /// <summary>面向用户的行号（1 基）。</summary>
    public int StartLine => Line;

    /// <summary>面向用户的列号（1 基）。</summary>
    public int StartColumn => Column;

    /// <summary>一个什么都没有的空区间，用于合成节点。</summary>
    public static SourceSpan None => new(0, 0, 1, 1);

    /// <summary>把两个区间合并为覆盖二者的最小区间（取前者起点、后者终点）。</summary>
    public SourceSpan To(SourceSpan other)
    {
        var start = Math.Min(Start, other.Start);
        var end = Math.Max(End, other.End);
        return new SourceSpan(start, end - start, Line, Column);
    }

    /// <summary>构造一个位于 <paramref name="start"/> 起点、覆盖到 <paramref name="endOffset"/> 的区间。</summary>
    public static SourceSpan Between(SourceSpan start, int endOffset)
    {
        var length = Math.Max(0, endOffset - start.Start);
        return new SourceSpan(start.Start, length, start.Line, start.Column);
    }
}

/// <summary>把源码文本与路径封装起来，供诊断定位使用。</summary>
public sealed class SourceFile
{
    private int[]? _lineStarts;

    /// <summary>创建一个源文件。</summary>
    public SourceFile(string path, string text)
    {
        Path = path;
        Text = text;
    }

    /// <summary>源文件路径（仅用于展示）。</summary>
    public string Path { get; }

    /// <summary>完整源码文本。</summary>
    public string Text { get; }

    /// <summary>所有行的起始偏移（0 基）。</summary>
    public IReadOnlyList<int> LineStarts => _lineStarts ??= ComputeLineStarts();

    private int[] ComputeLineStarts()
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < Text.Length; i++)
        {
            if (Text[i] == '\n' && i + 1 <= Text.Length)
            {
                starts.Add(i + 1);
            }
        }
        return starts.ToArray();
    }

    /// <summary>取得指定行（1 基）的文本，用于在诊断中展示源码行。</summary>
    public string GetLineText(int line)
    {
        var starts = LineStarts;
        if (line < 1 || line > starts.Count)
        {
            return string.Empty;
        }

        var start = starts[line - 1];
        var end = line < starts.Count ? starts[line] : Text.Length;
        return Text[start..end].TrimEnd('\r', '\n');
    }

    /// <summary>把区间渲染成带行号、下划线标记的源码摘录。</summary>
    public string RenderSnippet(SourceSpan span, int contextLines = 0)
    {
        var line = GetLineText(span.StartLine);
        var first = Math.Max(1, span.StartLine - contextLines);
        var last = Math.Min(LineStarts.Count, span.StartLine + contextLines);
        var lines = new List<string>();
        for (var l = first; l <= last; l++)
        {
            var text = GetLineText(l);
            var marker = l == span.StartLine ? ">" : " ";
            lines.Add($"{marker} {l,4} | {text}");
            if (l == span.StartLine)
            {
                var caretCount = Math.Max(1, span.Length);
                var prefix = new string(' ', Math.Max(0, span.StartColumn - 1));
                lines.Add($"     | {prefix}{new string('^', Math.Min(caretCount, Math.Max(1, text.Length)))}");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }
}
