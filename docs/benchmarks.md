# 性能基准

`tools/MiniCLR.Benchmarks` 是 MiniCLR 的性能基准工具：把内置的 MiniCLR 源码场景
交给 `MiniCLR.Core.Compiler` 编译，经 `MiniCLR.Vm.ImageBuilder` 构建可执行映像后，
在 `MiniCLR.Vm.VirtualMachine` 中重复执行，统计**执行指令数**、**耗时**、
**ns/指令**、**M 指令/秒**、JIT 方法与基本块次数，以及总回收和后台标记回收次数。

工具不依赖外部 NuGet 包，使用独立的 `net8.0` 控制台工程，并已加入
`run-tests.ps1` 的构建列表与 `MiniCLR.sln`。

---

## 1. 运行方式

```powershell
# 1) 构建（Release）
dotnet build tools/MiniCLR.Benchmarks -c Release --nologo -v q

# 2) 运行（默认：每个场景 warmup 1 次 + 正式计时 3 次）
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll

# 快速跑一遍（warmup 0 次 + 正式计时 1 次）
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --quick

# 使用解释器运行相同场景
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --no-jit

# 自定义正式计时次数与预热次数
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --runs 7 --warmup 2

# 查看帮助与场景列表
dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --help
```

> 也可以运行仓库根目录的 `run-tests.ps1`。脚本优先构建解决方案，失败时逐个构建工程，其中包含基准项目。

命令行参数：

| 参数 | 说明 |
| --- | --- |
| `--runs N` | 每个场景正式计时 N 次（默认 `3`） |
| `--warmup N` | 每个场景预热 N 次，不计入结果（默认 `1`） |
| `--quick` | 快速模式，等价于 `--warmup 0 --runs 1` |
| `--no-jit` | 禁用 MiniCLR JIT |
| `--no-concurrent-gc` | 使用同步标记和压缩 |
| `--help` / `-h` | 输出帮助与全部场景说明 |

---

## 2. 测量口径

- **编译与映像构建不计时**：每个场景只编译一次、构建一次 `ExecutableImage`，之后反复创建新
  `VirtualMachine` 执行；计时只包裹 `vm.Run()`。
- **每次运行使用全新的虚拟机**：静态字段、托管堆与求值栈都从干净状态开始，避免上一次运行的
  状态污染结果。
- **预热**：默认先执行 1 次不计入统计的 warmup（同时完成宿主 JIT 预热）。
- **输出校验**：每次运行都校验标准输出等于场景的期望值，防止测到错误实现；输出使用
  `StringWriter`，耗时计入但影响可忽略。
- **指令数**：取自 `ExecutionResult.InstructionsExecuted`（与 `VirtualMachine.InstructionCount`
  一致），同时校验同一场景各次运行的指令数必须完全相同，否则报错。
- **耗时**：用 `Stopwatch` 测量 `vm.Run()` 的墙上时间。表中同时给出平均耗时与中位耗时；
  `ns/指令` 与 `M 指令/秒` 按**中位耗时**计算：
  - `ns/指令 = 中位耗时(ms) × 1,000,000 / 指令数`
  - `M 指令/秒 = 指令数 / 中位耗时(ms) / 1,000`
- **GC 次数**：取各次运行的中位数，来自 `ExecutionResult.CollectionCount`。
- **执行上限**：`MaxCallDepth = 512`。开启 JIT 时运行内置的有限循环，`--no-jit` 额外启用 10 亿条指令的执行预算。
- **默认 GC 阈值**：`GcThresholdSlots = 65536` 槽，后台标记在 262144 槽起启用。压力场景单独设置阈值。

---

## 3. 内置场景

