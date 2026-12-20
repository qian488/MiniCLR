# MiniCLR 语言参考

MiniCLR 实现一套 C# 风格的静态类型语言，包含类、继承、接口、值类型、委托、泛型、数组与异常处理。
泛型以编译期单态化实现，各项语言规则与支持范围如下。

## 1. 程序结构

一个 `.mc` 文件可包含类型声明、命名空间、顶层函数和顶层语句。

```
// 顶层语句是程序入口，按书写顺序执行
int x = 1;
print(x);

class Player
{
    int hp = 100;
}
```

顶层语句被编译器包装成一个隐式入口方法 `$main`。变量可以在顶层语句中直接声明，
这些变量属于 `$main` 的局部变量。

顶层函数作为编译器生成的静态方法，可以互相调用或递归。

```csharp
int Add(int a, int b) { return a + b; }
print(Add(2, 3));

namespace Library.Tools {
    class Calculator { static int Read() { return 9; } }
}
print(Library.Tools.Calculator.Read());
```

命名空间支持嵌套。文件级 `using Library.Tools;` 将该命名空间导入类型查找，限定名称也可直接引用类型。

## 2. 词法

| 类别 | 内容 |
| --- | --- |
| 注释 | `// 行注释`、`/* 块注释 */` |
| 整数 | `42`、`0`（32 位有符号） |
| 浮点 | `3.5`、`0.25`（64 位双精度，统一用 `float` 关键字） |
| 字符串 | `"hello"`，支持 `\n` `\t` `\\` `\"` `\'` `\0` |
| 插值 / 逐字字符串 | `$"value={x}"`、`@"C:\work"` |
| 字符 | `'A'`、`'\n'` |
| 布尔 | `true`、`false` |
| 空引用 | `null` |
| 关键字 | `class interface struct enum delegate namespace using extends implements public private protected static const void bool int float string char new this base if else while for foreach in return break continue switch case default virtual override is as throw try catch finally params` |

## 3. 类型

| 类型 | 说明 | 槽位 |
| --- | --- | --- |
| `int` | 32 位有符号整数 | 1 |
| `float` | 64 位双精度 | **2** |
| `bool` | 布尔 | 1 |
| `char` | 16 位字符 | 1 |
| `string` | 不可变字符串（引用类型） | 1 |
| `T[]` | 数组 | 1 |
| 类 / 接口 | 引用类型 | 1 |
| `Box<T>` | 泛型类（编译期按类型实参单态化为独立类型） | 1 |
| `enum` | 具有独立编译类型的 32 位枚举值 | 1 |
| `struct` | 连续存放各字段的值类型 | 按布局决定 |
| `delegate` | 具名调用签名的托管引用 | 1 |

`float` 占两个槽位是运行时的真实布局细节：求值栈是 4 字节槽数组，双精度需要两槽。

## 4. 运算符

按优先级从高到低：

| 优先级 | 运算符 |
| --- | --- |
| 1 | `()` `[]` `.` 后缀 `++` `--` |
| 2 | 前缀 `++` `--` `!` `-` `~` |
| 3 | `*` `/` `%` |
| 4 | `+` `-` |
| 5 | `<` `<=` `>` `>=` |
| 6 | `==` `!=` |
| 7 | `&&` `\|\|` |
| 8 | `??` |
| 9 | 三元 `?:`（右结合） |
| 10 | 赋值 `=` `+=` `-=` `*=` `/=`（右结合） |

语义要点：

- **整数除法**结果向零取整；除数为 0 抛 `DivideByZeroException`，编译期常量除零直接报错。
- **混合算术**：`int` 与 `float` 运算时自动提升为 `float`。
- **`+` 重载**：任一侧为 `string` 时执行字符串拼接（与 C# 一致）。
- **`==` / `!=`**：值类型比较值；引用类型比较引用；与 `null` 比较是引用检查。
- **三元运算符 `?:`** 要求布尔条件，仅执行选中的分支。两个分支必须有兼容的值类型或引用类型。

