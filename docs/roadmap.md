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
| 7 | 标记压缩垃圾回收 | ✅ 完成 |
| 8 | 异常处理与标准库 | ✅ 完成 |
| 9 | 调试器与工具链 | ✅ 完成 |

---

## 阶段 1：词法分析

**目标**：把源码切分为带位置信息的 token 序列。

**实现**：`src/MiniCLR.Core/Lexing/Lexer.cs`、`Token.cs`。

- 手写状态机；关键字与标识符共用一个扫描路径，再查关键字表。
- 支持行注释、块注释（含未闭合诊断）、字符串转义、字符字面量、浮点与整数。
- 每个 token 携带 `SourceSpan(Start, Length, Line, Column)`，行列从 1 开始。

**验证**：`tests/MiniCLR.Tests/LexerTests.cs`。

---

## 阶段 2：语法分析与 AST

**目标**：把 token 序列解析为抽象语法树。

**实现**：`src/MiniCLR.Core/Parsing/Parser.cs`、`Ast/Ast.cs`。

- 递归下降处理语句与声明；表达式用 Pratt 解析处理优先级。
- 错误恢复：语法错误后跳到同步点继续，让一次编译报告多个问题。
- 类构造函数可省略初始化器，也可写 `: base(...)` 或 `: this(...)`。

**验证**：`tests/MiniCLR.Tests/ParserTests.cs`。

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

**验证**：`tests/MiniCLR.Tests/SemanticTests.cs`。

---

## 阶段 4：中间表示与字节码生成

**目标**：把 BoundTree 翻译成栈式三地址字节码。

**实现**：`src/MiniCLR.Core/CodeGenerator.cs`、`Bytecode/OpCode.cs`、`Bytecode/MethodBody.cs`、`ImageData.cs`。

- `MethodEmitter` 逐节点发射指令，同时静态跟踪求值栈深度。
- 分支用相对位移，回填统一处理。
- `NewObj` 负责插入接收者并进入构造函数帧；构造函数返回时把对象留在栈上。
- 字符串拼接折叠为 `StringFormat` 指令。
- 空方法体补终止指令，避免 `Pc` 越界。

**验证**：`tests/MiniCLR.Tests/BytecodeTests.cs` 检查终止指令、分支目标、
槽位数、虚调用使用 `CallSlot` 等不变量。

---

## 阶段 5：栈式虚拟机

**目标**：加载字节码并解释执行。

**实现**：`src/MiniCLR.Vm/VirtualMachine.cs`、`VirtualMachine.Interpreter.cs`、`ImageBuilder.cs`。

- 求值栈 = `int[]` 槽位；`float` 占 2 槽。
- 调用栈 `Frame` 记录 `ReturnPc`、`SlotBase`、`LocalsBase`、`ArgumentSlots`。
- 内建方法（`Intrinsic`）不进入新帧，由宿主直接执行。
- 支持指令数上限、调用深度上限、执行轨迹输出。

**验证**：`tests/MiniCLR.Tests/VirtualMachineTests.cs`。

---

## 阶段 6：运行时对象模型

**目标**：定义对象在堆中的真实布局。

**实现**：`src/MiniCLR.Runtime/ManagedHeap.cs`、`HeapLayout.cs`、`TypeLayout.cs`、`ManagedMemory.cs`。

- 对象头 3 槽：类型索引、同步/标记槽、辅助槽（数组长度或字符串索引）。
- 句柄 0 永久保留给 `null`。
- `TypeLayout` 记录引用槽位表，供 GC 精确扫描。

**验证**：`tests/MiniCLR.Tests/GarbageCollectorTests.cs` 中的对象布局与存活断言。

---

## 阶段 7：标记压缩垃圾回收

**目标**：自动回收不可达对象，且不破坏存活对象。

**实现**：`src/MiniCLR.Runtime/MarkSweepCollector.cs`。

- 标记阶段使用帧布局、求值栈引用标签和静态引用表精确扫描根，按类型布局扫描对象与数组内部的引用。
- 压缩阶段将存活对象搬到连续槽位、更新句柄映射，释放死对象占用的堆空间和宿主字符串。
- 自动回收在分配结果已进入栈或调用帧后检查堆高水位。

**验证**：GC 单元测试 + `VmCollectsGarbageDuringExecution`（验证自动回收确实发生）。

---

## 阶段 8：异常处理与标准库

**目标**：`try / catch / finally / throw` 与实用的内建类型。

**实现**：`CodeGenerator.EmitTry`、`VirtualMachine.ThrowException`、`BuiltInLibrary.cs`。

- 异常处理表 `ExceptionClause` 记录保护区间和 `catch` 或 `finally` 的处理区间。
- `Leave` 处理正常或提前退出，抛出异常时按调用栈向外展开。两条路径均由 `EndFinally` 恢复挂起操作。
- `exception` 类型带 `Message`；`string` 提供 12 个常用方法，由虚拟机内联执行。

**验证**：`TryCatchHandlesIndexOutOfRange`、`TryCatchHandlesDivideByZero`、
`UserThrownExceptionCarriesMessage`、`ExceptionMessageIsAString` 等用例。

---

## 阶段 9：调试器与工具链

**目标**：断点、单步、变量检查，以及可用的命令行。

**实现**：`src/MiniCLR.Debugger/DebugSession.cs`、`src/MiniCLR.Cli/Program.cs`。

- 调试会话在指令执行前暂停。恢复时先执行暂停位置的指令，再判断下一次停止的位置。
- 调试器维护断点表、暂停历史、单步深度，并可读取当前帧变量与静态字段。
- CLI 子命令：`run` / `compile` / `dump` / `trace` / `debug`。

**验证**：`tests/MiniCLR.Tests/DebuggerTests.cs`。

---

## 测试与度量

已知限制和回归用例见 [known-issues.md](known-issues.md)。

基础开发阶段之后，编译器增加了 `switch`、`params`、三元表达式、字符串插值、重载、泛型、委托、枚举、
结构体、命名空间与顶层函数。后续还加入泛型虚分派、托管位置参数、结构体装箱、异步任务与惰性查询游标。
运行时支持精确根扫描、堆压缩、惰性类型初始化和整数与浮点标量 JIT。
各项特性均有端到端测试，具体支持范围见语言手册。

```powershell
pwsh ./run-tests.ps1
pwsh ./run-tests.ps1 -Filter GarbageCollectorTests
pwsh ./run-tests.ps1 -NoBuild -Filter BenchmarkInterpretedLoop -Diagnose
```

脚本优先构建解决方案，遇到构建失败时逐个构建工程，然后通过进程内 NUnit 运行器执行测试。
基准工具与历史测量记录见 [benchmarks.md](benchmarks.md)。
