using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Ast;

// =====================================================================================
// 抽象语法树（AST）
//
// 设计要点：
//  1. 节点是不可变记录类型，便于在语义分析与代码生成之间安全共享；位置信息在构造时传入。
//  2. 每个节点都带有一个 SourceSpan（源码位置），用于诊断与调试信息（PC → 行号映射）。
//  3. 表达式与语句区分层次：表达式产生值，语句不产生值。
// =====================================================================================

/// <summary>AST 节点基类。</summary>
public abstract record AstNode
{
    /// <summary>该节点对应的源码区间。</summary>
    public SourceSpan Span { get; init; } = SourceSpan.None;
}

/// <summary>一个 MiniCLR 编译单元：类型声明 + 顶层语句。</summary>
public sealed record ProgramNode : AstNode
{
    /// <summary>文件级命名空间导入。</summary>
    public IReadOnlyList<string> Imports { get; init; } = Array.Empty<string>();

    /// <summary>类型声明（类与接口），按书写顺序。</summary>
    public IReadOnlyList<TypeDeclaration> Types { get; init; } = Array.Empty<TypeDeclaration>();

    /// <summary>顶层语句（等价于隐式的 main 方法体）。</summary>
    public IReadOnlyList<Statement> TopLevelStatements { get; init; } = Array.Empty<Statement>();
}

/// <summary>编译单元中由顶层函数合成的宿主类型名称。</summary>
public static class ProgramTypeNames
{
    public const string TopLevelFunctions = "$Program";
}

/// <summary>成员可见性。</summary>
public enum MemberVisibility
{
    /// <summary>未显式写出，使用默认规则（类成员默认 private）。</summary>
    Default,

    /// <summary>公开。</summary>
    Public,

    /// <summary>私有。</summary>
    Private,

    /// <summary>受保护（本类及派生类可访问）。</summary>
    Protected,
}

/// <summary>带名字与修饰符的声明基类。</summary>
public abstract record Declaration : AstNode
{
    /// <summary>名称。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>可见性。</summary>
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Default;

    /// <summary>是否为静态成员。</summary>
    public bool IsStatic { get; init; }
}

/// <summary>类型声明（类或接口）。</summary>
public sealed record TypeDeclaration : Declaration
{
    internal bool IsTask { get; init; }
    /// <summary>声明所在的命名空间，顶层类型为空。</summary>
    public string? Namespace { get; init; }

    /// <summary>是否为接口。</summary>
    public bool IsInterface { get; init; }

    /// <summary>是否为整型枚举。</summary>
    public bool IsEnum { get; init; }

    /// <summary>是否为值类型结构体。</summary>
    public bool IsStruct { get; init; }

    /// <summary>委托声明的调用签名。</summary>
    public MethodDeclaration? DelegateSignature { get; init; }

    /// <summary>委托或接口的变异修饰符，与类型参数名一一对应；没有变异时为空。</summary>
    public IReadOnlyList<TypeParameterVariance> TypeParameterVariances { get; init; } = Array.Empty<TypeParameterVariance>();

    public bool IsDelegate => DelegateSignature is not null;

    public IReadOnlyList<EnumMemberDeclaration> EnumMembers { get; init; } = Array.Empty<EnumMemberDeclaration>();

    /// <summary>泛型类型参数名列表（非泛型类型为空）。</summary>
    public IReadOnlyList<string> TypeParameters { get; init; } = Array.Empty<string>();

    public IReadOnlyList<GenericConstraint> TypeConstraints { get; init; } = Array.Empty<GenericConstraint>();

    /// <summary>基类（仅类；省略时为 <c>object</c>）。</summary>
    public TypeReference? BaseClass { get; init; }

    /// <summary>实现的接口列表。</summary>
    public IReadOnlyList<TypeReference> Interfaces { get; init; } = Array.Empty<TypeReference>();

    /// <summary>字段 / 属性 / 方法声明，保持书写顺序。</summary>
    public IReadOnlyList<MemberDeclaration> Members { get; init; } = Array.Empty<MemberDeclaration>();
}

/// <summary>泛型类型参数的变异方向。</summary>
public enum TypeParameterVariance
{
    Invariant = 0,
    Covariant = 1,
    Contravariant = -1,
}

/// <summary>枚举成员及其可选常量值。</summary>
public sealed record EnumMemberDeclaration : Declaration
{
    public Expression? Value { get; init; }
}

