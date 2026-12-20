using System.Collections.Concurrent;
using MiniCLR.Core.Ast;

namespace MiniCLR.Core.Semantics;

/// <summary>类型在运行时的表示类别，决定值如何存储与比较。</summary>
public enum TypeKind
{
    /// <summary>没有值（方法返回类型）。</summary>
    Void,

    /// <summary>可空内建类型（int / float / bool / char）。</summary>
    Nullable,

    /// <summary>不可空引用类型（string 与用户定义的类 / 接口 / exception）。</summary>
    Reference,

    /// <summary>数组。</summary>
    Array,
}

/// <summary>
/// 编译期类型。每次编译独立持有引用类型，同一类型的数组只创建一个实例。
/// </summary>
public sealed class TypeSymbol
{
    private TypeSymbol? _arrayType;

    private TypeSymbol(string name, TypeKind kind, int slotCount = 0)
    {
        Name = name;
        Kind = kind;
        SlotCount = slotCount;
    }

    /// <summary>类型同一性判定的代表实例。</summary>
    public TypeSymbol Identity => Kind is TypeKind.Nullable or TypeKind.Array || ClassInfo is not null
        ? this
        : throw new InvalidOperationException("类型 " + Name + " 尚未绑定类信息。");

    /// <summary>类型的源码显示名。</summary>
    public string Name { get; }

    /// <summary>运行时表示类别。</summary>
    public TypeKind Kind { get; }

    /// <summary>对象实例中该类型值占用的槽位数（int = 1，float = 2，引用 = 1，数组 = 1）。</summary>
    public int SlotCount { get; internal set; }

    /// <summary>是否为 int。</summary>
    public bool IsInt => ReferenceEquals(this, Int);

    public bool IsEnum => ClassInfo?.IsEnum == true;
    public bool IsStruct => ClassInfo?.IsStruct == true;

    /// <summary>是否为 float。</summary>
    public bool IsFloat => ReferenceEquals(this, Float);

    /// <summary>是否为 bool。</summary>
    public bool IsBool => ReferenceEquals(this, Bool);

    /// <summary>是否为 char。</summary>
    public bool IsChar => ReferenceEquals(this, Char);

    /// <summary>是否为 string。</summary>
    public bool IsString => Kind == TypeKind.Reference && Name == String.Name;

    /// <summary>是否为 void。</summary>
    public bool IsVoid => ReferenceEquals(this, Void);

    /// <summary>是否为 int / float / bool / char 之一。</summary>
    public bool IsNullablePrimitive => Kind == TypeKind.Nullable;

    /// <summary>是否为数组类型。</summary>
    public bool IsArray => Kind == TypeKind.Array;

    /// <summary>数组元素类型；非数组时为 <c>null</c>。</summary>
    public TypeSymbol? ElementType { get; private init; }

    /// <summary>是否通过引用保存（数组与引用类型）。</summary>
    public bool IsReferenceLike => Kind is TypeKind.Reference or TypeKind.Array;

    /// <summary>是否可以从 <paramref name="value"/> 隐式赋值给本类型的变量。</summary>
    public bool IsAssignableFrom(TypeSymbol value) => IsAssignableFrom(value, variancePath: null);

    private bool IsAssignableFrom(TypeSymbol value, HashSet<(ClassInfo Target, ClassInfo Source)>? variancePath)
    {
        if (ReferenceEquals(this, value))
        {
            return true;
        }

        if (value.IsStruct)
        {
            return Kind == TypeKind.Reference && Name == Object.Name ||
                ClassInfo is { IsInterface: true } targetInterface && value.ClassInfo is { } structType &&
                ClassHierarchy.IsDerivedFromOrImplements(structType, targetInterface);
        }

        if (IsEnum || value.IsEnum || IsStruct) return false;

        if (ReferenceEquals(value, Null))
        {
            return IsReferenceLike;
        }

        if (Kind == TypeKind.Reference && Name == Object.Name && value.IsReferenceLike)
        {
            return true;
        }

        // int 可以隐式转换为 float。
        if (IsFloat && value.IsInt)
        {
            return true;
        }

        // 引用类型之间存在继承关系时允许（子类 → 父类 / 接口）。
        if (ClassInfo is { } target && value.ClassInfo is { } source)
        {
            if (ClassHierarchy.IsDerivedFromOrImplements(source, target) || IsVariantAssignableFrom(target, source, variancePath))
            {
                return true;
            }

            if (target.IsInterface && target.GenericTemplateName is not null)
            {
                foreach (var inherited in source.AllInterfaces)
                {
                    if (IsVariantAssignableFrom(target, inherited, variancePath)) return true;
                }
            }
        }

        return false;
    }

