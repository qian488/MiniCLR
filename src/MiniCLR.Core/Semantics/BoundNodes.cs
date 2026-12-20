using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>局部变量（含参数）符号。槽位在方法内唯一，方法被调用时分配到栈帧上。</summary>
public sealed class LocalVariableSymbol
{
    internal LocalVariableSymbol(string name, TypeSymbol type, int slot, bool isReadOnly, bool isParameter, SourceSpan span)
    {
        Name = name;
        Type = type;
        Slot = slot;
        IsReadOnly = isReadOnly;
        IsParameter = isParameter;
        Span = span;
    }

    /// <summary>变量名。</summary>
    public string Name { get; }

    /// <summary>变量类型。</summary>
    public TypeSymbol Type { get; }

    /// <summary>栈帧中的槽位。</summary>
    public int Slot { get; }

    /// <summary>是否只读（const 变量）。</summary>
    public bool IsReadOnly { get; }

    /// <summary>是否为参数。</summary>
    public bool IsParameter { get; }

    internal bool IsManagedReference { get; init; }
    internal bool IsOutParameter { get; init; }
    internal bool IsRefLocal { get; init; }
    internal int StorageScopeDepth { get; init; } = 1;
    internal int ReferenceEscapeDepth { get; init; }

    internal CapturedVariable? Capture { get; set; }

    /// <summary>源码位置。</summary>
    public SourceSpan Span { get; }

    /// <inheritdoc />
    public override string ToString() => Name + "@" + Slot;
}

internal sealed record CapturedVariable(LocalVariableSymbol Storage, FieldSymbol ValueField, MethodSymbol Constructor);

// ---------------------------------------------------------------- 语句 ----------------------------------------------------------------

/// <summary>绑定后的语句。</summary>
public abstract class BoundStatement : BoundNode
{
}

/// <summary>绑定后的块。</summary>
public sealed class BoundBlockStatement : BoundStatement
{
    /// <summary>块内语句。</summary>
    public required IReadOnlyList<BoundStatement> Statements { get; init; }
}

/// <summary>局部变量初始化（槽位在语义分析时分配，机器会对帧内局部区清零）。</summary>
public sealed class BoundVariableDeclaration : BoundStatement
{
    public required LocalVariableSymbol Variable { get; init; }

    /// <summary>初始值表达式；没有初始值时为 <c>null</c>。</summary>
    public BoundExpression? Initializer { get; init; }
}

/// <summary>只有副作用的表达式语句。</summary>
public sealed class BoundExpressionStatement : BoundStatement
{
    public required BoundExpression Expression { get; init; }
}

/// <summary>if / else。</summary>
public sealed class BoundIfStatement : BoundStatement
{
    public required BoundExpression Condition { get; init; }

    public required BoundStatement Then { get; init; }

    public BoundStatement? Else { get; init; }
}

/// <summary>while 循环。</summary>
public sealed class BoundWhileStatement : BoundStatement
{
    public required BoundExpression Condition { get; init; }

    public required BoundStatement Body { get; init; }
}

/// <summary>for 循环。迭代表达式在每轮结束时求值并丢弃。</summary>
public sealed class BoundForStatement : BoundStatement
{
    public BoundStatement? Initializer { get; init; }

    public BoundExpression? Condition { get; init; }

    public BoundExpression? Increment { get; init; }

    public required BoundStatement Body { get; init; }
}

/// <summary>foreach：遍历数组或字符串。</summary>
public sealed class BoundForeachStatement : BoundStatement
{
    /// <summary>迭代变量。</summary>
    public required LocalVariableSymbol Variable { get; init; }

    /// <summary>隐藏的下标变量。</summary>
    public required LocalVariableSymbol IndexVariable { get; init; }

    /// <summary>被遍历的数组或字符串。</summary>
    public required BoundExpression Iterable { get; init; }

    public required BoundStatement Body { get; init; }

    /// <summary>是否为字符串遍历（元素为 char）。</summary>
    public bool IsString { get; init; }

    /// <summary>可选的查询生产者，以逐元素游标执行。</summary>
    public BoundExpression? QueryProducer { get; init; }

    public LocalVariableSymbol? RawElement { get; init; }
    public BoundExpression? ConvertedElement { get; init; }
}

public sealed class BoundQueryYieldStatement : BoundStatement
{
    public required BoundExpression Value { get; init; }
}