/// <summary>内建类型。</summary>
public enum BuiltInType
{
    /// <summary>int（32 位有符号整数）。</summary>
    Int,

    /// <summary>float（64 位双精度浮点）。</summary>
    Float,

    /// <summary>bool。</summary>
    Bool,

    /// <summary>string（不可变引用类型）。</summary>
    String,

    /// <summary>char（16 位 Unicode 字符）。</summary>
    Char,

    /// <summary>void（仅用于方法返回类型与数组元素类型检查）。</summary>
    Void,
}

/// <summary>语法层面的类型引用：内建类型或用户定义类型，可带泛型实参与数组后缀 <c>[]</c>。</summary>
public sealed record TypeReference : AstNode
{
    /// <summary>内建类型时非空。</summary>
    public BuiltInType? BuiltIn { get; init; }

    /// <summary>用户定义类型名；内建类型时为 <c>null</c>。</summary>
    public string? Name { get; init; }

    /// <summary>泛型实参列表（非泛型类型引用为空）。</summary>
    public IReadOnlyList<TypeReference> TypeArguments { get; init; } = Array.Empty<TypeReference>();

    /// <summary>是否带数组后缀。</summary>
    public bool IsArray { get; init; }

    /// <summary>源码中的显示名。</summary>
    public string DisplayName
    {
        get
        {
            var baseName = BuiltIn switch
            {
                BuiltInType.Int => "int",
                BuiltInType.Float => "float",
                BuiltInType.Bool => "bool",
                BuiltInType.String => "string",
                BuiltInType.Char => "char",
                BuiltInType.Void => "void",
                _ => Name ?? "?",
            };
            if (TypeArguments.Count > 0)
            {
                baseName += "<" + string.Join(", ", TypeArguments.Select(a => a.DisplayName)) + ">";
            }

            return IsArray ? baseName + "[]" : baseName;
        }
    }
}

/// <summary>类 / 接口中的成员声明基类。</summary>
public abstract record MemberDeclaration : Declaration
{
    /// <summary>是否为虚方法 / 虚属性。</summary>
    public bool IsVirtual { get; init; }

    /// <summary>是否为重写。</summary>
    public bool IsOverride { get; init; }
}

/// <summary>字段声明：<c>int hp = 100;</c></summary>
public sealed record FieldDeclaration : MemberDeclaration
{
    /// <summary>字段类型。</summary>
    public TypeReference Type { get; init; } = new();

    /// <summary>初始值表达式（可为 <c>null</c>）。</summary>
    public Expression? Initializer { get; init; }

    /// <summary>是否为常量（<c>const</c>）。</summary>
    public bool IsConst { get; init; }
}

/// <summary>属性声明：<c>int Hp { get { ... } set { ... } }</c> 或自动属性 <c>int Hp { get; set; }</c>。</summary>
public sealed record PropertyDeclaration : MemberDeclaration
{
    /// <summary>属性类型。</summary>
    public TypeReference Type { get; init; } = new();

    /// <summary>get 访问器方法体；<c>null</c> 表示没有 get。</summary>
    public BlockStatement? Getter { get; init; }

    /// <summary>set 访问器方法体；<c>null</c> 表示没有 set。</summary>
    public BlockStatement? Setter { get; init; }

    /// <summary>是否为自动属性（<c>{ get; set; }</c> 形式）。</summary>
    public bool IsAuto { get; init; }

    /// <summary>属性初始值（仅自动属性支持 <c>= expr</c> 形式）。</summary>
    public Expression? Initializer { get; init; }
}

/// <summary>方法声明。</summary>
public sealed record MethodDeclaration : MemberDeclaration
{
    public bool IsAsync { get; init; }
    public bool ReturnsByReference { get; init; }
    /// <summary>方法级类型参数，例如 <c>Map&lt;T&gt;(...)</c>。</summary>
    public IReadOnlyList<string> TypeParameters { get; init; } = Array.Empty<string>();

    public IReadOnlyList<GenericConstraint> TypeConstraints { get; init; } = Array.Empty<GenericConstraint>();
    /// <summary>返回类型。</summary>
    public TypeReference ReturnType { get; init; } = new();

    /// <summary>参数列表。</summary>
    public IReadOnlyList<ParameterDeclaration> Parameters { get; init; } = Array.Empty<ParameterDeclaration>();

    /// <summary>方法体；接口方法为 <c>null</c>。</summary>
    public BlockStatement? Body { get; init; }
}

public enum GenericConstraintKind { ReferenceType, ValueType, BaseType, Constructor }

