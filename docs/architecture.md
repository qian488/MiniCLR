# MiniCLR 架构说明

本文描述 MiniCLR 的分层结构、数据流与关键设计取舍。语言语法见 [language.md](language.md)，
字节码指令集见 [bytecode.md](bytecode.md)，开发路线见 [roadmap.md](roadmap.md)。

## 1. 总体分层

```
源码 (.mc)
   │
   ▼
┌──────────────────────────── MiniCLR.Core ────────────────────────────┐
│  Lexing ──► Parsing ──► Semantics ──► CodeGeneration ──► ImageData   │
│  (Token)    (AST)       (BoundTree)     (Bytecode)        (映像数据)  │
└──────────────────────────────────┬───────────────────────────────────┘
                                   │ CompiledProgram
                                   ▼
┌─────────────────────────── MiniCLR.Vm ───────────────────────────────┐
│  ImageBuilder ──► ExecutableImage ──► VirtualMachine（解释执行）      │
│                                        ├─ 求值栈 / 调用栈            │
│                                        ├─ 内建方法（intrinsic）       │
│                                        └─ DebugHook（调试暂停）       │
└──────────────────────────────────┬───────────────────────────────────┘
                                   │ ManagedMemory / ManagedHeap
                                   ▼
┌───────────────────────── MiniCLR.Runtime ────────────────────────────┐
│  ManagedHeap（槽位堆）─ MarkSweepCollector（精确标记-清除）           │
└──────────────────────────────────────────────────────────────────────┘

┌──────────────────────────── MiniCLR.Debugger ────────────────────────┐
│  DebugSession：断点 / 单步 / 变量检查 / 调用栈（复用 VirtualMachine）  │
└──────────────────────────────────────────────────────────────────────┘

┌──────────────────────────── MiniCLR.Cli ─────────────────────────────┐
│  miniclr run|compile|dump|trace|debug                                 │
└──────────────────────────────────────────────────────────────────────┘
```

工程依赖方向严格单向：`Core` 不依赖任何其他工程，`Runtime` 独立，`Vm` 依赖 `Core` 与
`Runtime`，`Debugger` 与 `Cli` 依赖前三者。因此编译器可以脱离虚拟机单测（`Compiler.Compile`
返回 `CompiledProgram` 即可检查字节码）。

## 2. 编译流水线（MiniCLR.Core）

### 2.1 词法分析（`Lexing/Lexer.cs`）

手写状态机，一次扫描产出 `Token` 序列。每个 token 携带 `SourceSpan`（含 1 基行列号），
字符串字面量在词法阶段完成转义解码（结果存 `Text`），字符字面量存 `IntValue`。
词法错误（非法字符、未闭合字符串 / 注释）写入 `DiagnosticBag` 后继续扫描，以便一次报告多处问题。

### 2.2 语法分析（`Parsing/Parser.cs`）

递归下降 + Pratt 表达式解析。要点：

- **错误恢复**：遇到语法错误时报告诊断、跳到同步点（分号 / 右花括号），不中断整个文件。
- **构造函数识别**：`ClassName(...) { ... }` 在成员声明位置被解析为返回 `void` 的
  `MethodDeclaration`，语义阶段再按「名字 == 类型名」提升为构造函数；同时支持
  `: base(args)` 初始化器，解析后展开为函数体首语句 `base(...)` 调用。
- **数组类型**：`int[] a` 通过 `LooksLikeDeclaration` 的 `[` `]` 前瞻正确区分声明与表达式。

### 2.3 语义分析与绑定（`Semantics/`）

这一阶段把 AST 转成**已确定类型、已分配槽位**的 `BoundTree`，是编译器的核心。

| 组件 | 职责 |
| --- | --- |
| `CompilationBuilder` | 声明类型与成员、解析继承关系、分配字段槽位与虚方法槽位 |
| `ConstructorSynthesizer` | 合成 `$init`（字段初始化器）、`.super`（基类构造转发）、`.ctor`（默认构造）、`.cctor`（静态初始化器）、属性访问器 |
| `SemanticAnalyzer` | 类型检查、作用域与符号解析、隐式转换插入、常量折叠 |
| `Compilation` | 全局符号表与已绑定方法体（`BoundMethodBodies`） |