| 场景 | 覆盖点 | 说明 | 期望输出 |
| --- | --- | --- | --- |
| `int-loop` | 整数算术、循环、局部变量 | 100 万次循环累加 `sum += i % 1000` | `499500000` |
| `scalar-method` | 标量 JIT、分支、循环、位运算 | 在静态方法中执行 100 万次条件累加，可用 `--no-jit` 对照 | `5500000` |
| `float-method` | 浮点 JIT、双槽参数及返回值 | 在静态方法中执行 100 万次浮点累加 | `750000` |
| `fib-recursion` | 静态方法调用、递归、调用栈 | 朴素递归 `Fib(24)`，约 15 万次方法调用 | `46368` |
| `array-walk` | 数组分配、下标读写、`foreach` | 分配 `int[50000]` 写入后遍历求和 | `2398830` |
| `object-alloc` | 类实例分配、构造函数、实例方法 | 分配 5000 个含 2 字段的对象并调用 `Sum()` | `370000` |
| `gc-stress` | 低阈值 GC、自动回收、存活对象保持 | `GcThresholdSlots=256`，循环分配 5000 个 `int[16]`，同时保留长期存活的 `keep` 数组并验证其内容 | `77247500` |
| `gc-concurrent` | 后台标记、写屏障、引用保活 | 从 8192 槽触发，持续替换引用数组中的元素并分配临时数组 | `36000,39999` |

场景源码与期望输出定义在 `tools/MiniCLR.Benchmarks/ScenarioCatalog.cs`；
新增场景时在该文件中追加一个 `Scenario` 即可，注意同时给出 `ExpectedOutput`。

---

## 4. 历史基线数据（标记压缩 GC 之前）

- **机器环境**：当前开发机（Windows 10.0.26100 x64，.NET 8.0.19，8 个逻辑处理器）
- **构建配置**：Release（`dotnet build tools/MiniCLR.Benchmarks -c Release`）
- **运行参数**：默认 `warmup=1, runs=3`
- **记录时间**：2026-12-15 20:24

以下数据保留当时的测量结果。标记压缩 GC 回收了堆中间的空洞，当前回收次数与旧版高水位策略的历史数据会有所差异。

| 场景 | 指令数 | 平均耗时 ms | 中位耗时 ms | ns/指令 | M 指令/秒 | GC 次数 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `int-loop` | 19,000,011 | 341.89 | 335.76 | 17.7 | 56.59 | 0 |
| `fib-recursion` | 1,500,490 | 45.43 | 43.04 | 28.7 | 34.86 | 0 |
| `array-walk` | 2,000,023 | 42.80 | 42.73 | 21.4 | 46.81 | 0 |
| `object-alloc` | 230,011 | 7.83 | 6.74 | 29.3 | 34.14 | 0 |
| `gc-stress` | 155,027 | 7.11 | 6.99 | 45.1 | 22.17 | 9 |

> **关于波动**：这台开发机同时可能运行其他构建 / 测试任务，CPU 频率与后台负载都会影响
> 耗时。同一份代码在多次默认运行中的观测范围大致为：`int-loop` 336–453 ms、
> `fib-recursion` 43–49 ms、`array-walk` 43–45 ms、`object-alloc` 6.7–11.2 ms、
> `gc-stress` 5.6–7.0 ms。**指令数是确定性的**，适合做精确对比；耗时请结合多次运行判断，
> 只有明显超出上述范围的变化才值得关注。

---

## 5. 如何对比改动

1. 在改动前用同一条命令保存基线输出（建议多跑几次取稳定值，并保证没有其他重负载任务）：

   ```powershell
   dotnet build tools/MiniCLR.Benchmarks -c Release --nologo -v q
   dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --runs 5 > bench-before.txt
   ```

2. 修改代码后重新构建并运行完全相同的命令：

   ```powershell
   dotnet build tools/MiniCLR.Benchmarks -c Release --nologo -v q
   dotnet tools/MiniCLR.Benchmarks/bin/Release/net8.0/MiniCLR.Benchmarks.dll --runs 5 > bench-after.txt
   ```

3. 对比两份输出：
   - 先看**指令数**：字节码生成 / 优化改动若改变指令数，这是确定性指标；
   - 再看**中位耗时、ns/指令、M 指令/秒**：反映解释循环、求值栈、对象分配与 GC 的运行效率；
   - 最后看 **GC 次数**：验证 GC 阈值、触发策略或对象布局改动是否带来额外回收。

注意：不同机器、不同 .NET 运行时版本、Debug/Release 配置之间的数字不可直接对比，
请在同一环境、同一配置下比较。

---

## 6. 局限

- 只测 `VirtualMachine.Run()`，不含编译、映像构建与进程启动时间；
- 纯解释执行，不含 JIT / 寄存器分配等真实 CLR 特性；
- 场景数量有限，侧重解释器核心热路径与 GC，不代表所有语言特性；
- `gc-stress` 对 GC 策略和宿主暂停较敏感，单次样本波动相对更大。
