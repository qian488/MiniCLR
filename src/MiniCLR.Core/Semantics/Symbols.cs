using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>方法（包括构造函数、访问器、隐式 main）的元数据。</summary>
public sealed class MethodSymbol
{
    internal MethodSymbol(ClassInfo declaringType, string name, TypeSymbol returnType, bool isStatic)
    {
        DeclaringType = declaringType;
        Name = name;
        ReturnType = returnType;
        IsStatic = isStatic;
    }

    // 特殊方法名
    /// <summary>实例构造函数。</summary>
    public const string ConstructorName = ".ctor";

    /// <summary>基类构造函数调用。</summary>
    public const string BaseConstructorName = ".super";

    /// <summary>静态初始化器。</summary>
    public const string StaticInitializerName = ".cctor";

    /// <summary>编译器生成的实例初始化方法（处理字段 / 自动属性初始值）。</summary>
    public const string InstanceInitializerName = "$init";

    /// <summary>隐式程序入口（顶层语句）。</summary>
    public const string EntryPointName = "$main";

    /// <summary>方法名。</summary>
    public string Name { get; }

    /// <summary>声明该方法的类型。</summary>
    public ClassInfo DeclaringType { get; }

    /// <summary>返回类型。</summary>
    public TypeSymbol ReturnType { get; }

    public bool ReturnsByReference { get; init; }

    public int ReturnSlotCount => ReturnsByReference ? 2 : ReturnType.SlotCount;

    public TypeSymbol? QueryElementType { get; internal set; }

    internal TypeSymbol? AsyncResultType { get; init; }
    internal TypeSymbol BodyReturnType => AsyncResultType ?? ReturnType;
    public bool IsAsync => AsyncResultType is not null;
    public int AsyncResultSlotCount => AsyncResultType?.SlotCount ?? 0;

    /// <summary>参数列表（不含隐式的 this）。</summary>
    public IReadOnlyList<ParameterSymbol> Parameters { get; internal set; } = Array.Empty<ParameterSymbol>();

    /// <summary>方法级泛型参数名。非泛型方法为空。</summary>
    public IReadOnlyList<string> GenericTypeParameters { get; internal set; } = Array.Empty<string>();

