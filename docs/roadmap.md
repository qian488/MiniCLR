# MiniCLR 开发路线（阶段 1–9）

每个阶段都说明**目标、实现位置、完成判据与验证方式**。本文按实际实现顺序记录，
并如实标注当前状态。

| 阶段 | 主题 | 状态 |
| --- | --- | --- |
| 1 | 词法分析 | ✅ 完成 |
| 2 | 语法分析与 AST | ✅ 完成 |
| 3 | 语义分析（类型、作用域、符号） | ✅ 完成 |
| 4 | 中间表示 / 字节码生成 | ✅ 完成 |
| 5 | 栈式虚拟机 | ✅ 完成 |
| 6 | 运行时对象模型与堆布局 | ✅ 完成 |
| 7 | Mark-Sweep 垃圾回收 | ✅ 完成 |
| 8 | 异常处理与标准库 | ✅ 完成 |
| 9 | 调试器与工具链 | ✅ 完成 |

---

## 阶段 1：词法分析

**目标**：把源码切分为带位置信息的 token 序列。

**实现**：`src/MiniCLR.Core/Lexing/Lexer.cs`、`Token.cs`。

- 手写状态机；关键字与标识符共用一个扫描路径，再查关键字表。
- 支持行注释、块注释（含未闭合诊断）、字符串转义、字符字面量、浮点与整数。
- 每个 token 携带 `SourceSpan(Start, Length, Line, Column)`，行列从 1 开始。

**验证**：`tests/MiniCLR.Tests/LexerTests.cs`（8 个用例）。

---

## 阶段 2：语法分析与 AST

**目标**：把 token 序列解析为抽象语法树。

**实现**：`src/MiniCLR.Core/Parsing/Parser.cs`、`Ast/Ast.cs`。

- 递归下降处理语句与声明；表达式用 Pratt 解析处理优先级。
- 错误恢复：语法错误后跳到同步点继续，让一次编译报告多个问题。
- 构造函数的两种写法都支持：`Ctor(...) { }` 与 `Ctor(...) : base(...) { }`。

**验证**：`tests/MiniCLR.Tests/ParserTests.cs`（10 个用例）。

---

## 阶段 3：语义分析

**目标**：确定类型、解析符号、检查合法性，产出可直接生成字节码的 BoundTree。

**实现**：`src/MiniCLR.Core/Semantics/`。

- `CompilationBuilder`：声明阶段。建立类型表、解析继承与接口、合成编译器成员、分配字段与虚方法槽位。
- `SemanticAnalyzer` + `MethodBinder`：绑定阶段。类型检查、作用域管理、隐式转换插入。
- `ConstantFolder`：编译期常量折叠（算术、比较、转换）。
- 诊断码分段：`MC1xxx` 词法/语法、`MC2xxx` 语义、`MC3xxx` 运行时。

**关键设计**：槽位在语义阶段一次性分配完毕（this=0，参数紧随，局部变量在后），
运行时只需 `SlotBase + slot` 即可寻址。

**验证**：`tests/MiniCLR.Tests/SemanticTests.cs`（14 个用例）。

---

## 阶段 4：中间表示与字节码生成

**目标**：把 BoundTree 翻译成栈式三地址字节码。

**实现**：`src/MiniCLR.Core/CodeGenerator.cs`、`Bytecode/OpCode.cs`、`Bytecode/MethodBody.cs`、`ImageData.cs`。

- `MethodEmitter` 逐节点发射指令，同时静态跟踪求值栈深度。
- 分支用相对位移，回填统一处理。
- `NewObj` 负责插入接收者并进入构造函数帧；构造函数返回时把对象留在栈上。
- 字符串拼接折叠为 `StringFormat` 指令。
- 空方法体补终止指令，避免 `Pc` 越界。

**验证**：`tests/MiniCLR.Tests/BytecodeTests.cs`（10 个用例）检查终止指令、分支目标、
槽位数、虚调用使用 `CallSlot` 等不变量。

---

## 阶段 5：栈式虚拟机

**目标**：加载字节码并解释执行。

**实现**：`src/MiniCLR.Vm/VirtualMachine.cs`、`VirtualMachine.Interpreter.cs`、`ImageBuilder.cs`。

- 求值栈 = `int[]` 槽位；`float` 占 2 槽。
- 调用栈 `Frame` 记录 `ReturnPc`、`SlotBase`、`LocalsBase`、`ArgumentSlots`。
- 内建方法（`Intrinsic`）不进入新帧，由宿主直接执行。
- 支持指令数上限、调用深度上限、执行轨迹输出。

**验证**：`tests/MiniCLR.Tests/VirtualMachineTests.cs`（27 个用例）。

---

## 阶段 6：运行时对象模型

**目标**：定义对象在堆中的真实布局。

**实现**：`src/MiniCLR.Runtime/ManagedHeap.cs`、`HeapLayout.cs`、`TypeLayout.cs`、`ManagedMemory.cs`。

- 对象头 3 槽：类型索引、同步/标记槽、辅助槽（数组长度或字符串索引）。
- 句柄 0 永久保留给 `null`。
- `TypeLayout` 记录引用槽位表，供 GC 精确扫描。

**验证**：`tests/MiniCLR.Tests/GarbageCollectorTests.cs` 中的对象布局与存活断言。

---

## 阶段 7：Mark-Sweep 垃圾回收

**目标**：自动回收不可达对象，且不破坏存活对象。

**实现**：`src/MiniCLR.Runtime/MarkSweepCollector.cs`。

- 标记：从求值栈、调用栈帧、静态字段、挂起异常出发，按类型布局精确扫描引用。
- 清除：未标记对象清零，写入死亡标记（`DeadTypeMarker`，因为类型索引 0 是合法值），
  删除对象表项，从堆顶收缩连续空洞。
