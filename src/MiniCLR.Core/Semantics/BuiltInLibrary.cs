using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>
/// 内建库：声明 object / string / exception 的成员，以及代码生成器需要调用的运行时辅助方法。
///
/// 内建方法不直接实现语义，而是映射到 <see cref="IntrinsicKind"/>：
///  - 一部分由虚拟机内联执行（如 string.Length、构造 exception）；
///  - 一部分由虚拟机通过宿主 .NET（C# 侧）执行（如 Substring、ToUpper）；
///  - 编译器辅助方法（$print、$format 等）由字节码生成器生成方法体。
/// </summary>
public static class BuiltInLibrary
{
    /// <summary>
    /// string 的方法声明（含重载）。方法表以「方法名/参数个数」为键，保证唯一。
    /// </summary>
    private static readonly Dictionary<string, MethodSymbol> StringMethods = new(StringComparer.Ordinal);

    /// <summary>取得 string 的内建方法（如 <c>string.Substring/2</c>）。</summary>
    internal static MethodSymbol StringMethod(string name, int parameterCount) =>
        StringMethods[name + "/" + parameterCount];

    /// <summary>取得类型（含基类）可用的构造函数。</summary>
    internal static MethodSymbol? FindBaseConstructor(ClassInfo baseType)
    {
        for (var type = baseType; type != null; type = type.BaseType)
        {
            if (type.Constructor is not null)
            {
                return type.Constructor;
            }
        }

        return null;
    }

    /// <summary>声明内建类型的方法（在创建 object / string / exception 之后调用）。</summary>
    internal static void DeclareMethods(Compilation compilation, ClassInfo objectType, ClassInfo stringType, ClassInfo exceptionType)
    {
        _ = objectType;

        MethodSymbol Declare(ClassInfo owner, string name, TypeSymbol returnType, IntrinsicKind kind, params (string Name, TypeSymbol Type)[] parameters)
        {
            var symbol = new MethodSymbol(owner, name, returnType, isStatic: true)
            {
                Parameters = parameters.Select(p => new ParameterSymbol(p.Name, p.Type, SourceSpan.None)).ToList(),
                Span = SourceSpan.None,
                Intrinsic = kind,
            };

            compilation.AddMethod(owner.Name + "." + name + "/" + parameters.Length, symbol);
            return symbol;
        }

        // ---- exception ----
        var exceptionMethodTable = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);
        MethodSymbol DeclareException(string name, TypeSymbol returnType, IntrinsicKind kind, params (string Name, TypeSymbol Type)[] parameters)
        {
            var symbol = new MethodSymbol(exceptionType, name, returnType, isStatic: false)
            {
                Parameters = parameters.Select(p => new ParameterSymbol(p.Name, p.Type, SourceSpan.None)).ToList(),
                Span = SourceSpan.None,
                Intrinsic = kind,
            };
            exceptionMethodTable[name] = symbol;
            compilation.AddMethod("exception." + name + "/" + parameters.Length, symbol);
            return symbol;
        }

        var exceptionCtor = DeclareException(MethodSymbol.ConstructorName, TypeSymbol.Void, IntrinsicKind.ExceptionConstructor, ("message", TypeSymbol.String));
        exceptionType.Constructor = exceptionCtor;
        DeclareException("Message", TypeSymbol.String, IntrinsicKind.ExceptionMessage);
        exceptionType.Methods = exceptionMethodTable;