public sealed record GenericConstraint : AstNode
{
    public required string ParameterName { get; init; }
    public required GenericConstraintKind Kind { get; init; }
    public TypeReference? RequiredType { get; init; }
}

/// <summary>参数声明。</summary>
public sealed record ParameterDeclaration : AstNode
{
    /// <summary>参数名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>参数类型。</summary>
    public TypeReference Type { get; init; } = new();

    /// <summary>是否为 <c>params</c> 可变参数（必须是最后一个参数，类型为数组）。</summary>
    public bool IsParams { get; init; }

    public ParameterPassingMode PassingMode { get; init; }
}

public enum ParameterPassingMode { Value, Ref, Out }

// ---------------------------------------------------------------- 语句 ----------------------------------------------------------------

/// <summary>语句基类。</summary>
public abstract record Statement : AstNode
{
}

/// <summary>块语句。</summary>
public sealed record BlockStatement : Statement
{
    /// <summary>块内语句。</summary>
    public IReadOnlyList<Statement> Statements { get; init; } = Array.Empty<Statement>();
}

/// <summary>局部变量声明：<c>int x = 1;</c>、<c>const float pi = 3.14;</c>。</summary>
public sealed record VariableDeclarationStatement : Statement
{
    public bool IsReference { get; init; }
    public bool HasReferenceInitializer { get; init; }
    /// <summary>变量名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>声明类型。</summary>
    public TypeReference Type { get; init; } = new();

    /// <summary>是否为 const。</summary>
    public bool IsConst { get; init; }

    /// <summary>初始值（可为 <c>null</c>）。</summary>
    public Expression? Initializer { get; init; }
}

/// <summary>表达式语句（赋值、调用、++ 等）。</summary>
public sealed record ExpressionStatement : Statement
{
    /// <summary>被求值的表达式。</summary>
    public Expression Expression { get; init; } = new NullLiteralExpression();
}

/// <summary>if / else。</summary>
public sealed record IfStatement : Statement
{
    /// <summary>条件（必须是 bool）。</summary>
    public Expression Condition { get; init; } = new NullLiteralExpression();

    /// <summary>条件成立时执行的语句。</summary>
    public Statement Then { get; init; } = new EmptyStatement();

    /// <summary>可选的 else 分支。</summary>
    public Statement? Else { get; init; }
}

/// <summary>switch 语句：<c>switch (value) { case 1: ... default: ... }</c>。</summary>
public sealed record SwitchStatement : Statement
{
    /// <summary>被选择的值（int / char / bool / string）。</summary>
    public Expression Value { get; init; } = new NullLiteralExpression();

    /// <summary>分支列表（按书写顺序）。</summary>
    public IReadOnlyList<SwitchSection> Sections { get; init; } = Array.Empty<SwitchSection>();
}

/// <summary>switch 的一个分支：若干 case 标签或一个 default 标签，加上语句列表。</summary>
public sealed record SwitchSection : AstNode
{
    /// <summary>case 标签表达式列表（默认分支为空）。</summary>
    public IReadOnlyList<Expression> Labels { get; init; } = Array.Empty<Expression>();

    /// <summary>是否为 <c>default:</c> 分支。</summary>
    public bool IsDefault { get; init; }

    /// <summary>分支语句（为空表示与下一个分支共用标签）。</summary>
    public IReadOnlyList<Statement> Statements { get; init; } = Array.Empty<Statement>();
}

/// <summary>while 循环。</summary>
public sealed record WhileStatement : Statement
{
    /// <summary>循环条件（必须是 bool）。</summary>
    public Expression Condition { get; init; } = new NullLiteralExpression();

    /// <summary>循环体。</summary>
    public Statement Body { get; init; } = new EmptyStatement();
}

/// <summary>经典 for 循环：<c>for (init; condition; increment) body</c>，三段均可省略。</summary>
public sealed record ForStatement : Statement
{
    /// <summary>初始化语句（可为 <c>null</c>）。</summary>
    public Statement? Initializer { get; init; }

    /// <summary>循环条件（可为 <c>null</c>，表示恒真）。</summary>
    public Expression? Condition { get; init; }

    /// <summary>每轮结束前的迭代表达式（可为 <c>null</c>）。</summary>
    public Expression? Increment { get; init; }

    /// <summary>循环体。</summary>
    public Statement Body { get; init; } = new EmptyStatement();
}