    /// <summary>方法泛型参数绑定，模板中为占位类型，实例中为具体类型。</summary>
    public IReadOnlyDictionary<string, TypeSymbol> GenericBindings { get; internal set; } =
        new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);

    public bool IsGenericDefinition => GenericTypeParameters.Count > 0;

    public IReadOnlyList<GenericConstraint> GenericConstraints { get; internal set; } = Array.Empty<GenericConstraint>();

    internal MethodDeclaration? GenericDeclaration { get; init; }

    internal string? GenericSignatureKey { get; init; }
    internal string? GenericReturnSignature { get; init; }
    internal IReadOnlyList<string> GenericConstraintSignatures { get; init; } = Array.Empty<string>();
    internal MethodSymbol? OverriddenMethod { get; set; }
    internal MethodSymbol? ClosedGenericDefinition { get; init; }

    internal MethodSymbol GenericConstraintSource => GenericConstraints.Count == 0 && OverriddenMethod is { } parent
        ? parent.GenericConstraintSource
        : this;

    internal MethodSymbol VirtualDefinition => OverriddenMethod?.VirtualDefinition ?? this;

    /// <summary>是否为静态方法。</summary>
    public bool IsStatic { get; }

    /// <summary>实例接收者的槽宽，结构体接收者内联保存。</summary>
    public int ReceiverSlotCount => IsStatic ? 0 : HasManagedReceiver ? 2 : DeclaringType.IsStruct ? DeclaringType.Type.SlotCount : 1;

    /// <summary>普通结构体实例方法通过托管位置访问接收者。</summary>
    public bool HasManagedReceiver => !IsStatic && DeclaringType.IsStruct && !IsConstructor;

    /// <summary>是否为构造函数。</summary>
    public bool IsConstructor => Name == ConstructorName;

    /// <summary>是否为基类构造函数调用。</summary>
    public bool IsBaseConstructor => Name == BaseConstructorName;

    /// <summary>是否为静态初始化器。</summary>
    public bool IsStaticInitializer => Name == StaticInitializerName;

    /// <summary>是否为实例初始化方法。</summary>
    public bool IsInstanceInitializer => Name == InstanceInitializerName;

    /// <summary>是否为属性访问器。</summary>
    public bool IsAccessor { get; internal set; }

    /// <summary>访问器对应的属性。</summary>
    public PropertySymbol? AccessorFor { get; internal set; }

    /// <summary>方法体（AST）。</summary>
    public BlockStatement? Body { get; internal set; }

    /// <summary>是否由用户书写（而非编译器和内置方法生成）。</summary>
    public bool IsUserCode { get; internal set; }

    /// <summary>是否为虚方法（可被派生类重写）。</summary>
    public bool IsVirtual { get; internal set; }

    /// <summary>是否为重写方法。</summary>
    public bool IsOverride { get; internal set; }

    /// <summary>虚方法槽位；非虚方法为 -1。</summary>
    public int VirtualSlot { get; internal set; } = -1;

    /// <summary>方法源码位置。</summary>
    public SourceSpan Span { get; internal set; }

    /// <summary>是否为编译器生成的辅助方法（名字以 $ 开头，如 $format、$main）。</summary>
    public bool IsCompilerGenerated => Name.StartsWith('$');

    /// <summary>是否为程序入口（顶层语句所在的隐式 main）。</summary>
    public bool IsEntryPoint => Name == EntryPointName;

    /// <summary>若为内建方法，其运行时实现种类。</summary>
    public IntrinsicKind Intrinsic { get; internal set; }

    /// <summary>方法是否是内建（由虚拟机或宿主实现）的。</summary>
    public bool IsIntrinsic => Intrinsic != IntrinsicKind.None;

    /// <summary>生成的字节码（代码生成阶段填充）。</summary>
    public MiniCLR.Core.Bytecode.MethodBody? CompiledBody { get; internal set; }

    /// <summary>参数个数。</summary>
    public int ParameterCount => Parameters.Count;

    /// <summary>用于同一类型内区分重载的方法签名键。</summary>
    public string SignatureKey => GenericSignatureKey ?? Name + "/" + string.Join(",", Parameters.Select(parameter => parameter.SignatureName));

    /// <summary>params 参数（最后一个参数且带 params 修饰符）；没有时为 <c>null</c>。</summary>
    public ParameterSymbol? ParamsParameter =>
        Parameters.Count > 0 && Parameters[^1].IsParams ? Parameters[^1] : null;

    /// <inheritdoc />
    public override string ToString() => DeclaringType.Name + "." + Name;

    /// <summary>生成字节码时使用的完全限定名。</summary>
    public string QualifiedName => Name switch
    {
        StaticInitializerName => "static " + DeclaringType.Name,
        ConstructorName => DeclaringType.Name + "..ctor",
        BaseConstructorName => DeclaringType.Name + "..super",
        InstanceInitializerName => DeclaringType.Name + ".:init",
        EntryPointName => "<main>",
        _ => DeclaringType.Name + "." + Name,
    };
}

/// <summary>参数元数据。</summary>
public sealed class ParameterSymbol
{
    internal ParameterSymbol(string name, TypeSymbol type, SourceSpan span, bool isParams = false,
        ParameterPassingMode passingMode = ParameterPassingMode.Value)
    {
        Name = name;
        Type = type;
        Span = span;
        IsParams = isParams;
        PassingMode = passingMode;
    }

    /// <summary>参数名。</summary>
    public string Name { get; }

    /// <summary>参数类型。</summary>
    public TypeSymbol Type { get; }

    /// <summary>是否为 params 可变参数（必须是最后一个参数且类型为数组）。</summary>
    public bool IsParams { get; }

    public ParameterPassingMode PassingMode { get; }

    public bool IsByReference => PassingMode != ParameterPassingMode.Value;

    public int SlotCount => IsByReference ? 2 : Type.SlotCount;

    internal string SignatureName => IsByReference ? "&" + Type.Name : Type.Name;