        // ---- string ----
        var stringMethodTable = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);
        MethodSymbol DeclareString(string name, TypeSymbol returnType, IntrinsicKind kind, params (string Name, TypeSymbol Type)[] parameters)
        {
            var symbol = new MethodSymbol(stringType, name, returnType, isStatic: false)
            {
                Parameters = parameters.Select(p => new ParameterSymbol(p.Name, p.Type, SourceSpan.None)).ToList(),
                Span = SourceSpan.None,
                Intrinsic = kind,
            };
            stringMethodTable[name] = symbol;
            StringMethods[name + "/" + parameters.Length] = symbol;
            compilation.AddMethod("string." + name + "/" + parameters.Length, symbol);
            return symbol;
        }

        DeclareString("Length", TypeSymbol.Int, IntrinsicKind.StringLength);
        DeclareString("IsNullOrEmpty", TypeSymbol.Bool, IntrinsicKind.StringIsNullOrEmpty, ("value", TypeSymbol.String));
        DeclareString("Substring", TypeSymbol.String, IntrinsicKind.StringSubstring1, ("start", TypeSymbol.Int));
        DeclareString("Substring", TypeSymbol.String, IntrinsicKind.StringSubstring2, ("start", TypeSymbol.Int), ("length", TypeSymbol.Int));
        DeclareString("ToUpper", TypeSymbol.String, IntrinsicKind.StringToUpper);
        DeclareString("ToLower", TypeSymbol.String, IntrinsicKind.StringToLower);
        DeclareString("Trim", TypeSymbol.String, IntrinsicKind.StringTrim);
        DeclareString("IndexOf", TypeSymbol.Int, IntrinsicKind.StringIndexOf, ("value", TypeSymbol.String));
        DeclareString("Contains", TypeSymbol.Bool, IntrinsicKind.StringContains, ("value", TypeSymbol.String));
        DeclareString("StartsWith", TypeSymbol.Bool, IntrinsicKind.StringStartsWith, ("value", TypeSymbol.String));
        DeclareString("EndsWith", TypeSymbol.Bool, IntrinsicKind.StringEndsWith, ("value", TypeSymbol.String));
        DeclareString("Replace", TypeSymbol.String, IntrinsicKind.StringReplace, ("oldValue", TypeSymbol.String), ("newValue", TypeSymbol.String));
        DeclareString("Split", TypeSymbol.MakeArray(TypeSymbol.String), IntrinsicKind.StringSplit, ("separator", TypeSymbol.Char));

        stringType.Methods = stringMethodTable;
    }

    /// <summary>声明编译器生成的辅助方法（方法体由代码生成器生成）。</summary>
    internal static void DeclareGeneratedMethods(Compilation compilation)
    {
        var root = compilation.ObjectType;
        var generated = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);

        MethodSymbol Declare(string name, TypeSymbol returnType, IntrinsicKind kind, params (string Name, TypeSymbol Type)[] parameters)
        {
            var symbol = new MethodSymbol(root, name, returnType, isStatic: true)
            {
                Parameters = parameters.Select(p => new ParameterSymbol(p.Name, p.Type, SourceSpan.None)).ToList(),
                Span = SourceSpan.None,
                Intrinsic = kind,
            };
            generated[name] = symbol;
            compilation.AddMethod(name, symbol);
            return symbol;
        }

        compilation.PrintInt = Declare("$print_int", TypeSymbol.Void, IntrinsicKind.PrintInt, ("value", TypeSymbol.Int));
        compilation.PrintFloat = Declare("$print_float", TypeSymbol.Void, IntrinsicKind.PrintFloat, ("value", TypeSymbol.Float));
        compilation.PrintChar = Declare("$print_char", TypeSymbol.Void, IntrinsicKind.PrintChar, ("value", TypeSymbol.Char));
        compilation.PrintBool = Declare("$print_bool", TypeSymbol.Void, IntrinsicKind.PrintBool, ("value", TypeSymbol.Bool));
        compilation.PrintString = Declare("$print_string", TypeSymbol.Void, IntrinsicKind.PrintString, ("value", TypeSymbol.String));

        compilation.FormatInt = Declare("$format_int", TypeSymbol.String, IntrinsicKind.FormatInt, ("value", TypeSymbol.Int));
        compilation.FormatFloat = Declare("$format_float", TypeSymbol.String, IntrinsicKind.FormatFloat, ("value", TypeSymbol.Float));
        compilation.FormatChar = Declare("$format_char", TypeSymbol.String, IntrinsicKind.FormatChar, ("value", TypeSymbol.Char));
        compilation.FormatBool = Declare("$format_bool", TypeSymbol.String, IntrinsicKind.FormatBool, ("value", TypeSymbol.Bool));
        compilation.FormatReference = Declare("$format_ref", TypeSymbol.String, IntrinsicKind.FormatReference, ("value", TypeSymbol.Object));

        compilation.RuntimeStringFormat = Declare("$string_format", TypeSymbol.String, IntrinsicKind.StringFormat, ("args", TypeSymbol.MakeArray(TypeSymbol.String)));
        compilation.RuntimeCharToString = Declare("$char_to_string", TypeSymbol.String, IntrinsicKind.CharToString, ("value", TypeSymbol.Char));
        compilation.RuntimeArrayClear = Declare("$array_clear", TypeSymbol.Void, IntrinsicKind.ArrayClear, ("array", TypeSymbol.Object));
        compilation.RuntimeStringEquals = Declare("$string_equals", TypeSymbol.Bool, IntrinsicKind.StringEquals, ("left", TypeSymbol.String), ("right", TypeSymbol.String));

        compilation.RuntimeDivZero = Declare("$div_zero", TypeSymbol.Void, IntrinsicKind.DivZero);
        compilation.RuntimeStackOverflow = Declare("$stack_overflow", TypeSymbol.Void, IntrinsicKind.StackOverflow);
        compilation.RuntimeNullRef = Declare("$null_ref", TypeSymbol.Void, IntrinsicKind.NullReference);
        compilation.RuntimeIndexOutOfRange = Declare("$index_range", TypeSymbol.Void, IntrinsicKind.IndexOutOfRange);
        compilation.RuntimeAssert = Declare("$assert", TypeSymbol.Void, IntrinsicKind.Assert, ("condition", TypeSymbol.Bool));

        _ = generated;
    }
}

