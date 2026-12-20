# 已知问题与待办

## 运行时限制

| 项目 | 当前行为 |
| --- | --- |
| 执行方式 | `int`、`bool`、`char` 和双槽 `float` 的纯静态方法可用 JIT。涉及引用、调用和异常处理的方法由解释器执行 |
| GC | 安全点暂停执行，编译映像的帧、求值栈、静态字段和对象按实际引用槽扫描。旧手工映像及无类型布局对象保守扫描 |
| 诊断位置 | 运行时诊断记录执行语句的源码行列，合成指令使用可用的来源信息 |
| 泛型 | 类、接口、结构体、委托和方法编译期单态化。对泛型虚方法和接口方法，运行时按实际接收者选择闭合特化 |
| 委托 | 命名委托支持静态、实例和虚方法组、捕获 lambda、多播组合与移除，以及泛型引用实参的协变和逆变 |
| 结构体 | 支持实例方法、属性、接口、装箱与拆箱。内联布局最多 255 槽，`ref`/`out` 参数可引用已有可写存储 |
| 异步 | `Task` 和 `Task<T>` 在 VM 内协作调度，`Task.Yield()` 主动让出。宿主 I/O awaiter 和取消尚未提供 |
| 查询 | `from`、`where`、`let`、`select` 与投影继续子句逐元素执行。排序、分组和连接缓存其所需的数据，源支持数组、字符串及 MiniCLR 查询序列 |

## 已修复问题与回归用例

- GC 将存活对象压缩到连续槽位，更新句柄映射，并按需缩小底层槽位数组。见 `CompactsInteriorHolesAndRetainsHandlesAndObjectData` 和 `RepeatedInteriorGarbageDoesNotIncreaseTheHeapHighWaterMark`。
- 数组布局现在随映像加载。基本类型数组的数据无需追踪，引用数组会保活可达元素。字符串被回收后，宿主字符串引用随之释放。见 `PrimitiveArrayValuesDoNotKeepObjectsAlive`、`ReferenceArrayElementsSurviveManyCollections` 和 `ReclaimsStringTableEntriesAndPreservesLiveExceptionMessages`。
- `finally` 在正常退出、提前分支或异常展开时执行。挂起的异常和返回引用会在块执行期间保活。
- 运行时诊断保留抛出语句的位置。`foreach` 的临时槽从参数区和局部区之后分配，避免覆盖遍历用的参数数组。见 `RuntimeErrorInNestedCallReportsOriginLine`。
- `switch` 支持常量标签和 `default`，`params` 支持已有数组与可变实参，枚举、结构体、泛型方法、命名委托和 lambda 均有回归覆盖。[语言手册](language.md)

## 测试与性能观察

```powershell
pwsh ./run-tests.ps1
pwsh ./run-tests.ps1 -NoBuild -Filter GarbageCollectorTests
pwsh ./run-tests.ps1 -NoBuild -Filter BenchmarkInterpretedLoop -Diagnose
```

性能用例会输出执行指令数、估算吞吐、峰值栈槽数和回收次数。用例校验执行结果，耗时随机器负载变化。