    /// <summary>源码位置。</summary>
    public SourceSpan Span { get; }

}

/// <summary>字段元数据。</summary>
public sealed class FieldSymbol
{
    internal FieldSymbol(ClassInfo declaringType, string name, TypeSymbol type, bool isStatic, bool isConst, bool isAutoPropertyBacking, MemberVisibility visibility)
    {
        DeclaringType = declaringType;
        Name = name;
        Type = type;
        IsStatic = isStatic;
        IsConst = isConst;
        IsAutoPropertyBacking = isAutoPropertyBacking;
        Visibility = visibility;
    }

    /// <summary>字段名。</summary>
    public string Name { get; }

    /// <summary>声明字段的类型。</summary>
    public ClassInfo DeclaringType { get; }

    /// <summary>字段类型。</summary>
    public TypeSymbol Type { get; }

    /// <summary>是否为静态字段。</summary>
    public bool IsStatic { get; }

    /// <summary>是否为常量。</summary>
    public bool IsConst { get; }

    /// <summary>是否为自动属性的后备字段。</summary>
    public bool IsAutoPropertyBacking { get; }

    /// <summary>可见性（后备字段与声明它的属性一致）。</summary>
    public MemberVisibility Visibility { get; }

    /// <summary>在对象实例中的槽位；静态字段为 -1。</summary>
    public int Slot { get; internal set; } = -1;

    /// <summary>静态存储中的槽位；实例字段为 -1。</summary>
    public int StaticSlot { get; internal set; } = -1;

    /// <summary>字段的声明 AST。</summary>
    public FieldDeclaration? Declaration { get; internal set; }

    /// <inheritdoc />
    public override string ToString() => DeclaringType.Name + "." + Name;
}

/// <summary>属性元数据。</summary>
public sealed class PropertySymbol
{
    internal PropertySymbol(ClassInfo declaringType, string name, TypeSymbol type, bool isStatic, MemberVisibility visibility, SourceSpan span)
    {
        DeclaringType = declaringType;
        Name = name;
        Type = type;
        IsStatic = isStatic;
        Visibility = visibility;
        Span = span;
    }

    /// <summary>属性名。</summary>
    public string Name { get; }

    /// <summary>声明属性的类型。</summary>
    public ClassInfo DeclaringType { get; }

    /// <summary>属性类型。</summary>
    public TypeSymbol Type { get; }

    /// <summary>是否为静态属性。</summary>
    public bool IsStatic { get; }

    /// <summary>可见性。</summary>
    public MemberVisibility Visibility { get; }

    /// <summary>get 访问器方法（可为 <c>null</c>）。</summary>
    public MethodSymbol? Getter { get; internal set; }

    /// <summary>set 访问器方法（可为 <c>null</c>）。</summary>
    public MethodSymbol? Setter { get; internal set; }

    /// <summary>是否为虚属性（可被重写）。</summary>
    public bool IsVirtual { get; internal set; }

    /// <summary>是否为重写属性。</summary>
    public bool IsOverride { get; internal set; }

    /// <summary>自动属性的后备字段（非自动属性为 <c>null</c>）。</summary>
    public FieldSymbol? BackingField { get; internal set; }

    /// <summary>对应 get 访问器的名字（生成方法名时使用）。</summary>
    public string GetterName => "get_" + Name;

    /// <summary>对应 set 访问器的名字（生成方法名时使用）。</summary>
    public string SetterName => "set_" + Name;

    /// <summary>属性源码位置。</summary>
    public SourceSpan Span { get; }

    /// <summary>属性声明 AST。</summary>
    public PropertyDeclaration? Declaration { get; internal set; }

    /// <inheritdoc />
    public override string ToString() => DeclaringType.Name + "." + Name;
}

/// <summary>接口方法的元数据。</summary>
public sealed class InterfaceMethodSymbol
{
    internal InterfaceMethodSymbol(ClassInfo declaringInterface, string name, TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters)
    {
        DeclaringInterface = declaringInterface;
        Name = name;
        ReturnType = returnType;
        Parameters = parameters;
    }

    /// <summary>声明接口。</summary>
    public ClassInfo DeclaringInterface { get; }

