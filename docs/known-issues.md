# 已知问题与待办

本文件如实记录当前实现中**已知存在的缺陷**与**尚未完成的工作**，避免把未修好的部分当成已完成。

最后更新：2026-12-15（数组元素类型记录、性能基准、`switch` / `params` / 泛型容器已完成）。

---

## 一、已知缺陷

### 1. GC 在高频分配 + 多轮回收下会错误回收存活数组

**严重级**：高（会导致运行时错误）
**状态**：✅ 已修复（2026-12-03）

**复现**（修复前，`--gc 256` 时稳定失败）：

```powershell
# 写成一行便于测试
miniclr run gc-bug.mc --gc 256
```

```csharp
int i = 0;
while (i < 500) { int[] t = new int[16]; i++; }
int[] keep = new int[4];
keep[2] = 77;
i = 0;
while (i < 500) { int[] t = new int[16]; i++; }
print(keep[2]);          // 期望 77，实际报「对非数组对象使用下标访问」
```

**现象**：`keep[2]` 读到失效句柄，报「对非数组对象使用下标访问」。阈值放宽后不复现；
触发条件是足够多次回收（n=500 / gc=256 时共 7 次）。

**根因**：不在根扫描。诊断输出确认 `keep` 的句柄出现在 `EnumerateRoots()` 的根集合中，
且 `MarkSweepCollector` 已正确标记它。真正的错误在 `ManagedHeap` 的对象表：
`_startToIndex` 保存的是对象在 `_objectStarts` 列表中的**下标**。`RemoveDeadObjects`
从列表中间删除对象后，后续元素下标前移，但字典里的旧下标没有更新。下一轮 GC 清除死对象时，
`ClearObject` 按旧下标取到了另一个对象的起始位置与大小，把已标记的存活数组清零——
标记位还在，对象内容与句柄已经被抹掉。

**修复**：`ManagedHeap` 改为「起始槽位 → 对象大小」的直接映射 `_startToSize`，不再保存会
随删除而失效的列表下标；`ClearObject` / `GetObjectSize` / `IsAlive` / `RemoveDeadObjects`
统一基于该映射。清除某个死对象现在只会触及它自己的槽位区间。

**验证**：修复前原程序报 MC3006；修复后 `--gc 256` 输出 `77`（7 次回收）。新增两个回归测试：
`ClearingDeadObjectsDoesNotCorruptUnrelatedLiveObjects`（单元级对象表映射）与
`LiveArraySurvivesRepeatedAutomaticCollections`（端到端两段循环 + 长期存活数组）。

---

## 二、已知限制（设计取舍，非缺陷）

| 项目 | 现状 |
| --- | --- |
| 执行方式 | 纯解释执行，无 JIT、无寄存器分配 |
| GC 算法 | 精确 Mark-Sweep，**不压缩**堆（只收缩堆顶），存在碎片；数组按数组类型的元素引用标记精确扫描 |
| 静态初始化 | 程序启动时一次性执行所有 `.cctor`，非惰性 |
| 诊断定位 | 运行时错误已能定位到触发语句的行号；字节码不保存列号，列统一显示为 1 |
| 不支持语法 | 三元 `?:`、顶层函数、方法重载、泛型方法 / 泛型接口 / 泛型约束、委托、`struct`、命名空间、字符串插值 |

上述限制都会在编译期给出明确诊断，不会静默产生错误结果。

---

## 三、测试现状

```
Passed: 135, Failed: 0, Skipped: 0, Total: 135
```

- 8 个工程 Release 构建通过（含基准工具 `tools/MiniCLR.Benchmarks`）
- 6 个示例程序全部正常退出并输出预期内容

`GarbageCollectorTests` 覆盖对象表映射单元回归、「多轮回收 + 长期存活数组 + 低阈值」
端到端回归，以及数组元素类型索引与引用标记（`ElementTypeIndex` / `ElementsAreReferences`）
和「只被数组引用的对象在回收后存活」的精确扫描回归；`VirtualMachineTests` 覆盖运行时错误的
语句级行号与跨方法调用栈快照；`LanguageFeatureTests` 覆盖 `switch` / `params` / 泛型容器。

---

## 四、后续工作建议（按优先级）

1. ~~修复 GC 缺陷并补回归测试~~（已完成）。
2. ~~补齐运行时错误的语句级行号~~（已完成：取指时记录源码行号，异常携带调用栈快照）。
3. ~~`ImageBuilder` 中数组类型记录元素类型索引，让 GC 走精确引用扫描而非保守扫描~~（已完成：
   数组 `RuntimeType` 记录 `ElementTypeIndex` / `ElementsAreReferences`，`NewArr` 操作数改为
   数组类型索引，对象头记录数组类型索引；元素数组 / 引用数组按元素引用标记精确扫描）。
4. ~~增加性能基准~~（已完成：`tools/MiniCLR.Benchmarks` 与 [benchmarks.md](benchmarks.md) 基线）。
5. ~~若继续扩展语言：`switch`、`params`、简单泛型容器~~（已完成，见 [language.md](language.md)）。
6. 后续可考虑：泛型方法 / 泛型接口与约束、压缩式 GC、字节码常量池与跳转表的进一步优化。