## 5. 语句

```csharp
int a = 1;                 // 变量声明
const int N = 10;          // 常量
a = 2;                     // 赋值
a += 3;                    // 复合赋值
a++;                       // 自增

if (cond) { ... } else { ... }
while (cond) { ... }
for (int i = 0; i < N; i++) { ... }
foreach (int v in array) { ... }

switch (value)
{
    case 1: ...; break;
    case 2:
    case 3: ...; break;     // 多个标签共享同一分支
    default: ...; break;
}

break;
continue;

return;
return expr;

throw new exception("消息");

try { ... }
catch (exception e) { ... }
finally { ... }
```

`switch` 规则：

- 选择值类型可以是 `int`、`char`、`bool`、`string` 或枚举。
- `case` 标签必须是编译期常量；重复标签报 `MC2017`（控制流诊断）。
- 每个分支必须以 `break` / `continue` / `return` / `throw` 等方式结束，**不允许贯穿到下一个分支**
  （空分支或仅含共享标签的分支除外）。
- `string` 比较按内容进行（调用 `$string_equals`），不是引用比较。
- 没有 `default` 且无匹配标签时，直接跳到 `switch` 之后继续执行。

变量作用域是**块作用域**：内层块可以遮蔽外层同名变量，同一块内不允许重复声明。

## 6. 类

```csharp
class Player
{
    int hp = 100;                       // 字段（可带初始值）
    static int count = 0;               // 静态字段

    Player(int initial)                 // 构造函数
    {
        hp = initial;
    }

    void TakeDamage(int damage)         // 实例方法
    {
        hp = hp - damage;
    }

    static int Count()                  // 静态方法
    {
        return count;
    }

    int Hp                              // 属性
    {
        get { return hp; }
        set { hp = value; }
    }

    int Score { get; set; }             // 自动属性
}
```

规则：

- 类构造函数完成基类构造后，通过编译器合成的 `$init` 执行字段初始化器，再进入自身的构造函数体。
- 未书写构造函数时，编译器生成默认构造函数。
- 基类构造函数需要参数时，派生类构造函数首语句必须调用 `base(...)`
  （也可写作 `Derived(...) : base(...) { ... }`）。
- 成员不写可见性修饰符时**默认 public**；写 `private` 则仅本类可访问，`protected` 允许派生类访问。
- 最后一个参数可加 `params` 修饰符，且类型必须是数组（例如 `void Log(string prefix, params int[] values)`）：
  - 调用 `Log("x")` 或 `Log("x", 1, 2, 3)` 时，编译器会把实参打包成新数组；
  - 也可以直接传入已有的同类型数组（普通形式，不复制）；
  - `params` 只能出现在最后一个参数，且必须为数组类型，否则报诊断。
- 同名方法及构造函数可按不同参数类型声明。调用优先选择匹配的具体签名，无法唯一匹配时报告诊断。
- 类构造函数可用 `: this(args)` 将同一对象交给当前类的另一个构造函数。整条调用链只执行一次基类构造和字段初始化，编译器会拒绝循环调用。
- 类型在首次访问静态成员或创建实例时初始化。初始化失败后，后续访问仍会传播缓存的异常。

## 7. 继承与虚方法

```csharp
class Animal
{
    protected string name;
    Animal(string n) { name = n; }

    virtual string Speak() { return "..."; }
    string Name() { return name; }
}

class Dog extends Animal
{
    Dog() : base("dog") { }
    override string Speak() { return "woof"; }
}

Animal a = new Dog();
print(a.Speak());   // woof —— 虚分派
print(a.Name());    // dog  —— 基类方法
```

- `override` 必须对应基类的 `virtual`（或已 `override`）方法。
- 虚调用按**运行时类型**分派；非虚调用按声明类型静态绑定。
- 字段布局：派生类字段从基类字段之后开始，基类字段偏移不变。

## 8. 接口