/// <summary>foreach：<c>foreach (int item in items)</c>，支持数组与字符串。</summary>
public sealed record ForeachStatement : Statement
{
    /// <summary>迭代变量声明的类型。</summary>
    public TypeReference ElementType { get; init; } = new();

    /// <summary>迭代变量名。</summary>
    public string Variable { get; init; } = string.Empty;

    /// <summary>被遍历的表达式（数组或字符串）。</summary>
    public Expression Iterable { get; init; } = new NullLiteralExpression();

    /// <summary>循环体。</summary>
    public Statement Body { get; init; } = new EmptyStatement();
}

/// <summary>return（带或不带返回值）。</summary>
public sealed record ReturnStatement : Statement
{
    public bool IsReferenceReturn { get; init; }
    /// <summary>返回值（void 方法中为 <c>null</c>）。</summary>
    public Expression? Value { get; init; }
}

/// <summary>break：跳出最近的循环。</summary>
public sealed record BreakStatement : Statement;

/// <summary>continue：跳到最近循环的下一轮。</summary>
public sealed record ContinueStatement : Statement;

/// <summary>throw 语句。</summary>
public sealed record ThrowStatement : Statement
{
    /// <summary>抛出的异常对象（类型须继承 exception）。</summary>
    public Expression Value { get; init; } = new NullLiteralExpression();
}

/// <summary>try / catch / finally。</summary>
public sealed record TryStatement : Statement
{
    /// <summary>受保护代码块。</summary>
    public BlockStatement TryBlock { get; init; } = new();

    /// <summary>catch 变量名（可为 <c>null</c> 表示忽略异常对象）。</summary>
    public string? CatchVariable { get; init; }

    /// <summary>catch 块（可为 <c>null</c>）。</summary>
    public BlockStatement? CatchBlock { get; init; }

    /// <summary>finally 块（可为 <c>null</c>）。</summary>
    public BlockStatement? FinallyBlock { get; init; }
}

/// <summary>空语句 <c>;</c>。</summary>
public sealed record EmptyStatement : Statement;

// ---------------------------------------------------------------- 表达式 ----------------------------------------------------------------

/// <summary>表达式基类。</summary>
public abstract record Expression : AstNode
{
}

/// <summary>等待任务完成并读取其结果。</summary>
public sealed record AwaitExpression : Expression
{
    public required Expression Operand { get; init; }
}

/// <summary>整数字面量。</summary>
public sealed record IntLiteralExpression : Expression
{
    /// <summary>字面量值。</summary>
    public int Value { get; init; }
}

/// <summary>浮点字面量。</summary>
public sealed record FloatLiteralExpression : Expression
{
    /// <summary>字面量值。</summary>
    public double Value { get; init; }
}

/// <summary>字符串字面量（转义已还原）。</summary>
public sealed record StringLiteralExpression : Expression
{
    /// <summary>字符串内容。</summary>
    public string Value { get; init; } = string.Empty;
}

/// <summary>字符字面量。</summary>
public sealed record CharLiteralExpression : Expression
{
    /// <summary>字符值。</summary>
    public char Value { get; init; }
}

/// <summary>布尔字面量。</summary>
public sealed record BoolLiteralExpression : Expression
{
    /// <summary>字面量值。</summary>
    public bool Value { get; init; }
}

/// <summary>null 字面量。</summary>
public sealed record NullLiteralExpression : Expression;

/// <summary>标识符引用（局部变量、参数、字段的简单名，或静态类型名）。</summary>
public sealed record IdentifierExpression : Expression
{
    /// <summary>标识符文本。</summary>
    public string Name { get; init; } = string.Empty;
}

/// <summary>this 表达式。</summary>
public sealed record ThisExpression : Expression;

/// <summary>base 表达式：可以出现在 <c>base.Method(...)</c> 调用中；作为构造调用 <c>base(...)</c> 时使用 <see cref="BaseConstructorCallExpression"/>。</summary>
public sealed record BaseExpression : Expression;

/// <summary>基类构造调用 <c>base(...)</c>，只能作为构造函数的第一条语句出现。</summary>
public sealed record BaseConstructorCallExpression : Expression;

/// <summary>构造函数初始化器中的 <c>this(...)</c> 调用。</summary>
public sealed record ThisConstructorCallExpression : Expression;

/// <summary>二元运算符。</summary>
public enum BinaryOperator
{
    /// <summary>+（含字符串拼接）</summary>
    Add,

    /// <summary>-</summary>
    Subtract,

