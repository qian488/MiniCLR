# 已知问题与待办

## 运行时限制

| 项目 | 当前行为 |
| --- | --- |
| 执行方式 | 标量静态方法的算术、分支和循环支持 JIT。涉及引用、宽值、调用和异常处理的方法由解释器执行 |
| GC | 安全点暂停执行，编译映像的帧、求值栈、静态字段和对象按实际引用槽扫描。旧手工映像及无类型布局对象保守扫描 |
| 诊断位置 | 运行时诊断记录执行语句的源码行列，合成指令使用可用的来源信息 |
| 泛型 | 类、接口、结构体、委托和普通方法编译期单态化，支持 `class`、`struct`、基类或接口、`new()` 约束。泛型虚方法尚未实现 |
| 委托 | 命名委托支持静态、实例和虚方法组、捕获 lambda、多播组合与移除，以及泛型引用实参的协变和逆变 |
| 结构体 | 支持嵌套布局、按值复制、数组、字段初始化器、显式构造函数和静态成员，最多 255 槽。普通实例方法和属性、接口、装箱及 `ref`/`out` 尚未实现 |
| 语言范围 | 支持嵌套命名空间与文件级 `using`，顶层函数是独立静态函数。异步、LINQ 查询语法等完整 C# 扩展仍不在当前实现中 |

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
