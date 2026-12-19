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
│  ManagedHeap（槽位堆）─ MarkSweepCollector（标记压缩）                │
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

`MethodEmitter` 把 `BoundTree` 逐节点翻译成 `Instruction`，记录操作码、操作数和源码行列。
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

虚方法表从基类复制，再覆盖本类重写的方法和接口映射。同一实现可以对应多个接口槽。
每次编译独立创建用户类型。类型和常量通过字典查重，首次登记的顺序决定字节码中的索引。

### 3.2 执行模型（`VirtualMachine*.cs`）

```csharp
while (调用栈非空)
{
    var instruction = frame.Method.Instructions[frame.Pc++];
    if (调试钩子返回 PauseBefore) { 回退 Pc; return; }
    ExecuteInstruction(instruction, frame);
    if (调试钩子返回 PauseAfter) { return; }
}
```

- **求值栈**：`int[]` 槽位数组，4 字节 / 槽。`float` 占 2 槽（低字在前）。栈按需增长，受 `MaxStackSlots` 限制，并维护与槽位同步的引用标签。
- **调用约定**：实例方法栈布局为 `[receiver, arg1..argN]`；`PushFrame` 在其上分配局部区并清零，
  `Frame.SlotBase` 指向接收者位置。
- **返回**：`ReturnFromFrame` 把返回值搬到调用方的栈基址，并恢复 `_sp`。
- **异常**：`ThrowException` 从当前帧向外查找最内层的处理块。进入 `catch` 时把异常压栈，进入
  `finally` 时将异常、来源行和调用栈快照保存在续点中。未捕获诊断使用原抛出位置与调用栈。
- **提前退出**：`Leave` 按顺序进入退出路径上的 `finally`。返回值保存在当前帧的临时槽，`EndFinally`
  继续分支或异常展开。GC 会扫描挂起的异常引用。
- **内建方法**：`ExecutableMethod.Intrinsic` 非 `None` 时不进入新帧，由 `ExecuteIntrinsic`
  直接处理（字符串方法、`$format_*`、`exception.Message` 等）。
- **静态初始化**：首次读取或写入静态字段、调用静态方法或创建实例时，VM 确保相应类型已初始化。
  初始化帧正常返回后重放触发指令，循环初始化通过运行中状态处理，失败的类型会缓存异常与来源信息。
- **标量 JIT**：`PrimitiveMethodJit` 验证可达字节码在分支汇合处的栈深度，通过 `DynamicMethod` 为标量算术、条件分支和循环生成 CLR IL。
  生成代码按基本块记录实际指令数和栈峰值。CLR 负责机器码生成和寄存器分配。启用跟踪、调试钩子或指令预算时按指令解释执行。
- **值类型**：结构体以连续的多个槽保存字段，赋值和按值调用复制完整槽区间。布局递归计算嵌套字段槽和引用偏移。
- **委托**：单目标委托保存方法索引与接收者引用，创建时解析虚目标。组合委托在堆中记录子目标，VM 依序还原接收者与实参，并在挂起期间保活调用链。

### 3.3 调试钩子

`SetDebugHook` 接受 `Func<VirtualMachine, Frame, Instruction, DebugHookResult>`：

| 返回值 | 语义 |
| --- | --- |
| `Continue` | 继续执行 |
| `PauseBefore` | 停在本指令执行前，恢复时重新取指 |
| `PauseAfter` | 执行本指令后暂停 |

调试会话使用 `PauseBefore` 停在断点或单步的目标位置。恢复时，调试会话放行刚暂停的指令，再检查后续指令。

## 4. 运行时与垃圾回收（MiniCLR.Runtime）

### 4.1 堆布局

对象在堆中的槽位布局：

```
[ TypeIndex | SyncFlags | Aux ] [ data0, data1, ... ]
   槽0          槽1        槽2      数据槽（HeaderSlots = 3）
```

- `TypeIndex` 存放对象或数组自身的类型索引，字符串使用 `-1`。数组类型附带元素的类型索引、槽宽和引用标记。
- `SyncFlags`：低位置囊括 GC 标记位与种类标记（数组 / 字符串 / 异常）。
- `Aux`：数组长度，或字符串在字符串表中的索引。
- 句柄 `0` 永久保留给 `null`，堆从槽位 1 开始分配。`ObjectRef.Index` 是逻辑句柄，句柄表映射到对象表，
  后者记录对象的物理起点与大小。句柄在对象存活期间保持不变，回收后可重新分配。

### 4.2 Mark-Compact

1. **清除标记位**：`ClearAllMarks()`。
2. **标记**：编译器给每个帧和静态存储提供引用槽位图，求值栈维护同步的引用标签。
   挂起异常及类型初始化失败缓存也参与根扫描。普通对象与数组按布局扫描各自的引用偏移，未知布局保守扫描。
   结构体数组按元素槽宽逐元素访问内部引用。字符串无子引用，异常对象的数据槽 0 保存消息引用。
3. **压缩**：按物理地址递增搬移存活对象，使它们从槽位 1 起连续排列，并更新句柄映射。未标记对象的句柄
   和字符串索引可以再次分配。存活槽位降到容量的四分之一时，槽位数组会缩小，同时保留增长余量。

分配指令将结果放入栈或调用帧后检查堆高水位。GC 后的下一次触发阈值取配置值与当前堆高水位两倍中的较大者。

## 5. 已知取舍与限制

| 项目 | 现状 | 原因 |
| --- | --- | --- |
| JIT | 单槽标量静态方法，可含分支和循环 | 由宿主 CLR JIT 负责机器码与寄存器分配 |
| GC | 安全点暂停执行；旧手工映像可保守扫描 | 编译映像具有精确引用槽位图 |
| 成员默认可见性 | `public` | 便于示例与初学者；显式 `private` 才受限 |
| 值类型 | 连续槽位、字段布局与按值复制 | 当前结构体成员支持范围见语言手册 |