**槽位布局**（贯穿语义与运行时，是最容易出错的地方）：

```
槽位编号（方法内从 0 起连续分配）：
  0            this（实例方法）
  1..k         参数（每个参数占 SlotCount 个槽：int/bool/char/string 为 1，float 为 2）
  k+1..        局部变量（含编译器临时变量）
```

运行时帧把**参数区与局部区**放在求值栈上连续的槽位里，`Frame.SlotBase` 指向槽位 0 的
绝对地址，因此 `槽位 s → _stack[SlotBase + s]`。语义分析产出的 `LocalSlotCount`
**只统计局部变量与临时槽**（不含 this 与参数），`AbsoluteArgumentSlots` 统计 this 与参数。

**字段槽位**：派生类字段从基类 `InstanceSlotCount` 之后开始编号，保证基类字段在派生类
实例中的偏移不变（构造函数链、访问器、虚方法才能正确读写同一批槽位）。

**虚方法槽位**：

1. 所有接口方法获得**接口全局槽位**（跨接口连续编号，从 0 起）；
2. 所有类的虚方法表**预留**这段接口前缀，因此接口调用点可以直接用全局编号做 `CallSlot`，
   无需知道实现类；
3. `override` 沿用基类槽位；其余 `virtual` 从接口前缀与基类槽位之后继续编号。

### 2.4 字节码生成（`CodeGenerator.cs`）

`MethodEmitter` 把 `BoundTree` 逐节点翻译成 `Instruction(OpCode, Operand, SourceLine)`。
关键约定：

- **求值栈深度静态跟踪**：发射时维护 `_sp`，保证生成的代码在运行期不会溢出。
- **分支**：`Br/BrTrue/BrFalse` 的操作数是**相对位移**（相对下一条指令），回填时统一计算。
- **`NewObj`**：栈上是构造函数实参；把接收者插到实参之下，以该位置为栈基址进入构造函数帧；
  构造函数返回后把接收者留在栈上（`_framesProducingObject` 标记）。
- **`LdLen` 消费接收者**：`arr.Length` 与 `foreach` 都按「弹出数组、压入长度」生成。
- **字符串拼接**：`a + b` 折叠为 `$string_format(template, a', b')`，生成器直接发射
  `StringFormat` 指令（不再走方法调用）。
- **空方法体**：一律补终止指令，避免 `Pc` 越界。

## 3. 虚拟机（MiniCLR.Vm）

### 3.1 镜像构建（`ImageBuilder.cs`）

把 `CompiledProgram` 翻译为 `ExecutableImage`：方法表（顺序与编译器一致）、运行时类型
（实例槽数、引用槽位表、虚方法表、基类索引、静态区基址）、常量池、入口索引、静态初始化器表。

虚方法表**从基类复制**后再覆盖本类绑定的槽位，因此继承但未重写的方法仍能正确分派。

### 3.2 执行模型（`VirtualMachine*.cs`）

```csharp
while (调用栈非空)
{
    var instruction = frame.Method.Instructions[frame.Pc++];
    if (调试钩子请求暂停) { 回退 Pc; return; }   // 断点暂停时本指令尚未执行
    ExecuteInstruction(instruction, frame);
}
```

- **求值栈**：`int[]` 槽位数组，4 字节 / 槽；`float` 占 2 槽（低字在前）。
- **调用约定**：实例方法栈布局为 `[receiver, arg1..argN]`；`PushFrame` 在其上分配局部区并清零，
  `Frame.SlotBase` 指向接收者位置。
- **返回**：`ReturnFromFrame` 把返回值搬到调用方的栈基址，并恢复 `_sp`。
- **异常**：`ThrowException` 从当前帧向外查找 `ExceptionClause`，找到则跳到 handler 并把异常压栈；
  找不到则抛出 `UncaughtExceptionSignal` 并清空调用栈，由 `Run()` 转成用户可见诊断。
  为了在清栈后仍能定位错误，解释循环在取指时记录当前源码行号，异常对象携带弹栈前的
  调用栈快照（方法名 + 行号）。
