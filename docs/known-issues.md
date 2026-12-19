# 已知问题与待办

## 运行时限制

| 项目 | 当前行为 |
| --- | --- |
| 执行方式 | 栈式解释执行，无 JIT 或寄存器分配 |
| GC 根 | 栈和静态存储采用保守扫描。与有效句柄数值相同的整数可能延长对象寿命 |
| 静态初始化 | 所有 `.cctor` 在入口方法前执行 |
| `switch` | 直接写在分支末尾的 `break` 可结束分支。嵌套在 `if` 中的 `break` 仍按循环规则解析 |
| 接口 | 通过接口类型调用方法。接口类型上的属性访问尚未实现 |
| 语言子集 | 暂无三元 `?:`、顶层函数、用户方法重载、泛型、委托、`struct`、命名空间或字符串插值。`Box<T>` 会给出诊断 `MC1004` |

## 已修复问题与回归用例

- GC 将存活对象压缩到连续槽位，更新句柄映射，并按需缩小底层槽位数组。见 `CompactsInteriorHolesAndRetainsHandlesAndObjectData` 和 `RepeatedInteriorGarbageDoesNotIncreaseTheHeapHighWaterMark`。
- 数组布局现在随映像加载。基本类型数组的数据无需追踪，引用数组会保活可达元素。字符串被回收后，宿主字符串引用随之释放。见 `PrimitiveArrayValuesDoNotKeepObjectsAlive`、`ReferenceArrayElementsSurviveManyCollections` 和 `ReclaimsStringTableEntriesAndPreservesLiveExceptionMessages`。
- `finally` 在正常退出、提前分支或异常展开时执行。挂起的异常和返回引用会在块执行期间保活。
- 运行时诊断保留抛出语句的位置。`foreach` 的临时槽从参数区和局部区之后分配，避免覆盖遍历用的参数数组。见 `RuntimeErrorInNestedCallReportsOriginLine`。
- `switch` 支持数值、字符串、多分支和 `default`。`params` 将尾部实参打包为数组。语言参考见 [语言手册](language.md)。

## 测试与性能观察

```powershell
pwsh ./run-tests.ps1
pwsh ./run-tests.ps1 -NoBuild -Filter GarbageCollectorTests
pwsh ./run-tests.ps1 -NoBuild -Filter BenchmarkInterpretedLoop -Diagnose
```

性能用例会输出执行指令数、估算吞吐、峰值栈槽数和回收次数。用例校验执行结果，耗时随机器负载变化。
