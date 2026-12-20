namespace MiniCLR.Core.Bytecode;

/// <summary>类型转换操作（参数化，便于虚拟机统一实现）。</summary>
public enum ConversionOp
{
    /// <summary>无操作。</summary>
    None,

    /// <summary>int → float。</summary>
    IntToFloat,

    /// <summary>float → int（向零截断）。</summary>
    FloatToInt,

    /// <summary>引用类型向下转换（失败抛出异常）。</summary>
    CastReference,

    /// <summary>数组类型向下转换（失败抛出异常）。</summary>
    CastArray,

    /// <summary>引用类型转换，失败得到 null（as）。</summary>
    AsReference,

    BoxValue,
    UnboxValue,
}

/// <summary>
/// MiniCLR 自定义指令集（栈式虚拟机）。
///
/// 约定：
///  - 每条指令都有操作数，针对常见情况编码为紧凑形式；需要额外数据时，后续补一条
///    <see cref="OpCode.LdcI4"/> 作为如下指令的数据行（例如 LdLoc 之后跟 LdLoc + LdcI4 槽位）。
///  - 为了保持虚拟机解释循环简单、可读，指令与操作数的对应关系见 <see cref="OpCode"/> 各成员注释。
/// </summary>
public enum OpCode : byte
{
    /// <summary>空操作（行号标记 / 断点位置）。</summary>
    Nop = 0,

    // ------------------------------------------------------------------ 常量 ------------------------------------------------------------------
    /// <summary>压入 int32 常量（操作数为该常量）。</summary>
    LdcI4 = 1,

    /// <summary>压入 double 常量（操作数为常量池中浮点索引）。</summary>
    LdcR8 = 2,

    /// <summary>压入 bool 常量（操作数 0/1）。</summary>
    LdcBool = 3,

    /// <summary>压入字符常量（操作数为 char 值）。</summary>
    LdcChar = 4,

    /// <summary>压入字符串常量（操作数为常量池中字符串索引）。</summary>
    LdcString = 5,

    /// <summary>压入 null。</summary>
    LdcNull = 6,

    // ------------------------------------------------------------------ 变量 ------------------------------------------------------------------
    /// <summary>压入局部变量（操作数为槽位）。</summary>
    LdLoc = 7,

    /// <summary>存入局部变量（操作数为槽位）。</summary>
    StLoc = 8,

    /// <summary>压入参数（操作数为槽位，槽位 0 为 this 或第一个参数）。</summary>
    LdArg = 9,

    /// <summary>存入参数（操作数为槽位）。</summary>
    StArg = 10,

    /// <summary>压入 this（槽位 0）。</summary>
    LdThis = 11,

    // ------------------------------------------------------------------ 字段 ------------------------------------------------------------------
    /// <summary>压入实例字段（操作数为字段在实例数据中的槽位；接收者由前一条指令压栈）。</summary>
    LdFld = 12,

    /// <summary>存入实例字段（操作数为槽位；栈上为值、接收者）。</summary>
    StFld = 13,

    /// <summary>压入静态字段（操作数为静态槽位）。</summary>
    LdSfld = 14,

    /// <summary>存入静态字段（操作数为静态槽位）。</summary>
    StSfld = 15,

    // ------------------------------------------------------------------ 栈 ------------------------------------------------------------------
    /// <summary>复制栈顶值槽位（操作数为槽位数 1 或 2）。</summary>
    Dup = 16,

    /// <summary>复制栈顶的两个值（操作数表示槽位数；用于保存地址：array、index）。</summary>
    Dup2 = 17,

    /// <summary>弹出值槽位（操作数为槽位数 1 或 2）。</summary>
    Pop = 18,

    // ------------------------------------------------------------------ 数组 ------------------------------------------------------------------
    /// <summary>创建数组（操作数为元素类型信息索引；栈顶为长度）。</summary>
    NewArr = 90,

    /// <summary>压入数组长度。</summary>
    LdLen = 91,

    /// <summary>压入数组元素（栈上为数组、下标）。</summary>
    LdElem = 92,

    /// <summary>存入数组元素（栈上为数组、下标、值）。</summary>
    StElem = 93,
    LdElemField = 94,
    StElemField = 95,

    // ------------------------------------------------------------------ 对象 ------------------------------------------------------------------
    /// <summary>创建对象（操作数为类信息索引），对象所有数据槽初始化为 0/null。</summary>
    NewObj = 22,

    /// <summary>创建异常对象（操作数为内置异常种类）。</summary>
    NewExc = 23,