/// <summary>return。</summary>
public sealed class BoundReturnStatement : BoundStatement
{
    public bool IsReferenceReturn { get; init; }
    public BoundExpression? Expression { get; init; }
}

/// <summary>break。</summary>
public sealed class BoundBreakStatement : BoundStatement;

/// <summary>continue。</summary>
public sealed class BoundContinueStatement : BoundStatement;

/// <summary>throw。</summary>
public sealed class BoundThrowStatement : BoundStatement
{
    public required BoundExpression Expression { get; init; }
}

/// <summary>try / catch / finally。</summary>
public sealed class BoundTryStatement : BoundStatement
{
    public required BoundBlockStatement TryBlock { get; init; }

    public LocalVariableSymbol? CatchVariable { get; init; }

    public BoundBlockStatement? CatchBlock { get; init; }

    public BoundBlockStatement? FinallyBlock { get; init; }
}

/// <summary>switch 语句（分支标签为编译期常量；不允许贯穿到下一个分支）。</summary>
public sealed class BoundSwitchStatement : BoundStatement
{
    /// <summary>被选择的值。</summary>
    public required BoundExpression Value { get; init; }

    /// <summary>分支列表。</summary>
    public required IReadOnlyList<BoundSwitchSection> Sections { get; init; }
}

/// <summary>switch 分支。</summary>
public sealed class BoundSwitchSection
{
    /// <summary>case 标签常量（已转换为与选择值相同的类型）。</summary>
    public IReadOnlyList<BoundExpression> Labels { get; init; } = Array.Empty<BoundExpression>();

    /// <summary>是否为 default 分支。</summary>
    public bool IsDefault { get; init; }

    /// <summary>分支体。</summary>
    public BoundBlockStatement Body { get; init; } = new() { Statements = Array.Empty<BoundStatement>() };

    /// <summary>源码位置。</summary>
    public SourceSpan Span { get; init; } = SourceSpan.None;
}

/// <summary>输出语句（print / println）。<see cref="Value"/> 为 <c>null</c> 时只输出换行。</summary>
public sealed class BoundPrintExpression : BoundExpression
{
    public BoundExpression? Value { get; init; }

    /// <summary>是否在输出后换行。</summary>
    public bool Newline { get; init; }
}

// ---------------------------------------------------------------- 表达式 ----------------------------------------------------------------

/// <summary>绑定后的表达式。代码生成器据此生成字节码。</summary>
public abstract class BoundExpression : BoundNode
{
    /// <summary>静态类型。</summary>
    public required TypeSymbol Type { get; init; }

    /// <summary>是否为无副作用的表达式（字面量或局部变量读取），可以安全地重复求值。</summary>
    public virtual bool IsPure => false;

    internal bool HasWritableStorage => this switch
    {
        BoundLocalReadExpression local => !local.Variable.IsReadOnly,
        BoundFieldReadExpression field => !field.Field.IsConst,
        BoundStaticFieldReadExpression field => !field.Field.IsConst,
        BoundArrayIndexExpression element => !element.IsStringIndex,
        BoundStructFieldExpression field => field.Receiver.HasWritableStorage,
        BoundCallExpression call => call.Method.ReturnsByReference &&
            (call.Receiver is null || !call.Receiver.Type.IsStruct || call.Receiver.HasWritableStorage),
        BoundDelegateCallExpression call => call.ReturnsByReference,
        BoundReferenceAssignmentExpression => true,
        _ => false,
    };
}

internal sealed class BoundAwaitExpression : BoundExpression
{
    public required BoundExpression Operand { get; init; }
}

internal sealed class BoundYieldTaskExpression : BoundExpression;

/// <summary>字面量（int / double / bool / char / null）。</summary>
public sealed class BoundLiteralExpression : BoundExpression
{
    /// <summary>常量值。</summary>
    public required object? Value { get; init; }

    /// <inheritdoc />
    public override bool IsPure => true;
}

/// <summary>字符串字面量。</summary>
public sealed class BoundStringLiteralExpression : BoundExpression
{
    /// <summary>字符串值。</summary>
    public required string Value { get; init; }

    /// <inheritdoc />
    public override bool IsPure => true;
}

/// <summary>null 字面量。</summary>
public sealed class BoundNullExpression : BoundExpression;

/// <summary>局部变量读取。</summary>
public sealed class BoundLocalReadExpression : BoundExpression
{
    public required LocalVariableSymbol Variable { get; init; }

    /// <inheritdoc />
    public override bool IsPure => true;
}

