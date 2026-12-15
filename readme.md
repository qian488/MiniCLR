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
dotnet src/MiniCLR.Cli/bin/Release/net8.0/miniclr.dll debug samples/oop.mc -b <main>:66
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

- **类型**：`int` `float` `bool` `char` `string` `T[]` 类与接口，以及类级泛型容器（`Box<T>`）
- **控制流**：`if/else`、`while`、`for`、`foreach`、`switch/case/default`、`break`、`continue`
- **参数**：普通参数、`params` 可变参数（最后一个数组参数）
- **泛型**：类级类型参数编译期单态化，支持 `Box<int>`、嵌套 `Box<Box<int>>`、`T[]` 字段与自引用
- **面向对象**：字段、方法、构造函数（含 `: base(...)`）、静态成员、
  属性（含自动属性）、继承、`virtual/override` 虚分派、`interface`
- **异常**：`try/catch/finally`、`throw new exception("...")`、
  内建异常（空引用 / 越界 / 除零 / 栈溢出 / 类型转换 / 断言）
- **字符串**：拼接、`Length`、`ToUpper`、`Substring`、`IndexOf`、`Contains`、
  `Split` 等 12 个内建方法
- **垃圾回收**：精确 Mark-Sweep，自动按堆高水位触发

---

## 项目结构

```
MiniCLR.sln
├── src/
│   ├── MiniCLR.Core/      编译器：词法 → 语法 → 语义 → 字节码
│   ├── MiniCLR.Runtime/   运行时：槽位堆、对象布局、Mark-Sweep GC
│   ├── MiniCLR.Vm/        虚拟机：指令分发、求值栈、调用栈、内建方法
│   ├── MiniCLR.Debugger/  调试器：断点、单步、变量与调用栈检查
│   └── MiniCLR.Cli/       命令行工具 miniclr
├── tests/MiniCLR.Tests/   135 个 NUnit 测试
├── tools/MiniCLR.TestRunner/  进程内 NUnit 运行器（见「测试」一节）
├── tools/MiniCLR.Benchmarks/  性能基准工具（见 docs/benchmarks.md）
├── samples/*.mc           示例程序
├── docs/                  架构、语言参考、字节码参考、开发路线、性能基准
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
| GC | 精确 Mark-Sweep（按类型布局扫描引用槽） |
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
  --max <指令>   指令数上限（防止死循环）
  --stats        运行结束后打印统计
```

---

## 测试

```powershell
pwsh ./run-tests.ps1                       # 构建 + 全量测试
pwsh ./run-tests.ps1 -Filter Regression    # 只跑回归测试
pwsh ./run-tests.ps1 -NoBuild              # 跳过构建
```

```
Passed: 135, Failed: 0, Skipped: 0, Total: 135
```

覆盖范围：词法、语法与错误恢复、语义检查与诊断码、字节码不变量、端到端执行、
GC 存活与回收（含数组精确引用扫描）、调试器断点单步、已修复缺陷回归、示例程序输出、
`switch` / `params` / 泛型容器等语言特性。

性能基准：

```powershell
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --quick
```

基线数据与测量口径见 [docs/benchmarks.md](docs/benchmarks.md)。

> **为什么不用 `dotnet test`？**
> 本项目的开发环境禁止 `Process.EnableRaisingEvents`（`Win32Exception(5)`），
> VSTest 的 `testhost` 无法启动。仓库自带 `tools/MiniCLR.TestRunner`
> （进程内加载测试程序集），用法与输出形式与 `dotnet test` 等价。
> 同理，`dotnet build MiniCLR.sln` 在该环境会在 `ValidateSolutionConfiguration`
> 阶段静默失败（0 错误但退出码 1），所以脚本改为逐个构建工程。

---

## 文档

- [docs/architecture.md](docs/architecture.md) —— 分层结构、编译流水线、槽位布局、GC 设计、取舍
- [docs/language.md](docs/language.md) —— 语言参考（语法、类型、运算符、类、接口、异常）
- [docs/bytecode.md](docs/bytecode.md) —— 指令集、栈布局、调用约定、反汇编示例
- [docs/roadmap.md](docs/roadmap.md) —— 9 个开发阶段的目标、实现位置与验证方式
- [docs/known-issues.md](docs/known-issues.md) —— 已知缺陷、复现条件与后续工作
- [docs/benchmarks.md](docs/benchmarks.md) —— 性能基准工具、场景与基线数据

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

**暂停不能吞指令。** 调试钩子返回 `PauseBefore` 时解释循环会回退 `Pc`，
保证恢复执行时重新取到同一条指令；单步则返回 `PauseAfter` 直接执行。
这个区分是调试器正确性的关键。

**GC 用显式死亡标记。** 类型索引 `0`（`object`）是合法值，所以「已回收」不能用
清零点位表示，而用 `DeadTypeMarker`（`int.MinValue`）。

**对象表按起始槽位索引，不按下标索引。** 回收会从对象列表中间删除元素，保存「列表下标」
会让后续对象的登记位置失效，清除阶段就可能抹掉别的存活对象；现在直接维护
「起始槽位 → 对象大小」的映射，一次清除只触及死对象自己的槽位区间。

更详细的说明见 [docs/architecture.md](docs/architecture.md)。

---

## 已知限制

- 纯解释执行，无 JIT / 寄存器分配
- GC 不压缩堆（只收缩堆顶），存在碎片
- 静态初始化在程序启动时全部执行（非惰性）
- 不支持：三元运算符、顶层函数、方法重载、泛型方法 / 泛型接口 / 泛型约束、委托、`struct`、命名空间
  （类级简单泛型已支持，采用编译期单态化）

这些限制都在编译期或文档中显式说明，不会静默产生错误结果。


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