    private static bool IsVariantAssignableFrom(ClassInfo target, ClassInfo source, HashSet<(ClassInfo Target, ClassInfo Source)>? path)
    {
        if (!(target.IsDelegate || target.IsInterface) || target.GenericTemplateName is null ||
            source.GenericTemplateName != target.GenericTemplateName ||
            target.Declaration is not { } declaration || !ReferenceEquals(declaration, source.Declaration) ||
            declaration.TypeParameterVariances.Count == 0)
        {
            return false;
        }

        path ??= new();
        if (!path.Add((target, source))) return false;
        try
        {
            for (var i = 0; i < declaration.TypeParameters.Count; i++)
            {
                var name = declaration.TypeParameters[i];
                var to = target.TypeBindings[name];
                var from = source.TypeBindings[name];
                if (ReferenceEquals(to, from)) continue;
                if (!to.IsReferenceLike || !from.IsReferenceLike) return false;

                var variance = declaration.TypeParameterVariances[i];
                if (!(variance switch
                    {
                        TypeParameterVariance.Covariant => to.IsAssignableFrom(from, path),
                        TypeParameterVariance.Contravariant => from.IsAssignableFrom(to, path),
                        _ => false,
                    }))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            path.Remove((target, source));
        }
    }

    /// <summary>是否为数值类型（int 或 float）。</summary>
    public bool IsNumeric => IsInt || IsFloat;

    /// <summary>是否为整数类型（int 或 char：char 参与整数运算）。</summary>
    public bool IsIntegral => IsInt || IsChar;

    /// <summary>
    /// 该类型对应的用户定义类型信息；内建类型、数组为 <c>null</c>。
    /// 对于 string，为内建的 string 类信息（提供 Substring、ToUpper 等方法）。
    /// </summary>
    public ClassInfo? ClassInfo { get; private set; }

    /// <summary>设置类信息（只在编译器初始化阶段调用一次）。</summary>
    internal static TypeSymbol CreateClassType(ClassInfo info) =>
        new(info.Name, info.IsEnum || info.IsStruct ? TypeKind.Nullable : TypeKind.Reference, 1) { ClassInfo = info };

    /// <summary>值表示中的托管引用槽位，相对于值起点。</summary>
    public IReadOnlyList<int> ReferenceSlotOffsets => IsReferenceLike ? ReferenceOffsetZero : ClassInfo?.IsStruct == true ? ClassInfo.ValueReferenceSlots : Array.Empty<int>();

    private static readonly int[] ReferenceOffsetZero = { 0 };

    /// <inheritdoc />
    public override string ToString() => Name;

    // ------------------------------------------------------------ 内建类型实例 ------------------------------------------------------------

    /// <summary>void。</summary>
    public static readonly TypeSymbol Void = new("void", TypeKind.Void);

    /// <summary>int。</summary>
    public static readonly TypeSymbol Int = new("int", TypeKind.Nullable, 1);

    /// <summary>float。</summary>
    public static readonly TypeSymbol Float = new("float", TypeKind.Nullable, 2);

    /// <summary>bool。</summary>
    public static readonly TypeSymbol Bool = new("bool", TypeKind.Nullable, 1);

    /// <summary>char。</summary>
    public static readonly TypeSymbol Char = new("char", TypeKind.Nullable, 1);

    /// <summary>string。</summary>
    public static readonly TypeSymbol String = new("string", TypeKind.Reference, 1);

    /// <summary>null 字面量的类型（可赋给任何引用类型 / 数组）。</summary>
    public static readonly TypeSymbol Null = new("<null>", TypeKind.Reference, 1);

    /// <summary>无法确定的类型（错误恢复时使用，参与运算时不报错）。</summary>
    public static readonly TypeSymbol Error = new("<error>", TypeKind.Nullable, 1);

    /// <summary>object：所有类的根类型。</summary>
    public static readonly TypeSymbol Object = new("object", TypeKind.Reference, 1);

    /// <summary>exception：可抛出 / 可捕获的异常类型。</summary>
    public static readonly TypeSymbol Exception = new("exception", TypeKind.Reference, 1);

    /// <summary>取得（或创建）尚未绑定到编译环境的类型。</summary>
    public static TypeSymbol ReferenceType(string name) => UnboundTypes.ByName.GetOrAdd(
        name, static typeName => new TypeSymbol(typeName, TypeKind.Reference, 1));

    private static class UnboundTypes
    {
        internal static readonly ConcurrentDictionary<string, TypeSymbol> ByName = new(
            new[] { Void, Int, Float, Bool, Char, String, Null, Error, Object, Exception }
                .Select(type => new KeyValuePair<string, TypeSymbol>(type.Name, type)),
            StringComparer.Ordinal);
    }

    /// <summary>取得 <paramref name="element"/> 的数组类型。</summary>
    public static TypeSymbol MakeArray(TypeSymbol element)
    {
        var array = Volatile.Read(ref element._arrayType);
        if (array is not null)
        {
            return array;
        }

        array = new TypeSymbol(element.Name + "[]", TypeKind.Array, 1) { ElementType = element };
        return Interlocked.CompareExchange(ref element._arrayType, array, null) ?? array;
    }
}