/// <summary>内建成员的运行时实现种类。非内建成员为 <see cref="None"/>。</summary>
public enum IntrinsicKind
{
    /// <summary>非内建成员。</summary>
    None,

    // ---- exception ----
    /// <summary>exception(构造)：保存消息。</summary>
    ExceptionConstructor,

    /// <summary>exception.Message。</summary>
    ExceptionMessage,

    // ---- string ----
    /// <summary>string.Length。</summary>
    StringLength,

    /// <summary>string.IsNullOrEmpty。</summary>
    StringIsNullOrEmpty,

    /// <summary>string.Substring(start)。</summary>
    StringSubstring1,

    /// <summary>string.Substring(start, length)。</summary>
    StringSubstring2,

    /// <summary>string.ToUpper。</summary>
    StringToUpper,

    /// <summary>string.ToLower。</summary>
    StringToLower,

    /// <summary>string.Trim。</summary>
    StringTrim,

    /// <summary>string.IndexOf(value)。</summary>
    StringIndexOf,

    /// <summary>string.Contains(value)。</summary>
    StringContains,

    /// <summary>string.StartsWith(value)。</summary>
    StringStartsWith,

    /// <summary>string.EndsWith(value)。</summary>
    StringEndsWith,

    /// <summary>string.Replace(old, new)。</summary>
    StringReplace,

    /// <summary>string.Split(char)。</summary>
    StringSplit,

    /// <summary>$string_equals：按内容比较两个字符串。</summary>
    StringEquals,

    // ---- 编译器生成的辅助方法 ----
    /// <summary>$print_int。</summary>
    PrintInt,

    /// <summary>$print_float。</summary>
    PrintFloat,

    /// <summary>$print_char。</summary>
    PrintChar,

    /// <summary>$print_bool。</summary>
    PrintBool,

    /// <summary>$print_string。</summary>
    PrintString,

    /// <summary>$format_int：int → string。</summary>
    FormatInt,

    /// <summary>$format_float：float → string。</summary>
    FormatFloat,

    /// <summary>$format_char：char → string。</summary>
    FormatChar,

    /// <summary>$format_bool：bool → string。</summary>
    FormatBool,

    /// <summary>$format_ref：引用值 → string（null 显示为 "null"）。</summary>
    FormatReference,

    /// <summary>$char_to_string：char → string。</summary>
    CharToString,

    /// <summary>$string_format：模板 + 参数 → string。</summary>
    StringFormat,

    /// <summary>$array_clear：数组清零。</summary>
    ArrayClear,

    /// <summary>$assert：断言失败抛出异常。</summary>
    Assert,

    // ---- 运行时异常辅助 ----
    /// <summary>$div_zero。</summary>
    DivZero,

    /// <summary>$stack_overflow。</summary>
    StackOverflow,

    /// <summary>$null_ref。</summary>
    NullReference,

    /// <summary>$index_range。</summary>
    IndexOutOfRange,
}