```csharp
interface IShape
{
    int Area();
}

class Square implements IShape
{
    int side;
    Square(int s) { side = s; }
    int Area() { return side * side; }
}

IShape shape = new Square(3);
print(shape.Area());   // 9
```

实现接口的类必须提供接口中所有方法的实现，否则报 `MC2021`。
通过接口类型调用是虚分派，接口属性的 `get`、`set` 也通过对应的访问器槽分派。

## 9. 数组

```csharp
int[] numbers = new int[5];
numbers[0] = 7;

foreach (int v in numbers) { print(v); }
print(numbers.Length);
```

- 新数组元素初始化为默认值（数值为 0，引用为 `null`）。
- 越界访问抛 `IndexOutOfRangeException`。

## 10. 字符串

内建方法（由虚拟机内联实现）：

| 成员 | 说明 |
| --- | --- |
| `Length` | 长度 |
| `ToUpper()` / `ToLower()` | 大小写转换 |
| `Trim()` | 去首尾空白 |
| `Substring(start)` / `Substring(start, length)` | 子串 |
| `IndexOf(value)` | 查找，找不到为 -1 |
| `Contains(value)` | 包含 |
| `StartsWith(value)` / `EndsWith(value)` | 前后缀 |
| `Replace(old, new)` | 替换 |
| `IsNullOrEmpty(value)` | 静态：是否为空 |
| `Split(separator)` | 按字符分割 |

字符串拼接：`"a" + 1 + "b"` → `"a1b"`。拼接由 `$string_format` 指令完成，
各操作数先被转换为字符串（`$format_int` / `$format_float` / `$format_bool` / `$format_ref`）。

插值字符串 `$"x={x}, result={x > 0 ? 1 : 0}"` 按源码顺序求值嵌入表达式，`{{` 和 `}}` 表示字面花括号。
逐字字符串 `@"C:\work"` 保留反斜杠和换行，内部引号写为 `""`。

## 11. 内建函数

| 函数 | 说明 |
| --- | --- |
| `print(x)` | 输出，不换行 |
| `println(x)` / `printLine(x)` | 输出并换行 |
| `println()` | 只换行 |
| `assert(cond)` | 断言，失败抛 `AssertionException` |
| `print(a, b, c)` | 多参数按顺序拼接输出 |

## 12. 异常

```csharp
try
{
    account.Withdraw(1000);
}
catch (exception e)
{
    print(e.Message);
}
finally
{
    // 离开 try/catch 时执行清理
}
```

正常离开 `try/catch`、执行 `return`、通过 `break` 或 `continue` 跳出保护区，以及异常向外传播时，都会执行 `finally`。
退出多层保护区时，清理块从内向外执行。返回表达式先求值，再执行清理。如果 `finally` 抛出的异常继续向外传播，
它会取代原先挂起的退出操作。编译器会拒绝用 `return`、`break` 或 `continue` 跳出 `finally` 本身。

运行时可抛出的内建异常：`NullReferenceException`、`IndexOutOfRangeException`、
`DivideByZeroException`、`StackOverflowException`、`InvalidCastException`、`AssertionException`。
用户可以用 `throw new exception("消息")` 抛出异常，`catch (exception e)` 中通过 `e.Message` 读取消息。

## 13. 泛型（编译期单态化）

```csharp
class Box<T>
{
    T value;
    Box(T initial) { value = initial; }
    T Get() { return value; }
    void Set(T next) { value = next; }
}

Box<int> ints = new Box<int>(42);
Box<string> texts = new Box<string>("hi");
Box<Box<int>> nested = new Box<Box<int>>(new Box<int>(5));
```

规则与现状：

- 支持**类级类型参数**（`class Box<T>`、`class Pair<A, B>`）与作为字段 / 参数 / 返回值 / 局部变量 / 数组元素
  出现的类型实参（如 `T[]`、`Box<Box<int>>`、`Node<T> next`）。