    /// <summary>*</summary>
    Multiply,

    /// <summary>/</summary>
    Divide,

    /// <summary>%</summary>
    Modulo,

    /// <summary>**（乘方）</summary>
    Power,

    /// <summary>==</summary>
    Equal,

    /// <summary>!=</summary>
    NotEqual,

    /// <summary>&lt;</summary>
    Less,

    /// <summary>&lt;=</summary>
    LessEqual,

    /// <summary>&gt;</summary>
    Greater,

    /// <summary>&gt;=</summary>
    GreaterEqual,

    /// <summary>&amp;&amp;</summary>
    LogicalAnd,

    /// <summary>||</summary>
    LogicalOr,

    /// <summary>&amp;</summary>
    BitwiseAnd,

    /// <summary>|</summary>
    BitwiseOr,

    /// <summary>^</summary>
    BitwiseXor,

    /// <summary>&lt;&lt;</summary>
    ShiftLeft,

    /// <summary>&gt;&gt;（算术右移）</summary>
    ShiftRight,

    /// <summary>??</summary>
    Coalesce,
}

/// <summary>二元表达式。</summary>
public sealed record BinaryExpression : Expression
{
    /// <summary>运算符。</summary>
    public BinaryOperator Operator { get; init; }

    /// <summary>左操作数。</summary>
    public Expression Left { get; init; } = new NullLiteralExpression();

    /// <summary>右操作数。</summary>
    public Expression Right { get; init; } = new NullLiteralExpression();
}

/// <summary>一元运算符。</summary>
public enum UnaryOperator
{
    /// <summary>!</summary>
    LogicalNot,

    /// <summary>-</summary>
    Negate,

    /// <summary>+</summary>
    Plus,

    /// <summary>~</summary>
    BitwiseNot,

    /// <summary>前置 ++</summary>
    PreIncrement,

    /// <summary>前置 --</summary>
    PreDecrement,
}

/// <summary>一元表达式。</summary>
public sealed record UnaryExpression : Expression
{
    /// <summary>运算符。</summary>
    public UnaryOperator Operator { get; init; }

    /// <summary>操作数。</summary>
    public Expression Operand { get; init; } = new NullLiteralExpression();
}

/// <summary>后缀 ++ / --。</summary>
public sealed record PostfixExpression : Expression
{
    /// <summary><c>true</c> 表示 ++，<c>false</c> 表示 --。</summary>
    public bool IsIncrement { get; init; }

    /// <summary>操作数（必须可赋值）。</summary>
    public Expression Operand { get; init; } = new NullLiteralExpression();
}

/// <summary>赋值运算符。</summary>
public enum AssignmentOperator
{
    /// <summary>=</summary>
    Assign,

    /// <summary>+=</summary>
    AddAssign,

    /// <summary>-=</summary>
    SubtractAssign,

    /// <summary>*=</summary>
    MultiplyAssign,

    /// <summary>/=</summary>
    DivideAssign,

    /// <summary>%=</summary>
    ModuloAssign,

    /// <summary>&amp;=</summary>
    AndAssign,

    /// <summary>|=</summary>
    OrAssign,

    /// <summary>^=</summary>
    XorAssign,
}

/// <summary>赋值表达式（右结合）。目标必须是变量、字段或数组元素。</summary>
public sealed record AssignmentExpression : Expression
{
    public bool IsReferenceAssignment { get; init; }
    /// <summary>赋值目标。</summary>
    public Expression Target { get; init; } = new NullLiteralExpression();

    /// <summary>赋值运算符。</summary>
    public AssignmentOperator Operator { get; init; }

    /// <summary>右值。</summary>
    public Expression Value { get; init; } = new NullLiteralExpression();
}

/// <summary>成员访问：<c>obj.field</c>、<c>obj.Method</c>、<c>Type.StaticMember</c>、<c>arr.Length</c>。</summary>
public sealed record MemberAccessExpression : Expression
{
    /// <summary>访问目标。</summary>
    public Expression Target { get; init; } = new NullLiteralExpression();

    /// <summary>成员名。</summary>
    public string Member { get; init; } = string.Empty;
}

/// <summary>方法 / 函数调用。</summary>
public sealed record CallExpression : Expression
{
    /// <summary>被调用的目标表达式（标识符或成员访问）。</summary>
    public Expression Callee { get; init; } = new NullLiteralExpression();

    /// <summary>实参列表。</summary>
    public IReadOnlyList<Expression> Arguments { get; init; } = Array.Empty<Expression>();