    /// <summary>接收者为 null 时抛出 NullReferenceException（不弹出接收者）。</summary>
    CheckNotNull = 24,

    /// <summary>抛出栈顶异常对象（弹出）。</summary>
    Throw = 25,

    /// <summary>按对象求出其类型信息索引并压栈（null 压入 -1）。</summary>
    TypeOf = 26,

    // ------------------------------------------------------------------ 整数运算 ------------------------------------------------------------------
    /// <summary>整数加。</summary>
    AddI4 = 27,

    /// <summary>整数减。</summary>
    SubI4 = 28,

    /// <summary>整数乘。</summary>
    MulI4 = 29,

    /// <summary>整数除（除零抛出 DivideByZeroException）。</summary>
    DivI4 = 30,

    /// <summary>整数取模（除零抛出 DivideByZeroException）。</summary>
    RemI4 = 31,

    /// <summary>整数取负。</summary>
    NegI4 = 32,

    /// <summary>整数按位取反。</summary>
    NotI4 = 33,

    /// <summary>整数按位与。</summary>
    AndI4 = 34,

    /// <summary>整数按位或。</summary>
    OrI4 = 35,

    /// <summary>整数按位异或。</summary>
    XorI4 = 36,

    /// <summary>左移。</summary>
    ShlI4 = 37,

    /// <summary>算术右移。</summary>
    ShrI4 = 38,

    // ------------------------------------------------------------------ 浮点运算 ------------------------------------------------------------------
    /// <summary>int → float。</summary>
    ConvI4F8 = 39,

    /// <summary>float → int（向零截断）。</summary>
    ConvF8I4 = 40,

    /// <summary>浮点加。</summary>
    AddF8 = 41,

    /// <summary>浮点减。</summary>
    SubF8 = 42,

    /// <summary>浮点乘。</summary>
    MulF8 = 43,

    /// <summary>浮点除。</summary>
    DivF8 = 44,

    /// <summary>浮点取模。</summary>
    RemF8 = 45,

    /// <summary>浮点取负。</summary>
    NegF8 = 46,

    /// <summary>浮点乘方。</summary>
    PowF8 = 47,

    // ------------------------------------------------------------------ 比较 ------------------------------------------------------------------
    /// <summary>整数相等比较。</summary>
    CeqI4 = 48,

    /// <summary>整数不等比较。</summary>
    CneI4 = 49,

    /// <summary>整数小于。</summary>
    CltI4 = 50,

    /// <summary>整数小于等于。</summary>
    CleI4 = 51,

    /// <summary>整数大于。</summary>
    CgtI4 = 52,

    /// <summary>整数大于等于。</summary>
    CgeI4 = 53,

    /// <summary>浮点相等比较。</summary>
    CeqF8 = 54,

    /// <summary>浮点不等比较。</summary>
    CneF8 = 55,

    /// <summary>浮点小于。</summary>
    CltF8 = 56,

    /// <summary>浮点小于等于。</summary>
    CleF8 = 57,

    /// <summary>浮点大于。</summary>
    CgtF8 = 58,

    /// <summary>浮点大于等于。</summary>
    CgeF8 = 59,

    /// <summary>引用相等比较。</summary>
    CeqRef = 60,

    /// <summary>引用不等比较。</summary>
    CneRef = 61,

    /// <summary>逻辑取反（bool）。</summary>
    Not = 62,

    // ------------------------------------------------------------------ 控制流 ------------------------------------------------------------------
    /// <summary>无条件跳转（操作数为相对位移，目标 = 当前指令索引 + 1 + 位移）。</summary>
    Br = 63,

    /// <summary>栈顶 bool 为 false 时跳转（弹出）。</summary>
    BrFalse = 64,

    /// <summary>栈顶 bool 为 true 时跳转（弹出）。</summary>
    BrTrue = 65,

    /// <summary>返回 void。</summary>
    Ret = 66,

    /// <summary>返回栈顶值。</summary>
    RetVal = 67,

    // ------------------------------------------------------------------ 调用 ------------------------------------------------------------------
    /// <summary>调用静态方法（操作数为方法索引）。</summary>
    Call = 68,

    /// <summary>调用实例方法（栈上有接收者；操作数为方法索引）。</summary>
    CallVirt = 69,

    /// <summary>按虚方法表调用（栈上有接收者；操作数为虚方法槽位）。</summary>
    CallSlot = 70,

    // ------------------------------------------------------------------ 类型 ------------------------------------------------------------------
    /// <summary>类型转换（操作数为 ConversionOp；之后跟一条 LdcI4 或 LdcR8 表示目标类型信息索引）。</summary>
    Conv = 71,