- 实现方式是**编译期单态化**：每个不同的类型实参组合生成一个独立的具体类型
  （名字形如 `Box<int>`），走完整的声明、字段布局、方法绑定与字节码生成流程，
  虚调用和接口调用按实际接收者分派到对应闭合特化。
- 模板本身不产生可执行类型；缺少类型实参报 `MC2003`，实参个数与模板不匹配报 `MC2005`。
- 泛型方法可指定实参或从调用参数推断类型参数，可作为类的虚方法、重写方法或接口成员。重写沿用基方法的泛型约束。
- 类和方法支持 `where T : class`、`where T : struct`、基类或接口类型约束及 `new()` 约束。
- 泛型结构体、接口和委托也按类型实参生成具体类型。
- 泛型接口可使用 `out` 声明协变和 `in` 声明逆变，例如 `interface IRead<out T> { T Read(); }`。变异转换适用于引用类型实参，并用于接口成员调用和运行时 `is`、`as` 与显式转换。精确接口优先，多条兼容路径按声明顺序选择。

```csharp
interface IReader<T> { T Read(); }
class Reader implements IReader<int> { int Read() { return 7; } }
class Utility {
    static T Identity<T>(T value) { return value; }
}
IReader<int> reader = new Reader();
print(Utility.Identity(reader.Read()));
```

## 14. 枚举和结构体

```csharp
enum State { Idle, Running = 3, Stopped }
print((int)State.Stopped); // 4

struct Point {
    int x = 1;
    float y;
    Point(float height) { y = height; }
}
Point first = new Point(3.5) { x = 2 };
Point second = first;
second.x = 8;
print(first.x); // 2
```

枚举成员可使用整数常量表达式赋值，后续省略的值自动递增。枚举以独立类型检查、一个整数槽存储。
结构体按连续槽布局保存字段，最多占用 255 槽。赋值、参数、返回值与数组元素均按值复制，嵌套字段中的引用也参与精确 GC。
显式构造函数按重载规则选择，字段声明初始化器按声明顺序在构造函数体前执行，`{ x = 2 }` 这样的字段赋值在构造函数返回后执行。
没有显式构造函数时，`new Point()` 会运行字段声明初始化器，也可使用位置参数按声明顺序提供全部字段。
未初始化的局部变量、数组元素，以及只声明有参构造函数时的 `new Point()`，使用字段零值。
结构体可声明静态字段、实例与静态方法、自动与自定义属性，并可实现接口。对局部变量、字段或数组元素调用实例方法时，`this` 指向实际存储。
临时值的实例方法在副本上执行。赋给 `object` 或兼容接口时，装箱会复制结构体。随后通过接口调用可以修改盒内副本，显式拆箱再复制出值。
初次访问静态成员或执行显式构造函数时，虚拟机按声明顺序初始化静态字段和自动属性。

## 15. 委托和 lambda

```csharp
delegate T Operation<T>(T value);
int Double(int value) { return value * 2; }
Operation<int> first = Double;
Operation<int> second = value => value + 1;
Operation<int> both = first + second;
print(both(5));           // 6
both -= second;
print(both.Invoke(5));    // 10
```

委托创建时绑定目标方法及接收者，通过 `()` 或 `Invoke` 调用。方法组签名须与委托匹配，lambda 由委托提供参数和返回类型。
使用委托类型的参数可以直接接收 lambda，例如 `Apply(value => value * 2)`。
同一委托类型可以用 `+` 或 `+=` 按从左到右的顺序组合。调用时依次传入同一组实参，并返回最后一个目标的结果。
目标抛出异常时，后续目标停止执行。`-` 和 `-=` 从左侧移除最后一个连续匹配的调用序列，移除后为空则返回 `null`。
相等比较检查委托类型及按顺序排列的目标方法和接收者。
泛型委托可用 `out` 和 `in` 声明引用类型实参的协变和逆变。例如 `delegate R Mapper<in T, out R>(T value);`
允许接受更宽输入或返回更窄结果的闭合委托赋给兼容类型，运行时转换使用相同规则。
所有实现范围以 [known-issues.md](known-issues.md) 为准。

