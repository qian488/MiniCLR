# MiniCLR 语言参考

MiniCLR 是 C# 的**小子集**：保留类、方法、字段、属性、继承、接口、数组、异常等核心概念，
并支持类级简单泛型（编译期单态化）；去掉了泛型方法 / 泛型接口、委托、LINQ、`struct`、异步、命名空间等复杂特性。

## 1. 程序结构

一个 `.mc` 文件由**类型声明**与**顶层语句**组成：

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

## 2. 词法

| 类别 | 内容 |
| --- | --- |
| 注释 | `// 行注释`、`/* 块注释 */` |
| 整数 | `42`、`0`（32 位有符号） |
| 浮点 | `3.5`、`0.25`（64 位双精度，统一用 `float` 关键字） |
| 字符串 | `"hello"`，支持 `\n` `\t` `\\` `\"` `\'` `\0` |
| 字符 | `'A'`、`'\n'` |
| 布尔 | `true`、`false` |
| 空引用 | `null` |
| 关键字 | `class interface extends implements public private protected static const void bool int float string char new this base if else while for foreach in return break continue switch case default virtual override is as throw try catch finally params` |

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
| 9 | 赋值 `=` `+=` `-=` `*=` `/=`（右结合） |

语义要点：

- **整数除法**结果向零取整；除数为 0 抛 `DivideByZeroException`，编译期常量除零直接报错。
- **混合算术**：`int` 与 `float` 运算时自动提升为 `float`。
- **`+` 重载**：任一侧为 `string` 时执行字符串拼接（与 C# 一致）。
- **`==` / `!=`**：值类型比较值；引用类型比较引用；与 `null` 比较是引用检查。
- **三元运算符 `?:`** 不支持，会给出明确诊断，请改用 `if / else`。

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

- 选择值类型可以是 `int`、`char`、`bool`、`string`；`char` 会提升为对应的整数码点。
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

- 字段初始化器由编译器合成的 `$init` 方法执行，构造函数会先调用 `$init`。
- 未书写构造函数时，编译器生成默认构造函数。
- 基类构造函数需要参数时，派生类构造函数首语句必须调用 `base(...)`
  （也可写作 `Derived(...) : base(...) { ... }`）。
- 成员不写可见性修饰符时**默认 public**；写 `private` 则仅本类可访问，`protected` 允许派生类访问。
- 最后一个参数可加 `params` 修饰符，且类型必须是数组（例如 `void Log(string prefix, params int[] values)`）：
  - 调用 `Log("x")` 或 `Log("x", 1, 2, 3)` 时，编译器会把实参打包成新数组；
  - 也可以直接传入已有的同类型数组（普通形式，不复制）；
  - `params` 只能出现在最后一个参数，且必须为数组类型，否则报诊断。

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
通过接口类型调用是虚分派。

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

## 13. 泛型（类级单态化）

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
  运行时不需要泛型元数据。
- 模板本身不产生可执行类型；缺少类型实参报 `MC2003`，实参个数与模板不匹配报 `MC2005`。
- **不支持**：泛型方法（`T Foo<T>(...)`）、泛型接口 / 委托、泛型约束（`where`）、协变逆变。
  代码中若出现这些写法不会被静默接受。

## 14. 不支持的特性

以下特性**明确报错**（不会静默忽略）：

- 三元运算符 `?:`
- 顶层函数（全局函数）
- `struct` / 枚举 / 泛型方法 / 泛型接口 / 泛型约束 / 委托 / lambda / LINQ / 命名空间 / `using`
- 方法重载（同名方法 `MC2004`）
- 字符串插值 `$"..."`、逐字字符串 `@"..."`