public sealed class BoundReferenceArgumentExpression : BoundExpression
{
    public required BoundExpression Target { get; init; }
    public required ParameterPassingMode PassingMode { get; init; }
}

internal sealed class BoundOutVariableExpression : BoundExpression
{
    internal required string Name { get; init; }
    internal bool InferType { get; init; }
}

/// <summary><c>params</c> 实参打包：创建元素类型为 <see cref="ElementType"/> 的数组并依次写入元素。</summary>
public sealed class BoundParamsArrayExpression : BoundExpression
{
    /// <summary>数组元素类型。</summary>
    public required TypeSymbol ElementType { get; init; }

    /// <summary>数组元素表达式（已转换为元素类型）。</summary>
    public IReadOnlyList<BoundExpression> Elements { get; init; } = Array.Empty<BoundExpression>();
}

/// <summary>对可赋值位置的写入（变量、字段、数组元素、属性）。</summary>
public sealed class BoundAssignmentExpression : BoundExpression
{
    /// <summary>赋值目标。</summary>
    public required BoundExpression Target { get; init; }

    /// <summary>右值（已转换为目标类型）。</summary>
    public required BoundExpression Value { get; init; }
}

internal sealed class BoundReferenceAssignmentExpression : BoundExpression
{
    internal required LocalVariableSymbol Variable { get; init; }
    internal required BoundExpression Target { get; init; }
}

/// <summary>复合赋值（<c>+=</c> 等）：先读目标，按二元运算计算新值，再写回，表达式的值为新值。</summary>
public sealed class BoundCompoundAssignmentExpression : BoundExpression
{
    public required BoundExpression Target { get; init; }

    public required BoundBinaryOperator Operator { get; init; }

    public required BoundExpression Value { get; init; }
}

/// <summary>前置 / 后缀自增自减。</summary>
public sealed class BoundIncrementExpression : BoundExpression
{
    public required BoundExpression Target { get; init; }

    public required BoundBinaryOperator Operator { get; init; }

    public required BoundExpression Value { get; init; }

    /// <summary>是否为前缀形式（表达式值为新值；后缀形式为旧值）。</summary>
    public bool IsPrefix { get; init; }
}

/// <summary>实例字段读取（接收者为 this 或任意表达式）。</summary>
public sealed class BoundFieldReadExpression : BoundExpression
{
    /// <summary>接收者。</summary>
    public required BoundExpression Receiver { get; init; }

    public required FieldSymbol Field { get; init; }
}

/// <summary>读取或寻址一个内联结构体字段。</summary>
public sealed class BoundStructFieldExpression : BoundExpression
{
    public required BoundExpression Receiver { get; init; }
    public required FieldSymbol Field { get; init; }
}

/// <summary>结构体的默认初始化及字段初始化。</summary>
public sealed class BoundNewStructExpression : BoundExpression
{
    public MethodSymbol? Constructor { get; init; }
    public IReadOnlyList<BoundExpression> Arguments { get; init; } = Array.Empty<BoundExpression>();
    public IReadOnlyList<BoundStructInitializer> Initializers { get; init; } = Array.Empty<BoundStructInitializer>();
}

public sealed record BoundStructInitializer(FieldSymbol? Field, MethodSymbol? Setter, BoundExpression Value);

/// <summary>静态字段读取。</summary>
public sealed class BoundStaticFieldReadExpression : BoundExpression
{
    public required FieldSymbol Field { get; init; }
}

/// <summary>数组长度。</summary>
public sealed class BoundArrayLengthExpression : BoundExpression
{
    public required BoundExpression Array { get; init; }

    /// <inheritdoc />
    public override bool IsPure => Array.IsPure;
}

/// <summary>数组元素读取（也用于字符串下标：直接得到 char）。</summary>
public sealed class BoundArrayIndexExpression : BoundExpression
{
    public required BoundExpression Array { get; init; }

    public required BoundExpression Index { get; init; }

    /// <summary>是否为字符串下标。</summary>
    public bool IsStringIndex { get; init; }
}

/// <summary>一元运算。</summary>
public sealed class BoundUnaryExpression : BoundExpression
{
    public required UnaryKind Operator { get; init; }

    public required BoundExpression Operand { get; init; }

    /// <inheritdoc />
    public override bool IsPure => Operand.IsPure;
}

/// <summary>一元运算符（已确定操作数类型）。</summary>
public enum UnaryKind
{
    /// <summary>int 取负。</summary>
    NegateInt,