## 16. 引用参数

```csharp
void Update(ref int number, out int doubled) {
    number += 1;
    doubled = number * 2;
}

int value = 4;
int result;
Update(ref value, out result);
print(value, ",", result); // 5,10
```

调用处写出对应的 `ref` 或 `out`，变量类型须与形参一致。可传递可写局部变量、字段、数组元素或转发已有引用参数。
`out` 可在调用处声明具名变量，例如 `Update(ref value, out var result)`，类型由形参推断。
写入直接更新原位置，同一位置传给多个参数时共享修改。`out` 参数须在读取前和正常返回前完成赋值。

```csharp
ref int At(int[] values, int index) { return ref values[index]; }
int[] values = new int[2];
ref int alias = ref At(values, 0);
alias = 7;
alias = ref At(values, 1);
alias = 9;
print(values[0], ",", values[1]); // 7,9
```

`ref` 局部可用 `= ref` 改绑。`ref` 返回可以来自寿命足够长的字段、数组元素、静态存储或引用参数。
结构体实例方法可返回接收者的字段引用，其有效范围由接收者的存储位置决定。当前帧的普通局部变量不能作为引用返回。

## 17. 异步任务

```csharp
async Task<int> Compute(int input) {
    await Task.Yield();
    return input * 2;
}

Task<int> pending = Compute(21);
print(await pending); // 42
```

异步调用先执行到完成或第一个未完成的 `await`。`Task.Yield()` 将剩余执行交给 VM 的 FIFO 调度队列。
任务结束后，等待处取得返回值或接收异常。挂起跨越 `try`、`catch` 和 `finally` 时，虚拟机保留异常展开与局部变量状态。
可在顶层语句、异步方法和异步 lambda 中使用 `await`。接口可声明返回任务的方法，并由异步方法实现。
`async` 方法可声明在类上、顶层或作为结构体静态方法，形参按值传递。

```csharp
CancellationToken token = CancellationToken.Create();
Task delay = Task.Delay(5000, token);
token.Cancel();
try { await delay; } catch (exception error) { print(error.Message); }
```

`Task.Delay(milliseconds)` 等待宿主定时器。`Task.ReadLine()` 返回 `Task<string>`，输入结束时结果为 `null`。
两者都可接收取消令牌。`IsCancellationRequested()` 查询状态，`ThrowIfCancellationRequested()` 在已取消时抛出异常。
CLI 的 `run` 和 `trace` 从标准输入读行。嵌入应用可设置 `VirtualMachineOptions.AsyncReadLine`，通过 `RunAsync()` 或 `ResumeAsync()` 异步等待宿主完成。

## 18. 查询表达式

```csharp
int[] values = new int[3];
values[0] = 4;
values[1] = 1;
values[2] = 3;

var query = from value in values
            where value > 1
            let doubled = value * 2
            orderby doubled descending
            select doubled;

foreach (var value in query) print(value, " "); // 8 6
```

查询可使用重复的 `from`、过滤 `where`、投影 `select`、值绑定 `let`、等值 `join`、分组 `group ... by`、
多键稳定排序 `orderby`，以及 `into` 继续子句。`join ... into` 产生匹配项数组，`group ... by` 产生带 `Key` 和 `Values` 的可遍历分组。
首个源在创建查询时求值，其余查询逻辑在 `foreach` 或 `ToArray()` 时执行。每次枚举取得独立游标，`break` 会停止后续元素求值。
排序、分组和连接按操作需要缓冲输入。分组和连接通过哈希表查找键并保持源顺序。连接键使用共同类型，忽略内侧空引用键。字符串键按序数比较。
用户类型可通过无参 `GetEnumerator()` 返回枚举器。枚举器提供 `bool MoveNext()` 和可读的 `Current` 属性，以及可选的 `void Dispose()`。
查询和 `foreach` 都可使用这种类型，退出循环时会清理枚举器，包括 `break`、提前返回和异常传播。