    /// <summary>方法名。</summary>
    public string Name { get; }

    /// <summary>返回类型。</summary>
    public TypeSymbol ReturnType { get; }

    public bool ReturnsByReference { get; init; }

    /// <summary>参数列表。</summary>
    public IReadOnlyList<ParameterSymbol> Parameters { get; }

    /// <summary>在接口虚方法表中的槽位。</summary>
    public int VirtualSlot { get; internal set; } = -1;

    internal MethodSymbol? GenericDefinition { get; init; }

    /// <inheritdoc />
    public override string ToString() => DeclaringInterface.Name + "." + Name;
}

/// <summary>类型的种类。</summary>
public enum ClassKind
{
    Struct,
    /// <summary>以 int 表示的枚举。</summary>
    Enum,

    Delegate,
    /// <summary>用户定义或运行时提供的类。</summary>
    Class,

    /// <summary>接口。</summary>
    Interface,

    /// <summary>string 的内建实现。</summary>
    String,

    /// <summary>exception 的内建实现。</summary>
    Exception,

    /// <summary>内建异步任务。</summary>
    Task,

    /// <summary>异步操作的取消令牌。</summary>
    CancellationToken,
}

/// <summary>类型元数据（类与接口共用）。</summary>
public sealed class ClassInfo
{
    internal ClassInfo(string name, ClassKind kind)
    {
        Name = name;
        Kind = kind;
        Type = TypeSymbol.CreateClassType(this);
    }

    /// <summary>类型名。</summary>
    public string Name { get; }

    /// <summary>类型种类。</summary>
    public ClassKind Kind { get; }

    /// <summary>对应的编译期类型。</summary>
    public TypeSymbol Type { get; }

    /// <summary>是否为接口。</summary>
    public bool IsInterface => Kind == ClassKind.Interface;
    public bool IsEnum => Kind == ClassKind.Enum;
    public bool IsStruct => Kind == ClassKind.Struct;
    public IReadOnlyList<int> ValueReferenceSlots { get; internal set; } = Array.Empty<int>();
    public bool IsDelegate => Kind == ClassKind.Delegate;
    public bool IsTask => Kind == ClassKind.Task;
    public TypeSymbol TaskResultType => TypeBindings.GetValueOrDefault("T") ?? TypeSymbol.Void;

    public MethodSymbol? DelegateSignature { get; internal set; }
    public IReadOnlyDictionary<string, int> EnumValues { get; internal set; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>基类；<c>object</c> 为 <c>null</c>。</summary>
    public ClassInfo? BaseType { get; internal set; }

    /// <summary>直接实现的接口。</summary>
    public IReadOnlyList<ClassInfo> Interfaces { get; internal set; } = Array.Empty<ClassInfo>();

    /// <summary>构造函数（实例方法 <c>.ctor</c>）。</summary>
    public MethodSymbol? Constructor { get; internal set; }

    /// <summary>基类构造调用（<c>.super</c>）；继承 object 的类为 <c>null</c>。</summary>
    public MethodSymbol? BaseConstructor { get; internal set; }

    /// <summary>静态初始化器。</summary>
    public MethodSymbol? StaticInitializer { get; internal set; }

    /// <summary>实例初始化方法（<c>$init</c>，处理字段 / 自动属性初始值）。</summary>
    public MethodSymbol? InstanceInitializer { get; internal set; }

    /// <summary>实例字段（含继承自基类的字段），按槽位顺序。</summary>
    public IReadOnlyList<FieldSymbol> InstanceFields { get; internal set; } = Array.Empty<FieldSymbol>();

    /// <summary>本类型声明的实例字段（不含继承）。</summary>
    public IReadOnlyList<FieldSymbol> DeclaredInstanceFields { get; internal set; } = Array.Empty<FieldSymbol>();

    /// <summary>静态字段。</summary>
    public IReadOnlyList<FieldSymbol> StaticFields { get; internal set; } = Array.Empty<FieldSymbol>();

    /// <summary>所有方法（含构造函数与初始化器），按名字索引。</summary>
    public IReadOnlyDictionary<string, MethodSymbol> Methods { get; internal set; } =
        new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);

