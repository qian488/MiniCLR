# MiniCLR —— 用 C# 实现一个迷你 C# 虚拟机

从零构建一个简化版 .NET Runtime：自己设计一门类似 C# 的小语言，实现它的
**编译器**（词法 / 语法 / 语义 / 字节码）、**栈式虚拟机**、**运行时与垃圾回收**，
以及一个可以断点单步、查看变量的**调试器**。

全部代码用 C# 编写，不依赖任何第三方运行时库。

---

## 快速开始

```powershell
# 构建
dotnet build src/MiniCLR.Cli -c Release

# 运行示例（README 中的程序，输出 80）
dotnet src/MiniCLR.Cli/bin/Release/net8.0/miniclr.dll run samples/readme.mc
```

```
80
```

再看字节码：

```powershell
dotnet src/MiniCLR.Cli/bin/Release/net8.0/miniclr.dll dump samples/readme.mc
```

单步调试并观察求值栈：

```powershell
dotnet src/MiniCLR.Cli/bin/Release/net8.0/miniclr.dll trace samples/basics.mc
```

```
[trace] #1 <main> pc=0 LdcI4 7 sp=10
[trace] #2 <main> pc=1 StLoc 65536 sp=11
[trace] #3 <main> pc=2 LdcI4 3 sp=10
[trace] #4 <main> pc=3 StLoc 65537 sp=11
```

`sp` 是求值栈槽位数，`65536` 是打包了「槽位 0 + 宽度 1」的操作数。

交互式调试（`-b 方法:行` 或 `-b 方法名`）：

```powershell
dotnet src/MiniCLR.Cli/bin/Release/net8.0/miniclr.dll debug samples/oop.mc -b '<main>:66'
```

```
MiniCLR 调试器。命令：continue(c) / step(s) / next(n) / out(o) / vars / statics / bt / quit(q)
暂停于 <main>，源代码行 66（Breakpoint）
  local rect = 0
  local shape = 0
  local asShape = 0
  local square = 0
  local another = 0
(dbg) vars
(dbg) c
```

---

## 它能做什么

```csharp
class Player
{
    int hp = 100;

    void TakeDamage(int damage)
    {
        hp = hp - damage;
    }
}

Player player = new Player();
player.TakeDamage(20);
print(player.hp);      // 80
```

除此之外还支持：

- **类型**：`int` `float` `bool` `char` `string`、数组、类、接口、枚举、内联字段布局的结构体和命名委托
- **控制流**：`if/else`、`switch/case/default`、`while`、`for`、`foreach`、`break`、`continue`
- **面向对象**：字段、方法、构造函数（含 `: base(...)` 和 `: this(...)`）、静态成员、
  属性（含自动属性）、继承、`virtual/override` 虚分派、`interface`
- **异常**：`try/catch/finally`、跨方法异常传播、`throw new exception("...")`、
  内建异常（空引用 / 越界 / 除零 / 栈溢出 / 类型转换 / 断言）
- **字符串**：拼接、`Length`、`ToUpper`、`Substring`、`IndexOf`、`Contains`、
  `Split` 等 12 个内建方法；`==` 按内容比较
- **方法**：重载、泛型虚方法和接口分派、泛型约束、顶层函数，以及 `params`、`ref` 和 `out` 参数
- **表达式**：三元条件、字符串插值、命名委托调用、lambda 和惰性 LINQ 查询
- **异步**：`Task`、`Task<T>`、`async`、`await`、宿主输入、延时和协作取消
- **组织形式**：嵌套命名空间和文件级 `using` 导入
- **垃圾回收**：精确引用扫描、后台标记和压缩，存活对象的句柄保持稳定
- **执行后端**：栈式解释器与 CLR JIT，覆盖标量方法和含对象访问、调用的基本块，类型按首次访问惰性初始化

---

## 项目结构

```
MiniCLR.sln
├── src/
│   ├── MiniCLR.Core/      编译器：词法 → 语法 → 语义 → 字节码
│   ├── MiniCLR.Runtime/   运行时：槽位堆、对象布局、标记压缩 GC
│   ├── MiniCLR.Vm/        虚拟机：指令分发、求值栈、调用栈、内建方法
│   ├── MiniCLR.Debugger/  调试器：断点、单步、变量与调用栈检查
│   └── MiniCLR.Cli/       命令行工具 miniclr
├── tests/MiniCLR.Tests/   NUnit 测试
├── tools/MiniCLR.TestRunner/  进程内 NUnit 运行器（见「测试」一节）
├── tools/MiniCLR.Benchmarks/  性能基准工具
├── samples/*.mc           示例程序
├── docs/                  架构、语言参考、字节码参考、开发路线
└── run-tests.ps1          一键构建 + 全量测试
```