- **内建方法**：`ExecutableMethod.Intrinsic` 非 `None` 时不进入新帧，由 `ExecuteIntrinsic`
  直接处理（字符串方法、`$format_*`、`exception.Message` 等）。
- **静态初始化**：`Run()` 启动时执行所有 `.cctor`（每个一次）。

### 3.3 调试钩子

`SetDebugHook` 接受 `Func<VirtualMachine, Frame, Instruction, DebugHookResult>`：

| 返回值 | 语义 |
| --- | --- |
| `Continue` | 继续执行 |
| `PauseBefore` | 停在**本指令执行前**，恢复时重新执行本指令（断点） |
| `PauseAfter` | 停在本指令执行前，但恢复时直接执行（单步已前进） |

钩子返回非 `Continue` 时，解释循环回退 `Pc`（`PauseBefore`）以确保恢复执行时不丢指令——
这是调试器正确性的关键：**暂停不能吞指令**。

## 4. 运行时与垃圾回收（MiniCLR.Runtime）

### 4.1 堆布局

对象在堆中的槽位布局：

```
[ TypeIndex | SyncFlags | Aux ] [ data0, data1, ... ]
   槽0          槽1        槽2      数据槽（HeaderSlots = 3）
```

- `TypeIndex`：普通对象为类型表索引；数组为**数组类型**索引（该数组的 `RuntimeType` 记录
  `ElementTypeIndex` 与 `ElementsAreReferences`，GC 据此决定是否逐元素扫描）；字符串为 -1。
- `SyncFlags`：低位置囊括 GC 标记位与种类标记（数组 / 字符串 / 异常）。
- `Aux`：数组长度，或字符串在字符串表中的索引。
- 句柄 `0` 永久保留给 `null`，堆从槽位 1 开始分配。
- 已回收对象在 `TypeIndex` 槽写入 `DeadTypeMarker`（`int.MinValue`），
  原因是**类型索引 0（object）是合法值**，不能用 0 表示「空洞」。
- 对象表用「起始槽位 → 对象大小」直接映射，不保存对象在列表中的下标。
  `RemoveDeadObjects` 会从列表中间删除项，按下标登记会在多轮回收后失效，
  导致清除阶段抹掉别的存活对象。

### 4.2 Mark-Sweep

1. **清除标记位**：`ClearAllMarks()`。
2. **标记**：从根集合（求值栈、调用栈各帧的所用槽、静态字段、挂起异常）出发，
   按 `TypeLayout.ReferenceSlots` **精确**扫描引用槽；数组按数组类型的
   `ArrayElementIsReference` 决定是否逐元素扫描（元素数组只记录对象头，不误当引用）；
   字符串无子引用；异常对象扫描数据槽 0（消息字符串）。
3. **清除**：未标记对象清零并写入死亡标记，删除对象表项，再从堆顶收缩连续空洞。

自动化：虚拟机会在堆高水位超过 `GcThresholdSlots` 时触发回收（`MaybeCollect`），
回收后把阈值调整为「存活大小的两倍以上」，避免频繁停顿。

## 5. 已知取舍与限制

| 项目 | 现状 | 原因 |
| --- | --- | --- |
| 寄存器分配 / JIT | 无，纯解释执行 | 教学项目以可读性与可调试性为先 |
| GC 压缩 | 不移动对象，只收缩堆顶 | 保留稳定句柄，简化调试与根集合维护 |
| 静态初始化时机 | 程序启动时全部执行 | 惰性触发需要「类型已初始化」位与调用点检查 |
| 三元运算符 | 明确报错 | 保持语法子集简单 |
| 顶层函数 | 不支持 | 顶层语句已是入口；函数需写在类中 |
| 成员默认可见性 | `public` | 便于示例与初学者；显式 `private` 才受限 |
| 值类型 | 无 struct | 语言子集只要求「简单对象」 |

上述取舍都在诊断信息或文档中显式说明，不会静默产生错误结果。