    /// <summary>类型测试（操作数为目标类型信息索引），结果压入 bool。</summary>
    IsInst = 72,

    // ------------------------------------------------------------------ 异常 ------------------------------------------------------------------
    /// <summary>结束 finally 块，恢复挂起的分支或异常传播。</summary>
    EndFinally = 73,

    /// <summary>抛出指定的内置运行时异常（操作数为 RuntimeExceptionKind）。</summary>
    ThrowRuntime = 74,

    /// <summary>标记 catch 处理开始：把当前异常保存到操作数指定的局部槽位。</summary>
    Catch = 75,

    // ------------------------------------------------------------------ 平台 ------------------------------------------------------------------
    /// <summary>按值种类打印栈顶值（操作数为 ValueKindCode）。</summary>
    Print = 76,

    /// <summary>打印换行。</summary>
    Println = 77,

    /// <summary>断言（栈顶 bool；失败抛出 AssertionException）。</summary>
    Assert = 78,

    /// <summary>字符串插值格式化（操作数为参数个数；栈上为模板、参数数组的各个元素）。</summary>
    StringFormat = 79,

    /// <summary>跳转到相对目标，依次执行退出区间的 finally 处理块。</summary>
    Leave = 80,

    /// <summary>创建委托：低 16 位方法索引，高 16 位委托类型索引。</summary>
    NewDelegate = 81,

    /// <summary>调用委托：操作数为显式实参槽数。</summary>
    InvokeDelegate = 82,

    /// <summary>组合两个同签名委托。</summary>
    CombineDelegate = 83,

    /// <summary>从委托调用列表移除最后一个匹配目标。</summary>
    RemoveDelegate = 84,

    /// <summary>执行指定的结构体构造函数并把内联值压入栈。</summary>
    NewValue = 85,

    /// <summary>压入局部变量的托管位置。</summary>
    LdLocAddress = 86,
    /// <summary>压入静态字段的托管位置。</summary>
    LdStaticAddress = 87,
    /// <summary>从对象引用取得字段的托管位置。</summary>
    LdFieldAddress = 88,
    /// <summary>从数组及下标取得元素或其子字段的托管位置。</summary>
    LdElementAddress = 89,
    /// <summary>调整栈顶托管位置的槽偏移。</summary>
    OffsetAddress = 96,
    /// <summary>从托管位置读取指定宽度的数据。</summary>
    LdIndirect = 97,
    /// <summary>向托管位置写入指定宽度的数据。</summary>
    StIndirect = 98,

    /// <summary>等待栈顶任务，操作数为任务结果槽宽。</summary>
    AwaitTask = 99,

    /// <summary>创建在下一调度轮完成的任务，操作数为 Task 类型索引。</summary>
    YieldTask = 100,

    /// <summary>从查询生产者委托创建惰性游标。</summary>
    NewQueryCursor = 106,
    /// <summary>游标推进到下一元素，操作数为游标局部槽。</summary>
    QueryMoveNext = 107,
    /// <summary>复制游标当前元素，操作数为游标局部槽。</summary>
    QueryCurrent = 108,
    /// <summary>挂起查询方法并产出当前元素。</summary>
    QueryYield = 109,
    /// <summary>关闭查询游标，执行挂起查询中的清理语句。</summary>
    QueryDispose = 110,
}

/// <summary>值种类（打印与类型识别）。</summary>
public enum ValueKindCode
{
    /// <summary>int。</summary>
    Int = 0,

    /// <summary>float。</summary>
    Float = 1,

    /// <summary>bool。</summary>
    Bool = 2,

    /// <summary>char。</summary>
    Char = 3,

    /// <summary>string。</summary>
    String = 4,
}

/// <summary>运行时内置异常种类。</summary>
public enum RuntimeExceptionKind
{
    /// <summary>NullReferenceException。</summary>
    NullReference = 0,

    /// <summary>IndexOutOfRangeException。</summary>
    IndexOutOfRange = 1,

    /// <summary>DivideByZeroException。</summary>
    DivideByZero = 2,

    /// <summary>StackOverflowException。</summary>
    StackOverflow = 3,

    /// <summary>InvalidCastException。</summary>
    InvalidCast = 4,

    /// <summary>AssertionException（assert 失败）。</summary>
    Assertion = 5,

    /// <summary>用户代码通过 throw 抛出的异常。</summary>
    User = 6,

    /// <summary>异步操作已取消。</summary>
    OperationCanceled = 7,
}