| 模块 | 技术与原理 |
| --- | --- |
| Lexer | 手写有限状态机 |
| Parser | 递归下降 + Pratt 表达式解析 |
| AST | 自定义语法树（记录类型） |
| 语义分析 | 静态类型检查、作用域、槽位分配、常量折叠 |
| IR | BoundTree → 栈式三地址 bc |
| Bytecode | 自定义指令集（见 [docs/bytecode.md](docs/bytecode.md)） |
| VM | Stack-based VM，指令数组 + 求值栈 + 调用栈 |
| Runtime | 槽位堆 + 对象头布局 |
| GC | Mark-Compact（精确扫描编译映像中的根与对象布局） |
| Debugger | 指令级钩子，断点 / 单步 / 变量检查 |

---

## 命令

```
miniclr <命令> <文件.mc> [选项]

  run     <文件>              编译并运行
  compile <文件> [-o 输出]    只编译（报告诊断）
  dump    <文件>              输出字节码反汇编
  trace   <文件>              运行时打印每条指令（含 sp）
  debug   <文件> [-b 方法:行] 交互式调试

选项：
  --gc <槽数>    堆自动回收阈值
  --concurrent-gc <槽数>  后台标记阈值，0 禁用
  --max <指令>   指令数上限（防止死循环）
  --stats        运行结束后打印统计
  --no-jit       禁用 JIT
```

---

## 测试

```powershell
pwsh ./run-tests.ps1                       # 构建 + 全量测试
pwsh ./run-tests.ps1 -Filter Regression    # 只跑回归测试
pwsh ./run-tests.ps1 -NoBuild              # 跳过构建
pwsh ./run-tests.ps1 -NoBuild -Filter BenchmarkInterpretedLoop -Diagnose
```

`-Filter` 按测试全名做不区分大小写的子串匹配。`-Diagnose` 显示测试输出，包括性能用例的指令数、吞吐和 GC 次数。
脚本优先构建解决方案，失败时逐个构建工程。测试通过进程内 NUnit 运行器执行，兼容无法启动 VSTest `testhost` 的受限环境。

运行内置性能场景：

```powershell
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --quick
```

---

## 文档

- [docs/architecture.md](docs/architecture.md) —— 分层结构、编译流水线、槽位布局、GC 设计、取舍
- [docs/language.md](docs/language.md) —— 语言参考（语法、类型、运算符、类、接口、异常）
- [docs/bytecode.md](docs/bytecode.md) —— 指令集、栈布局、调用约定、反汇编示例
- [docs/roadmap.md](docs/roadmap.md) —— 9 个开发阶段的目标、实现位置与验证方式
- [docs/known-issues.md](docs/known-issues.md) —— 已知缺陷、复现条件与后续工作
- [docs/benchmarks.md](docs/benchmarks.md) —— 性能场景、测量方法和历史基线

---

## 示例程序

| 文件 | 内容 |
| --- | --- |
| [samples/readme.mc](samples/readme.mc) | README 中的 `Player` 示例，输出 `80` |
| [samples/basics.mc](samples/basics.mc) | 变量、四则运算、条件、`while`/`for`、`break`/`continue` |
| [samples/oop.mc](samples/oop.mc) | 类、构造函数链、属性、继承、`override`、接口、静态成员 |
| [samples/collections.mc](samples/collections.mc) | 数组、`foreach`、字符串处理 |
| [samples/recursion.mc](samples/recursion.mc) | 阶乘、斐波那契、二分查找、汉诺塔 |
| [samples/exceptions.mc](samples/exceptions.mc) | 用户异常、越界、除零、`finally` |

---

## 设计要点

**槽位布局贯穿全流程。** 语义分析一次性为 this、参数、局部变量分配连续槽位编号，
运行时只需 `SlotBase + slot` 就能寻址，不需要运行期变量名解析——这也是调试器
能直接按槽位读取变量值的原因。

**浮点占两个槽。** 求值栈是 4 字节槽数组，双精度需要两槽，这在指令层面是可见的真实细节。

**断点和单步共用指令前暂停。** 恢复时先执行暂停位置的指令。`step` 执行一条指令，
`next` 在当前帧的下一处源码行停下，`out` 在返回调用者时停下。

**对象句柄独立于槽位地址。** GC 搬移存活对象时更新句柄映射，栈、静态字段及对象内部保存的引用可以继续使用。

更详细的说明见 [docs/architecture.md](docs/architecture.md)。

---

## 实现范围

MiniCLR 的语言与 JIT 支持范围，以及 GC 的暂停执行模型，见 [docs/known-issues.md](docs/known-issues.md)。

---

## 原始目标

> 目标：自己设计一套简单的编程语言，并实现它的编译器、字节码和虚拟机，
> 让程序能够在自己的运行时中执行。这相当于从零构建一个简化版的 .NET Runtime。

整体流程：

```
Source Code → Lexer → Parser → AST → Semantic Analysis
            → Intermediate Representation → Bytecode Compiler
            → Virtual Machine → Runtime Execution
```

第 5 节「MVP 开发路线」的 9 个阶段已全部实现，各阶段的具体落点见
[docs/roadmap.md](docs/roadmap.md)。
