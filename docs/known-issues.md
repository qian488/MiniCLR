# 已知问题与待办

## 运行时限制

| 项目 | 当前行为 |
| --- | --- |
| 执行方式 | JIT 编译标量方法和包含对象、数组、调用与异常路径的基本块。类型初始化、调用帧、挂起与异常展开由 VM 处理，调试和指令预算使用解释器 |
| GC | 大堆自动回收在后台标记不可变快照，写屏障记录变化。GC 在安全点复查根、修订引用图并压缩，后台标记需要额外快照内存。旧手工映像及无类型布局对象保守扫描 |
| 诊断位置 | 运行时诊断记录执行语句的源码行列，合成指令使用可用的来源信息 |
| 泛型 | 类、接口、结构体、委托和方法编译期单态化。对泛型虚方法和接口方法，运行时按实际接收者选择闭合特化 |
| 委托 | 命名委托支持静态、实例和虚方法组、捕获 lambda、多播组合与移除，以及泛型引用实参的协变和逆变 |
| 结构体 | 支持实例方法、属性、接口、装箱与拆箱，内联布局最多 255 槽。托管位置覆盖 `ref`/`out` 参数、`ref` 局部、重绑定和 `ref` 返回，编译器检查生命周期 |
| 异步 | `Task` 和 `Task<T>` 支持让出、延时、宿主输入和协作取消。CLI 取消立即结束脚本等待，底层标准输入读取可继续由下一次请求接收 |
| 查询 | 投影、筛选和投影继续子句逐元素执行。连接和分组使用保序哈希查找，排序稳定。查询与 `foreach` 支持数组、字符串、查询序列及用户定义的枚举器模式 |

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