    /// <summary>float 取负。</summary>
    NegateFloat,

    /// <summary>逻辑取反。</summary>
    LogicalNot,

    /// <summary>int 按位取反。</summary>
    BitwiseNotInt,

    /// <summary>正号（无操作）。</summary>
    Identity,
}

/// <summary>二元运算。</summary>
public sealed class BoundBinaryExpression : BoundExpression
{
    public required BoundBinaryOperator Operator { get; init; }

    public required BoundExpression Left { get; init; }

    public required BoundExpression Right { get; init; }

    /// <inheritdoc />
    public override bool IsPure => Left.IsPure && Right.IsPure;
}

/// <summary>条件表达式，只执行选中的分支。</summary>
public sealed class BoundConditionalExpression : BoundExpression
{
    public required BoundExpression Condition { get; init; }
    public required BoundExpression WhenTrue { get; init; }
    public required BoundExpression WhenFalse { get; init; }

    public override bool IsPure => Condition.IsPure && WhenTrue.IsPure && WhenFalse.IsPure;
}

/// <summary>二元运算符（已决定重载：类型、是否数值提升、是否为字符串拼接等）。</summary>
public sealed class BoundBinaryOperator
{
    private BoundBinaryOperator(BinaryKind kind, TypeSymbol leftType, TypeSymbol rightType, TypeSymbol resultType, TypeSymbol operationType)
    {
        Kind = kind;
        LeftType = leftType;
        RightType = rightType;
        ResultType = resultType;
        OperationType = operationType;
    }

    /// <summary>运算语义。</summary>
    public BinaryKind Kind { get; }

    /// <summary>左操作数类型（已数值提升）。</summary>
    public TypeSymbol LeftType { get; }

    /// <summary>右操作数类型（已数值提升）。</summary>
    public TypeSymbol RightType { get; }

    /// <summary>结果类型。</summary>
    public TypeSymbol ResultType { get; }

    /// <summary>实际执行运算的类型。</summary>
    public TypeSymbol OperationType { get; }

    /// <summary>是否为短路运算（&amp;&amp; / || / ??）。</summary>
    public bool IsShortCircuit => Kind is BinaryKind.LogicalAnd or BinaryKind.LogicalOr or BinaryKind.Coalesce;

    /// <summary>创建运算符。</summary>
    public static BoundBinaryOperator Create(BinaryKind kind, TypeSymbol leftType, TypeSymbol rightType, TypeSymbol resultType, TypeSymbol operationType) =>
        new(kind, leftType, rightType, resultType, operationType);

    /// <inheritdoc />
    public override string ToString() => Kind + "(" + LeftType + "," + RightType + ")->" + ResultType;
}

/// <summary>二元运算语义。</summary>
public enum BinaryKind
{
    /// <summary>int 加。</summary>
    AddInt,

    /// <summary>int 减。</summary>
    SubtractInt,

    /// <summary>int 乘。</summary>
    MultiplyInt,

    /// <summary>int 除。</summary>
    DivideInt,

    /// <summary>int 取模。</summary>
    ModuloInt,

    /// <summary>float 加。</summary>
    AddFloat,

    /// <summary>float 减。</summary>
    SubtractFloat,

    /// <summary>float 乘。</summary>
    MultiplyFloat,

    /// <summary>float 除。</summary>
    DivideFloat,

    /// <summary>float 取模。</summary>
    ModuloFloat,

    /// <summary>int 相等。</summary>
    EqualInt,

    /// <summary>int 不等。</summary>
    NotEqualInt,

    /// <summary>int 小于。</summary>
    LessInt,

    /// <summary>int 小于等于。</summary>
    LessEqualInt,

    /// <summary>int 大于。</summary>
    GreaterInt,

    /// <summary>int 大于等于。</summary>
    GreaterEqualInt,

    /// <summary>float 相等。</summary>
    EqualFloat,

    /// <summary>float 不等。</summary>
    NotEqualFloat,

    /// <summary>float 小于。</summary>
    LessFloat,

    /// <summary>float 小于等于。</summary>
    LessEqualFloat,

    /// <summary>float 大于。</summary>
    GreaterFloat,

    /// <summary>float 大于等于。</summary>
    GreaterEqualFloat,

    /// <summary>bool 相等。</summary>
    EqualBool,

    /// <summary>bool 不等。</summary>
    NotEqualBool,

    /// <summary>引用相等。</summary>
    EqualReference,

