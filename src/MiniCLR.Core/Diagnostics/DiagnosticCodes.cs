namespace MiniCLR.Core.Diagnostics;

/// <summary>诊断代码的集中定义，便于测试与文档引用，避免字符串散落各处。</summary>
public static class DiagnosticCodes
{
    // ---- 词法 / 语法 ----
    public const string UnexpectedCharacter = "MC1001";
    public const string UnterminatedString = "MC1002";
    public const string InvalidNumber = "MC1003";
    public const string UnexpectedToken = "MC1004";
    public const string ExpectedToken = "MC1005";
    public const string InvalidAssignmentTarget = "MC1006";
    public const string DuplicateModifier = "MC1007";
    public const string InvalidEscapeSequence = "MC1008";
    public const string UnterminatedComment = "MC1009";

    // ---- 语义 ----
    public const string UndefinedVariable = "MC2001";
    public const string UndefinedFunction = "MC2002";
    public const string UndefinedType = "MC2003";
    public const string DuplicateDeclaration = "MC2004";
    public const string TypeMismatch = "MC2005";
    public const string InvalidOperandTypes = "MC2006";
    public const string UndefinedMember = "MC2007";
    public const string AccessViolation = "MC2008";
    public const string WrongArgumentCount = "MC2009";
    public const string InvalidReturn = "MC2010";
    public const string MissingReturn = "MC2011";
    public const string NotCallable = "MC2012";
    public const string NotIndexable = "MC2013";
    public const string InvalidConversion = "MC2014";
    public const string CannotAssignConstant = "MC2015";
    public const string ReadOnlyProperty = "MC2016";
    public const string ControlFlowViolation = "MC2017";
    public const string ConstructorViolation = "MC2018";
    public const string InvalidInitializer = "MC2019";
    public const string DuplicateParameter = "MC2020";
    public const string MissingInterfaceImplementation = "MC2021";
    public const string ConstMustBeConstant = "MC2022";
    public const string DivByZeroConstant = "MC2023";

    // ---- 运行期 ----
    public const string DivisionByZero = "MC3001";
    public const string StackOverflow = "MC3002";
    public const string NullReference = "MC3003";
    public const string IndexOutOfRange = "MC3004";
    public const string CastFailed = "MC3005";
    public const string UncaughtException = "MC3006";
    public const string StepLimitExceeded = "MC3007";
    public const string NullArray = "MC3008";
    public const string InvalidBytecode = "MC3009";
}