    /// <summary>属性声明。</summary>
    public IReadOnlyList<PropertySymbol> Properties { get; internal set; } = Array.Empty<PropertySymbol>();

    /// <summary>接口方法声明（仅接口）。</summary>
    public IReadOnlyList<InterfaceMethodSymbol> InterfaceMethods { get; internal set; } = Array.Empty<InterfaceMethodSymbol>();

    /// <summary>已验证的接口槽位与其实现方法。</summary>
    public IReadOnlyDictionary<int, MethodSymbol>? InterfaceImplementations { get; internal set; }

    internal IReadOnlyDictionary<MethodSymbol, MethodSymbol>? GenericInterfaceImplementations { get; set; }

    /// <summary>按闭合泛型调用分派的虚方法槽。</summary>
    public IReadOnlyDictionary<int, MethodSymbol>? GenericVirtualImplementations => _genericVirtualImplementations;

    private Dictionary<int, MethodSymbol>? _genericVirtualImplementations;

    internal void BindGenericVirtualSlot(int slot, MethodSymbol method) =>
        (_genericVirtualImplementations ??= new Dictionary<int, MethodSymbol>()).Add(slot, method);

    /// <summary>实例数据槽数（对象头之后）。</summary>
    public int InstanceSlotCount { get; internal set; }

    /// <summary>静态字段槽数。</summary>
    public int StaticSlotCount { get; internal set; }

    /// <summary>该类型的静态字段在程序级存储中的起始槽。</summary>
    public int StaticSlotBase { get; internal set; }

    /// <summary>接口方法槽位在实现类虚方法表中的基址偏移（由编译器分配）。</summary>
    public int InterfaceSlotOffset { get; internal set; }

    /// <summary>接口自身声明的接口方法槽位数（仅接口有意义）。</summary>
    public int InterfaceSlotCount { get; internal set; }

    /// <summary>累积的虚方法槽数（含继承）。</summary>
    public int HeaderSlotCount { get; internal set; }

    /// <summary>该类型（含继承）可达的所有接口。</summary>
    public IReadOnlyList<ClassInfo> AllInterfaces { get; internal set; } = Array.Empty<ClassInfo>();

    /// <summary>是否由运行时提供专用实现。</summary>
    public bool IsBuiltIn => Kind is ClassKind.String or ClassKind.Exception or ClassKind.Task or ClassKind.CancellationToken;

    /// <summary>源码位置。</summary>
    public SourceSpan Span { get; internal set; }

    /// <summary>
    /// 泛型实例化类型的模板名（例如 <c>Box&lt;int&gt;</c> 的模板名为 <c>Box</c>）；
    /// 非泛型类型为 <c>null</c>。用于识别模板中书写为模板名的构造函数。
    /// </summary>
    public string? GenericTemplateName { get; internal set; }