- 自动触发：堆高水位超过阈值时回收，回收后阈值上调为存活大小的两倍以上。

**验证**：GC 单元测试 + `VmCollectsGarbageDuringExecution`（验证自动回收确实发生）。
后续补充了「多轮回收 + 长期存活数组」端到端回归与对象表映射单元回归，修复了
`ManagedHeap` 列表下标映射失效导致存活对象被误清除的缺陷（见 [known-issues.md](known-issues.md)）。

---

## 阶段 8：异常处理与标准库

**目标**：`try / catch / finally / throw` 与实用的内建类型。

**实现**：`CodeGenerator.EmitTry`、`VirtualMachine.ThrowException`、`BuiltInLibrary.cs`。

- 异常处理表 `ExceptionClause`（区间 + handler 偏移）。
- 抛出时自内向外查找 handler；无 handler 则清空调用栈并转成用户诊断。
- `exception` 类型带 `Message`；`string` 提供 12 个常用方法，由虚拟机内联执行。
- 未捕获异常的诊断定位：取指时记录源码行号，异常对象携带弹栈前的调用栈快照，
  避免清栈后只能报 line 1（见 [known-issues.md](known-issues.md)）。

**验证**：`TryCatchHandlesIndexOutOfRange`、`TryCatchHandlesDivideByZero`、
`UserThrownExceptionCarriesMessage`、`ExceptionMessageIsAString`、
`RuntimeErrorReportsThrowingStatementLine`、`UncaughtExceptionKeepsThrowSiteLineAndCallStack` 等用例。

---

## 阶段 9：调试器与工具链

**目标**：断点、单步、变量检查，以及可用的命令行。

**实现**：`src/MiniCLR.Debugger/DebugSession.cs`、`src/MiniCLR.Cli/Program.cs`。

- 虚拟机提供 `SetDebugHook`，返回 `DebugHookResult` 区分「断点暂停（重执行本指令）」
  与「单步暂停（直接执行本指令）」。暂停时回退 `Pc`，保证恢复后不丢指令。
- 调试器维护断点表、暂停历史、单步深度，并可读取当前帧变量与静态字段。
- CLI 子命令：`run` / `compile` / `dump` / `trace` / `debug`。

**验证**：`tests/MiniCLR.Tests/DebuggerTests.cs`（11 个用例）。

---

## 阶段 9 之后：语言与运行时扩展

- **GC 数组精确扫描**：数组 `RuntimeType` 记录 `ElementTypeIndex` / `ElementsAreReferences`，
  对象头记录数组类型索引，`NewArr` 操作数改为数组类型索引；引用数组逐元素扫描，值数组只扫描对象头。
- **`switch` 语句**：`case` 常量折叠、重复标签与贯穿检查、`string` 按内容比较（`$string_equals`）。
- **`params` 参数**：最后一个数组参数可接收变长实参，支持普通形式与逐个元素隐式转换。
- **类级泛型单态化**：`class Box<T>` 按类型实参在编译期实例化为独立类型（`Box<int>`），
  支持嵌套 / 自引用泛型、`T[]` 字段与数组元素，以及泛型实参缺失 / 个数错误的诊断。
- **字段宽度修复**：`LdFld` / `StFld` / `LdSfld` / `StSfld` 的操作数打包「槽位 | 宽度」，
  修复 `float` 字段（2 槽）与字段复合赋值的栈平衡问题。
- **性能基准**：新增 `tools/MiniCLR.Benchmarks` 与 [benchmarks.md](benchmarks.md)，
  记录 5 个场景的指令数、耗时、ns/指令、M 指令/秒与 GC 次数基线。

**验证**：`tests/MiniCLR.Tests/LanguageFeatureTests.cs`（17 个用例）与
`GarbageCollectorTests` 中的数组元素类型 / 引用扫描回归。

---

## 测试与度量

> 已知缺陷与修复记录见 [known-issues.md](known-issues.md)。测试全绿**不代表**没有缺陷；
> 原 GC 缺陷正是因为缺少「多轮回收 + 长期存活对象」的组合用例而漏网，现已补上。

```
Passed: 135, Failed: 0, Skipped: 0, Total: 135
```

测试分布：

| 测试文件 | 用例数 | 覆盖 |
| --- | --- | --- |
| `LexerTests` | 8 | 词法 |
| `ParserTests` | 10 | 语法与错误恢复 |
| `SemanticTests` | 14 | 类型检查、作用域、诊断码 |
| `BytecodeTests` | 10 | 指令流不变量 |
| `VirtualMachineTests` | 27 | 端到端语义（含错误行号与调用栈） |
| `GarbageCollectorTests` | 12 | GC（含多轮回收与数组精确扫描回归） |
| `DebuggerTests` | 11 | 调试 |
| `RegressionTests` | 18 | 已修复缺陷回归 |
| `SampleTests` | 8 | 示例程序 |
| `LanguageFeatureTests` | 17 | `switch` / `params` / 泛型 |
| **合计** | **135** | |

性能基线见 [benchmarks.md](benchmarks.md)（由 `tools/MiniCLR.Benchmarks` 生成）。

运行方式：

```powershell
pwsh ./run-tests.ps1              # 构建 + 全量测试
pwsh ./run-tests.ps1 -Filter Gc   # 只跑名字含 Gc 的用例
```

> 说明：本机沙箱禁止 `Process.EnableRaisingEvents`，VSTest 的 `testhost` 无法启动，
> 因此仓库自带 `tools/MiniCLR.TestRunner`（进程内 NUnit 运行器）。`run-tests.ps1`
> 会逐个构建工程——`dotnet build MiniCLR.sln` 在受限环境会在
> `ValidateSolutionConfiguration` 阶段静默失败（报 0 错误但退出码为 1）。