    /// <summary>引用不等。</summary>
    NotEqualReference,

    /// <summary>字符串拼接（已展开为 $string_format 调用，保留仅为常量折叠）。</summary>
    StringConcat,

    /// <summary>短路与。</summary>
    LogicalAnd,

    /// <summary>短路或。</summary>
    LogicalOr,

    /// <summary>int 按位与。</summary>
    BitwiseAndInt,

    /// <summary>int 按位或。</summary>
    BitwiseOrInt,

    /// <summary>int 按位异或。</summary>
    BitwiseXorInt,

    /// <summary>int 左移。</summary>
    ShiftLeftInt,

    /// <summary>int 算术右移。</summary>
    ShiftRightInt,

    /// <summary>float 乘方。</summary>
    PowerFloat,

    /// <summary>空值合并。</summary>
    Coalesce,

    DelegateCombine,
    DelegateRemove,

    /// <summary>拼接已转换为字符串的两个操作数。</summary>
    ConcatString,
}

/// <summary>方法调用（含属性访问器调用与运行时内置方法调用）。</summary>
public sealed class BoundCallExpression : BoundExpression
{
    /// <summary>被调用的方法。</summary>
    public required MethodSymbol Method { get; init; }

    /// <summary>接收者；静态方法为 <c>null</c>。</summary>
    public BoundExpression? Receiver { get; init; }

    /// <summary>实参（已做隐式转换）。</summary>
    public required IReadOnlyList<BoundExpression> Arguments { get; init; }

    /// <summary>是否按虚方法表进行调用。</summary>
    public bool IsVirtualCall { get; init; }
}

/// <summary>对象创建：分配对象并调用构造函数；对象初始化器在构造函数之后执行。</summary>
public sealed class BoundNewObjectExpression : BoundExpression
{
    public required ClassInfo Class { get; init; }

    public required MethodSymbol Constructor { get; init; }

    public required IReadOnlyList<BoundExpression> Arguments { get; init; }

    public IReadOnlyList<BoundAssignmentExpression> Initializers { get; init; } = Array.Empty<BoundAssignmentExpression>();
}

public sealed class BoundNewDelegateExpression : BoundExpression
{
    public required MethodSymbol Method { get; init; }
    public BoundExpression? Receiver { get; init; }
}

public sealed class BoundDelegateCallExpression : BoundExpression
{
    public bool ReturnsByReference { get; init; }
    public required BoundExpression Delegate { get; init; }
    public required IReadOnlyList<BoundExpression> Arguments { get; init; }
}

/// <summary>数组创建。</summary>
public sealed class BoundNewArrayExpression : BoundExpression
{
    /// <summary>元素类型。</summary>
    public required TypeSymbol ElementType { get; init; }

    public required BoundExpression Length { get; init; }

    /// <summary>
    /// 可选的初始化元素列表（params 调用打包变长实参时使用）。
    /// 为非 null 时，代码生成器在 NewArr 之后依次发射 StElem。
    /// </summary>
    public IReadOnlyList<BoundExpression>? Initializers { get; init; }
}

/// <summary>类型转换。</summary>
public sealed class BoundConversionExpression : BoundExpression
{
    public required BoundExpression Operand { get; init; }

    public required ConversionKind Kind { get; init; }
}

/// <summary>类型转换种类。</summary>
public enum ConversionKind
{
    BoxValue,
    UnboxValue,
    /// <summary>int 与枚举之间的显式转换，保留槽位值。</summary>
    EnumConversion,
    /// <summary>int → float。</summary>
    IntToFloat,

    /// <summary>float → int（向零截断）。</summary>
    FloatToInt,

    /// <summary>char → int。</summary>
    CharToInt,

    /// <summary>int → char。</summary>
    IntToChar,

    /// <summary>引用类型向下转换（失败抛出异常）。</summary>
    CastReference,

    /// <summary>数组向下转换（失败抛出异常）。</summary>
    CastArray,

    /// <summary>as 转换（失败得到 null）。</summary>
    AsReference,
}

/// <summary>类型测试。</summary>
public sealed class BoundIsExpression : BoundExpression
{
    public required BoundExpression Operand { get; init; }

    public required TypeSymbol TargetType { get; init; }
}

/// <summary>this。</summary>
public sealed class BoundThisExpression : BoundExpression
{
    /// <summary>访问发生在哪个方法中（用于可见性检查）。</summary>
    public required MethodSymbol Context { get; init; }
}