    /// <summary>泛型实例化类型的类型参数绑定（类型参数名 → 实参类型）；非泛型类型为空。</summary>
    public IReadOnlyDictionary<string, TypeSymbol> TypeBindings { get; internal set; } =
        new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);

    /// <summary>类型声明 AST（内建类型为 <c>null</c>）。</summary>
    public TypeDeclaration? Declaration { get; internal set; }

    /// <summary>是否为用户书写的类型声明。</summary>
    public bool IsUserDefined => Declaration is not null;

    /// <summary>静态构造函数是否已经运行过（运行时状态）。</summary>
    public bool IsStaticInitialized { get; set; }

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>查找本类型声明的方法（不查基类）。</summary>
    public MethodSymbol? FindDeclaredMethod(string name) =>
        Methods.Values.FirstOrDefault(method => method.Name == name);

    /// <summary>取得本类型声明的全部同名方法。</summary>
    public IEnumerable<MethodSymbol> FindDeclaredMethods(string name) =>
        Methods.Values.Where(method => method.Name == name);

    /// <summary>取得本类型声明的全部构造函数。</summary>
    public IEnumerable<MethodSymbol> FindConstructors() =>
        Methods.Values.Where(method => method.IsConstructor);

    /// <summary>按名称枚举继承层次中的全部候选方法。</summary>
    public IEnumerable<MethodSymbol> FindMethodsInHierarchy(string name)
    {
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        for (var type = this; type is not null; type = type.BaseType)
        {
            foreach (var method in type.Methods.Values.Where(method => method.Name == name))
            {
                if (seenSignatures.Add(method.SignatureKey))
                {
                    yield return method;
                }
            }
        }
    }

    internal InterfaceMethodSymbol? FindInterfaceMethod(string name, int parameterCount)
    {
        var method = FindDeclaredContract(this);
        foreach (var iface in AllInterfaces)
        {
            if (method is not null)
            {
                break;
            }

            method = FindDeclaredContract(iface);
        }

        return method;

        InterfaceMethodSymbol? FindDeclaredContract(ClassInfo iface) => iface.InterfaceMethods.FirstOrDefault(
            contract => contract.Name == name && contract.Parameters.Count == parameterCount);
    }

    /// <summary>
    /// 沿继承链查找方法并匹配参数个数：优先精确匹配；
    /// 没有精确匹配时，返回参数个数兼容的 params 方法（实参个数不少于固定参数个数）。
    /// </summary>
    public MethodSymbol? FindMethodInHierarchy(string name, int argumentCount)
    {
        MethodSymbol? paramsCandidate = null;
        for (var type = this; type != null; type = type.BaseType)
        {
            var candidates = type.Methods.Values.Where(method => method.Name == name).ToArray();
            if (candidates.Length == 0)
            {
                continue;
            }

            var method = candidates.FirstOrDefault(candidate => candidate.ParameterCount == argumentCount && candidate.ParamsParameter is null);
            if (method is not null)
            {
                return method;
            }

            if (paramsCandidate is null && candidates.FirstOrDefault(candidate => candidate.ParamsParameter is not null) is { } candidate)
            {
                method = candidate;
                var fixedCount = method.ParameterCount - 1;
                if (argumentCount >= fixedCount)
                {
                    paramsCandidate = method;
                }
            }
        }

        return paramsCandidate;
    }

    /// <summary>沿继承链查找方法；若提供参数个数，则只匹配该参数个数的重载。</summary>
    public MethodSymbol? FindMethodInHierarchy(string name, int? parameterCount = null)
    {
        if (parameterCount is { } count)
        {
            return FindMethodInHierarchy(name, count);
        }

        for (var type = this; type != null; type = type.BaseType)
        {
            if (type.Methods.Values.FirstOrDefault(method => method.Name == name) is { } method)
            {
                return method;
            }
        }

        return null;
    }

    /// <summary>查找字段（字段表已包含继承来的字段）。</summary>
    public FieldSymbol? FindField(string name, bool isStatic)
    {
        foreach (var field in isStatic ? StaticFields : InstanceFields)
        {
            if (field.Name == name)
            {
                return field;
            }
        }

        return null;
    }

    /// <summary>沿继承链查找属性。</summary>
    public PropertySymbol? FindProperty(string name)
    {
        for (var type = this; type != null; type = type.BaseType)
        {
            foreach (var property in type.Properties)
            {
                if (property.Name == name)
                {
                    return property;
                }
            }
        }

        if (IsInterface)
        {
            foreach (var iface in AllInterfaces)
            {
                var inherited = iface.Properties.FirstOrDefault(property => property.Name == name);
                if (inherited is not null) return inherited;
            }
        }

        return null;
    }
}

/// <summary>类型层次查询工具。</summary>
public static class ClassHierarchy
{
    /// <summary><paramref name="type"/> 是否派生自 <paramref name="ancestor"/>（含自身）。</summary>
    public static bool IsDerivedFrom(ClassInfo type, ClassInfo ancestor)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><paramref name="type"/> 是否派生自或实现了 <paramref name="target"/>（含自身）。</summary>
    public static bool IsDerivedFromOrImplements(ClassInfo type, ClassInfo target)
    {
        if (IsDerivedFrom(type, target))
        {
            return true;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (ReferenceEquals(iface, target))
            {
                return true;
            }
        }

        return false;
    }
}
