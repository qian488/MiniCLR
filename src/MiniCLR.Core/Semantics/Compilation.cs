using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>
/// 一次编译/运行会话的全局类型环境：
///  - 全部类型元数据（用户类型 + 内建 object / string / exception）；
///  - 内建方法的引用（由语义分析调用、代码生成展开）；
///  - 各类型的方法表（含虚方法槽位分配与继承）；
///  - 类型静态初始化状态（运行时使用）。
/// </summary>
public sealed class Compilation
{
    private readonly Dictionary<string, MethodSymbol> _methods = new(StringComparer.Ordinal);

    private Compilation(IReadOnlyList<ClassInfo> ordered)
    {
        OrderedTypes = ordered;
    }

    /// <summary>按继承顺序排列的全部类型（基类在前）。</summary>
    public IReadOnlyList<ClassInfo> OrderedTypes { get; }

    /// <summary>类型名 → 类型信息。</summary>
    public IReadOnlyDictionary<string, ClassInfo> Types { get; private set; } =
        new Dictionary<string, ClassInfo>(StringComparer.Ordinal);

    /// <summary>object 根类型。</summary>
    public ClassInfo ObjectType { get; private set; } = null!;

    /// <summary>string 内建类型。</summary>
    public ClassInfo StringType { get; private set; } = null!;

    /// <summary>exception 内建类型。</summary>
    public ClassInfo ExceptionType { get; private set; } = null!;

    // ---------------------------------------------------------------- 内建方法引用 ----------------------------------------------------------------

    public MethodSymbol PrintInt { get; internal set; } = null!;
    public MethodSymbol PrintFloat { get; internal set; } = null!;
    public MethodSymbol PrintChar { get; internal set; } = null!;
    public MethodSymbol PrintBool { get; internal set; } = null!;
    public MethodSymbol PrintString { get; internal set; } = null!;

    public MethodSymbol FormatInt { get; internal set; } = null!;
    public MethodSymbol FormatFloat { get; internal set; } = null!;
    public MethodSymbol FormatChar { get; internal set; } = null!;
    public MethodSymbol FormatBool { get; internal set; } = null!;
    public MethodSymbol FormatReference { get; internal set; } = null!;

    public MethodSymbol RuntimeStringFormat { get; internal set; } = null!;
    public MethodSymbol RuntimeCharToString { get; internal set; } = null!;
    public MethodSymbol RuntimeArrayClear { get; internal set; } = null!;
    public MethodSymbol RuntimeStringEquals { get; internal set; } = null!;

    public MethodSymbol RuntimeDivZero { get; internal set; } = null!;
    public MethodSymbol RuntimeStackOverflow { get; internal set; } = null!;
    public MethodSymbol RuntimeNullRef { get; internal set; } = null!;
    public MethodSymbol RuntimeIndexOutOfRange { get; internal set; } = null!;
    public MethodSymbol RuntimeAssert { get; internal set; } = null!;

    // ---------------------------------------------------------------- 绑定结果 ----------------------------------------------------------------

    /// <summary>语义分析产物：方法与绑定体。</summary>
    internal Dictionary<MethodSymbol, SemanticAnalyzer.BoundMethod> BoundMethodBodies { get; } = new();

    /// <summary>程序入口（顶层语句所在的隐式 main）。</summary>
    public MethodSymbol? EntryPoint { get; internal set; }

    /// <summary>程序级诊断（语义分析与代码生成阶段写入）。</summary>
    public DiagnosticBag Diagnostics { get; } = new();

    /// <summary>查找类型；不存在返回 <c>null</c>。</summary>
    public ClassInfo? FindType(string name) => Types.TryGetValue(name, out var info) ? info : null;

    internal IReadOnlyList<string> Imports { get; set; } = Array.Empty<string>();

    internal ClassInfo? FindType(string name, ClassInfo? context) =>
        FindType(QualifyTypeName(name, context?.Declaration?.Namespace, Types.ContainsKey, Imports));

    internal static string QualifyTypeName(string name, string? namespaceName, Func<string, bool> exists, IReadOnlyList<string>? imports = null)
    {
        while (!string.IsNullOrEmpty(namespaceName))
        {
            var qualified = namespaceName + "." + name;
            if (exists(qualified))
            {
                return qualified;
            }

            var separator = namespaceName.LastIndexOf('.');
            namespaceName = separator < 0 ? null : namespaceName[..separator];
        }

        if (exists(name) || imports is null) return name;

        string? match = null;
        foreach (var imported in imports)
        {
            var candidate = imported + "." + name;
            if (!exists(candidate)) continue;
            if (match is not null) return name; // 两个导入均匹配时，由调用方报告未能唯一解析类型。
            match = candidate;
        }

        return match ?? name;
    }

    /// <summary>按「类型名.方法名/参数个数」查找方法。</summary>
    public MethodSymbol? FindMethod(string qualifiedName) =>
        _methods.TryGetValue(qualifiedName, out var method) ? method : null;

    /// <summary>创建构建器。</summary>
    internal static CompilationBuilder CreateBuilder(DiagnosticBag diagnostics) => new(diagnostics);

    /// <summary>由构建器创建实例。</summary>
    internal static Compilation CreateInternal(IReadOnlyList<ClassInfo> ordered) => new(ordered);

    internal void SetTypes(IReadOnlyDictionary<string, ClassInfo> types) => Types = types;

    internal void AddSyntheticType(ClassInfo type)
    {
        ((List<ClassInfo>)OrderedTypes).Add(type);
    }

    internal void SetBuiltInRoots(ClassInfo objectType, ClassInfo stringType, ClassInfo exceptionType)
    {
        ObjectType = objectType;
        StringType = stringType;
        ExceptionType = exceptionType;
    }

    internal void AddMethod(string qualifiedName, MethodSymbol method) => _methods.TryAdd(qualifiedName, method);

    /// <summary>全部已登记方法（按名字）。</summary>
    internal IEnumerable<MethodSymbol> RegisteredMethods => _methods.Values;

    internal void AttachBuiltInMethods()
    {
        PrintInt = _methods["$print_int"];
        PrintFloat = _methods["$print_float"];
        PrintChar = _methods["$print_char"];
        PrintBool = _methods["$print_bool"];
        PrintString = _methods["$print_string"];

        FormatInt = _methods["$format_int"];
        FormatFloat = _methods["$format_float"];
        FormatChar = _methods["$format_char"];
        FormatBool = _methods["$format_bool"];
        FormatReference = _methods["$format_ref"];

        RuntimeStringFormat = _methods["$string_format"];
        RuntimeCharToString = _methods["$char_to_string"];
        RuntimeArrayClear = _methods["$array_clear"];
        RuntimeStringEquals = _methods["$string_equals"];

        RuntimeDivZero = _methods["$div_zero"];
        RuntimeStackOverflow = _methods["$stack_overflow"];
        RuntimeNullRef = _methods["$null_ref"];
        RuntimeIndexOutOfRange = _methods["$index_range"];
        RuntimeAssert = _methods["$assert"];
    }
}
