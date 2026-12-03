using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>绑定节点的公共基类（带源码位置）。</summary>
public abstract class BoundNode
{
    /// <summary>源码位置（用于诊断与调试信息）。</summary>
    public SourceSpan Span { get; init; } = SourceSpan.None;
}