    /// <summary>显式类型实参，例如 <c>Map&lt;int&gt;(value)</c>。</summary>
    public IReadOnlyList<TypeReference> TypeArguments { get; init; } = Array.Empty<TypeReference>();
}

public sealed record ReferenceArgumentExpression : Expression
{
    public required Expression Target { get; init; }
    public required ParameterPassingMode PassingMode { get; init; }
}

public sealed record OutVariableExpression : Expression
{
    public required string Name { get; init; }
    public required TypeReference Type { get; init; }
}

/// <summary>索引访问：<c>arr[i]</c>，或字符串 <c>s[i]</c>（得到 char）。</summary>
public sealed record IndexExpression : Expression
{
    /// <summary>被索引的表达式。</summary>
    public Expression Target { get; init; } = new NullLiteralExpression();

    /// <summary>下标表达式（int）。</summary>
    public Expression Index { get; init; } = new NullLiteralExpression();
}

/// <summary>new 表达式：对象创建或数组创建。</summary>
public sealed record NewExpression : Expression
{
    /// <summary>被创建的类型。</summary>
    public TypeReference Type { get; init; } = new();

    /// <summary>构造函数实参（数组创建时为空）。</summary>
    public IReadOnlyList<Expression> Arguments { get; init; } = Array.Empty<Expression>();

    /// <summary>数组长度表达式；对象创建时为 <c>null</c>。</summary>
    public Expression? ArrayLength { get; init; }

    /// <summary>内联对象初始化器 <c>{ a = 1 }</c>。</summary>
    public IReadOnlyList<MemberInitializer> Initializers { get; init; } = Array.Empty<MemberInitializer>();
}

/// <summary>对象初始化器中的一项。</summary>
public sealed record MemberInitializer : AstNode
{
    /// <summary>成员名。</summary>
    public string MemberName { get; init; } = string.Empty;

    /// <summary>初始值。</summary>
    public Expression Value { get; init; } = new NullLiteralExpression();
}

/// <summary>类型转换：<c>(int)x</c> 或 <c>x as Derived</c>。</summary>
public sealed record CastExpression : Expression
{
    /// <summary>被转换的表达式。</summary>
    public Expression Operand { get; init; } = new NullLiteralExpression();

    /// <summary>目标类型。</summary>
    public TypeReference TargetType { get; init; } = new();

    /// <summary>是否为 <c>as</c> 转换（引用类型之间，失败得到 null）。</summary>
    public bool IsAsCast { get; init; }
}

/// <summary>类型测试：<c>x is string</c>。</summary>
public sealed record IsExpression : Expression
{
    /// <summary>被测试的表达式。</summary>
    public Expression Operand { get; init; } = new NullLiteralExpression();

    /// <summary>目标类型。</summary>
    public TypeReference TargetType { get; init; } = new();
}

/// <summary>三元条件表达式 <c>condition ? whenTrue : whenFalse</c>。</summary>
public sealed record ConditionalExpression : Expression
{
    /// <summary>条件。</summary>
    public Expression Condition { get; init; } = new NullLiteralExpression();

    /// <summary>条件成立时的值。</summary>
    public Expression WhenTrue { get; init; } = new NullLiteralExpression();

    /// <summary>条件不成立时的值。</summary>
    public Expression WhenFalse { get; init; } = new NullLiteralExpression();
}

/// <summary>插值字符串，例如 <c>$"Hello {name}!"</c>。</summary>
public sealed record InterpolatedStringExpression : Expression
{
    /// <summary>按源码顺序排列的文字片段与嵌入表达式。</summary>
    public IReadOnlyList<Expression> Parts { get; init; } = Array.Empty<Expression>();
}

/// <summary>Lambda 参数，可显式指定类型或由委托签名推断。</summary>
public sealed record LambdaParameter : AstNode
{
    public string Name { get; init; } = string.Empty;
    public TypeReference? Type { get; init; }
    public ParameterPassingMode PassingMode { get; init; }
}

/// <summary>Lambda 表达式。</summary>
public sealed record LambdaExpression : Expression
{
    public bool IsReferenceExpressionBody { get; init; }
    public bool IsAsync { get; init; }
    public IReadOnlyList<LambdaParameter> Parameters { get; init; } = Array.Empty<LambdaParameter>();
    public Expression? ExpressionBody { get; init; }
    public BlockStatement? BlockBody { get; init; }
}
