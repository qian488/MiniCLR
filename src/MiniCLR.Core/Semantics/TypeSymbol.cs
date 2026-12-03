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
/// 编译期类型。类型是结构相等且 interned 的：同名类型在整个编译会话中只有同一个实例，
/// 因此可以安全地用引用相等做快速比较。
/// </summary>
public sealed class TypeSymbol
{
    private static readonly Dictionary<string, TypeSymbol> Cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<TypeSymbol, TypeSymbol> ArrayCache = new();
    private static readonly object Sync = new();

    private TypeSymbol(string name, TypeKind kind, int slotCount = 0)
    {
        Name = name;
        Kind = kind;
        SlotCount = slotCount;
        _isIdentity = kind is TypeKind.Nullable or TypeKind.Array;
        _identity = this;
    }

    /// <summary>
    /// 用于「同一类型」判定的代表实例：内建标量与数组返回自身，其余引用类型返回本类型对象，
    /// 该对象在 intern 表中代表这个类型（用户类型与内置类型类信息不会被重新 intern）。
    /// </summary>
    private TypeSymbol? _identity;

    private readonly bool _isIdentity;

    /// <summary>类型同一性判定的代表实例。</summary>
    public TypeSymbol Identity
    {
        get
        {
            if (!_isIdentity)
            {
                throw new InvalidOperationException("引用类型 " + Name + " 尚未绑定类信息。");
            }

            return _identity!;
        }
    }

    /// <summary>类型的源码显示名。</summary>
    public string Name { get; }

    /// <summary>运行时表示类别。</summary>
    public TypeKind Kind { get; }

    /// <summary>对象实例中该类型值占用的槽位数（int = 1，float = 2，引用 = 1，数组 = 1）。</summary>
    public int SlotCount { get; }

    /// <summary>是否为 int。</summary>
    public bool IsInt => ReferenceEquals(this, Int);

    /// <summary>是否为 float。</summary>
    public bool IsFloat => ReferenceEquals(this, Float);

    /// <summary>是否为 bool。</summary>
    public bool IsBool => ReferenceEquals(this, Bool);

    /// <summary>是否为 char。</summary>
    public bool IsChar => ReferenceEquals(this, Char);

    /// <summary>是否为 string。</summary>
    public bool IsString => ReferenceEquals(this, String);

    /// <summary>是否为 void。</summary>
    public bool IsVoid => ReferenceEquals(this, Void);

    /// <summary>是否为 int / float / bool / char 之一。</summary>
    public bool IsNullablePrimitive => Kind == TypeKind.Nullable;

    /// <summary>是否为数组类型。</summary>
    public bool IsArray => Kind == TypeKind.Array;

    /// <summary>数组元素类型；非数组时为 <c>null</c>。</summary>
    public TypeSymbol? ElementType { get; private set; }

    /// <summary>是否通过引用保存（数组与引用类型）。</summary>
    public bool IsReferenceLike => Kind is TypeKind.Reference or TypeKind.Array;

    /// <summary>是否可以从 <paramref name="value"/> 隐式赋值给本类型的变量。</summary>
    public bool IsAssignableFrom(TypeSymbol value)
    {
        if (ReferenceEquals(this, value))
        {
            return true;
        }

        if (ReferenceEquals(value, Null))
        {
            return IsReferenceLike;
        }

        // int 可以隐式转换为 float。
        if (IsFloat && value.IsInt)
        {
            return true;
        }

        // 引用类型之间存在继承关系时允许（子类 → 父类 / 接口）。
        if (Kind == TypeKind.Reference && value.Kind == TypeKind.Reference)
        {
            return value.ClassInfo is { } info && ClassHierarchy.IsDerivedFromOrImplements(info, ClassInfo!);
        }

        return false;
    }

    /// <summary>是否为数值类型（int 或 float）。</summary>
    public bool IsNumeric => IsInt || IsFloat;

    /// <summary>是否为整数类型（int 或 char：char 参与整数运算）。</summary>
    public bool IsIntegral => IsInt || IsChar;

    /// <summary>
    /// 该类型对应的用户定义类型信息；内建类型、数组为 <c>null</c>。
    /// 对于 string，为内建的 string 类信息（提供 Substring、ToUpper 等方法）。
    /// </summary>
    public ClassInfo? ClassInfo { get; internal set; }

    /// <summary>设置类信息（只在编译器初始化阶段调用一次）。</summary>
    internal void SetClassInfo(ClassInfo info)
    {
        ClassInfo = info;
        _identity = ClassInfo.Type;
    }

    /// <inheritdoc />
    public override string ToString() => Name;

    // ------------------------------------------------------------ 内建类型实例 ------------------------------------------------------------

    /// <summary>void。</summary>
    public static readonly TypeSymbol Void = GetOrCreate("void", TypeKind.Void);

    /// <summary>int。</summary>
    public static readonly TypeSymbol Int = GetOrCreate("int", TypeKind.Nullable, 1);

    /// <summary>float。</summary>
    public static readonly TypeSymbol Float = GetOrCreate("float", TypeKind.Nullable, 2);

    /// <summary>bool。</summary>
    public static readonly TypeSymbol Bool = GetOrCreate("bool", TypeKind.Nullable, 1);

    /// <summary>char。</summary>
    public static readonly TypeSymbol Char = GetOrCreate("char", TypeKind.Nullable, 1);

    /// <summary>string。</summary>
    public static readonly TypeSymbol String = GetOrCreate("string", TypeKind.Reference, 1);

    /// <summary>null 字面量的类型（可赋给任何引用类型 / 数组）。</summary>
    public static readonly TypeSymbol Null = GetOrCreate("<null>", TypeKind.Reference, 1);

    /// <summary>无法确定的类型（错误恢复时使用，参与运算时不报错）。</summary>
    public static readonly TypeSymbol Error = GetOrCreate("<error>", TypeKind.Nullable, 1);

    /// <summary>object：所有类的根类型。</summary>
    public static readonly TypeSymbol Object = GetOrCreate("object", TypeKind.Reference, 1);

    /// <summary>exception：可抛出 / 可捕获的异常类型。</summary>
    public static readonly TypeSymbol Exception = GetOrCreate("exception", TypeKind.Reference, 1);

    /// <summary>取得（或创建）名为 <c>name</c> 的引用类型。</summary>
    public static TypeSymbol ReferenceType(string name) => GetOrCreate(name, TypeKind.Reference, 1);

    /// <summary>取得 <paramref name="element"/> 的数组类型。</summary>
    public static TypeSymbol MakeArray(TypeSymbol element)
    {
        lock (Sync)
        {
            if (ArrayCache.TryGetValue(element, out var existing))
            {
                return existing;
            }

            var array = GetOrCreate(element.Name + "[]", TypeKind.Array, 1);
            array.ElementType = element;
            ArrayCache[element] = array;
            return array;
        }
    }

    private static TypeSymbol GetOrCreate(string name, TypeKind kind, int slotCount = 0)
    {
        lock (Sync)
        {
            if (Cache.TryGetValue(name, out var existing))
            {
                return existing;
            }

            var created = new TypeSymbol(name, kind, slotCount);
            Cache[name] = created;
            return created;
        }
    }
}
