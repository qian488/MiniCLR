using MiniCLR.Core.Semantics;

namespace MiniCLR.Core.Bytecode;

/// <summary>
/// 程序级登记表：类型信息、方法表、常量池与入口点。
/// 方法索引在代码生成阶段分配；所有被调用的方法（用户方法、构造函数、访问器、
/// 编译器生成的运行时辅助方法）都会登记到方法表，保证索引与虚拟机映像一致。
/// </summary>
public sealed class ImageData
{
    private readonly List<TypeSymbol> _typeInfos = new();
    private readonly Dictionary<TypeSymbol, int> _typeIndex = new(ReferenceEqualityComparer.Instance);
    private readonly List<MethodSymbol> _methods = new();
    private readonly Dictionary<MethodSymbol, int> _methodIndex = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _strings = new();
    private readonly Dictionary<string, int> _stringIndex = new(StringComparer.Ordinal);
    private readonly List<double> _doubles = new();
    private readonly Dictionary<double, int> _doubleIndex = new();

    /// <summary>类型信息表（索引即运行时对象头中记录的类型索引）。</summary>
    public IReadOnlyList<TypeSymbol> TypeInfos => _typeInfos;

    /// <summary>方法表（按索引）。</summary>
    public IReadOnlyList<MethodSymbol> Methods => _methods;

    /// <summary>字符串常量池。</summary>
    public IReadOnlyList<string> Strings => _strings;

    /// <summary>浮点常量池。</summary>
    public IReadOnlyList<double> Doubles => _doubles;

    /// <summary>取得（或分配）类型引用的索引；null 或错误类型为 -1。</summary>
    public int GetTypeInfoIndex(TypeSymbol? type)
    {
        if (type is null || type.IsErrorType() || type.IsVoid)
        {
            return -1;
        }

        if (_typeIndex.TryGetValue(type, out var index))
        {
            return index;
        }

        index = _typeInfos.Count;
        _typeInfos.Add(type);
        _typeIndex.Add(type, index);
        return index;
    }

    /// <summary>取得（或分配）方法索引。</summary>
    public int GetMethodIndex(MethodSymbol method)
    {
        if (_methodIndex.TryGetValue(method, out var index))
        {
            return index;
        }

        index = _methods.Count;
        _methods.Add(method);
        _methodIndex[method] = index;
        return index;
    }

    /// <summary>取得给定方法的方法索引；不存在时返回 -1。</summary>
    public int IndexOf(MethodSymbol method) => _methodIndex.TryGetValue(method, out var index) ? index : -1;

    /// <summary>取得（或分配）字符串常量索引。</summary>
    public int GetStringIndex(string value)
    {
        if (_stringIndex.TryGetValue(value, out var index))
        {
            return index;
        }

        index = _strings.Count;
        _strings.Add(value);
        _stringIndex.Add(value, index);
        return index;
    }

    /// <summary>取得（或分配）浮点常量索引。</summary>
    public int GetDoubleIndex(double value)
    {
        if (_doubleIndex.TryGetValue(value, out var index))
        {
            return index;
        }

        index = _doubles.Count;
        _doubles.Add(value);
        _doubleIndex.Add(value, index);
        return index;
    }
}

/// <summary>编译产物：可交给虚拟机执行的程序。</summary>
public sealed class CompiledProgram
{
    /// <summary>编译环境（类型元数据与方法表）。</summary>
    public required Compilation Compilation { get; init; }

    /// <summary>程序级登记表（类型表、方法表、常量池）。</summary>
    public required ImageData Image { get; init; }

    /// <summary>方法 → 字节码方法体（与 <see cref="ImageData.Methods"/> 的索引一一对应）。</summary>
    public required IReadOnlyList<MethodBody> Methods { get; init; }

    /// <summary>程序入口方法。</summary>
    public MethodSymbol EntryPoint => Compilation.EntryPoint!;
}
