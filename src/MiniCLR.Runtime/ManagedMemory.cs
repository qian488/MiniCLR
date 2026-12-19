namespace MiniCLR.Runtime;

/// <summary>内存托管堆与类型布局。</summary>
public sealed class ManagedMemory
{
    /// <summary>创建一个新的托管堆。</summary>
    public ManagedMemory(int initialSlots = 65536)
    {
        Heap = new ManagedHeap(initialSlots);
    }

    /// <summary>托管堆。</summary>
    public ManagedHeap Heap { get; }

    /// <summary>类型布局表。</summary>
    public TypeLayoutTable Layouts { get; } = new();

    /// <summary>取得字符串内容。</summary>
    public string GetString(ObjectRef reference) => Heap.GetString(reference);

    /// <summary>分配字符串。</summary>
    public ObjectRef NewString(string value) => Heap.AllocateString(value);

    /// <summary>分配普通对象（数据槽清零）。</summary>
    public ObjectRef NewObject(int typeIndex, int dataSlots) => Heap.Allocate(typeIndex, 0, dataSlots);

    /// <summary>
    /// 分配数组：数据槽 = 长度 × 元素槽数，Aux 槽保存长度。
    /// <paramref name="arrayTypeIndex"/> 为数组类型在类型表中的索引（未知时传 -1，
    /// GC 会保守扫描其数据槽）。
    /// </summary>
    public ObjectRef NewArray(int arrayTypeIndex, int length, int elementSlots) =>
        Heap.Allocate(arrayTypeIndex, HeapLayout.FlagArray, checked(length * elementSlots), aux: length);

    /// <summary>
    /// 分配异常对象。异常对象数据槽布局：[0] = 消息字符串引用。
    /// </summary>
    public ObjectRef NewException(string? message)
    {
        var reference = Heap.Allocate(-1, HeapLayout.FlagException, 1);
        var messageRef = NewString(message ?? string.Empty);
        Heap.SetSlot(reference, HeapLayout.HeaderSlots, messageRef.Index);
        return reference;
    }

    /// <summary>取得异常对象的消息。</summary>
    public string GetExceptionMessage(ObjectRef exception)
    {
        var messageHandle = Heap.GetSlot(exception, HeapLayout.HeaderSlots);
        return messageHandle == 0 ? string.Empty : Heap.GetString(new ObjectRef(messageHandle));
    }

    /// <summary>设置异常对象的消息。</summary>
    public void SetExceptionMessage(ObjectRef exception, string message)
    {
        var messageRef = NewString(message);
        Heap.SetSlot(exception, HeapLayout.HeaderSlots, messageRef.Index);
    }

    /// <summary>提交一次回收结果（更新计数）。</summary>
    public void CommitSweep() => Heap.OnCollected();
}
