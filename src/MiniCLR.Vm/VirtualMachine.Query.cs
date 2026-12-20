using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

public sealed partial class VirtualMachine
{
    private const int CursorMethodSlot = HeapLayout.HeaderSlots;
    private const int CursorPcSlot = CursorMethodSlot + 1;
    private const int CursorCurrentStart = HeapLayout.HeaderSlots + ImageBuilder.QueryCursorHeaderSlots;
    private const int CursorRunning = -2;
    private const int CursorComplete = -1;

    private void CreateQueryCursor()
    {
        var producer = PopRef();
        var method = GetDelegateTarget(producer);
        if (method.QueryCursorTypeIndex < 0 || method.TotalArgumentSlots != 1)
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "查询生产者无效。");

        var heap = _memory.Heap;
        var type = TypeAt(method.QueryCursorTypeIndex);
        var cursor = heap.Allocate(method.QueryCursorTypeIndex, 0, type.InstanceSlotCount);
        heap.SetSlot(cursor, CursorMethodSlot, heap.GetSlot(producer, HeapLayout.HeaderSlots));
        heap.SetSlot(cursor, CursorCurrentStart + method.QueryElementSlotCount, heap.GetSlot(producer, HeapLayout.HeaderSlots + 1));
        PushRef(cursor);
        MaybeCollect();
    }

    private void MoveQueryCursor(Frame caller, int slot)
    {
        var cursor = new ObjectRef(_stack[caller.SlotBase + slot]);
        CheckNonNull(cursor);
        var heap = _memory.Heap;
        var method = _image.Methods[heap.GetSlot(cursor, CursorMethodSlot)];
        var pc = heap.GetSlot(cursor, CursorPcSlot);
        if (pc == CursorComplete)
        {
            PushBool(false);
            return;
        }
        if (pc == CursorRunning)
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "查询游标已在执行。");

        var start = _sp;
        var savedFrameStart = CursorCurrentStart + method.QueryElementSlotCount;
        PushRef(new ObjectRef(heap.GetSlot(cursor, savedFrameStart)));
        PushFrame(method, argumentSlots: 1, returnPc: caller.Pc, stackBase: start, isEntry: false);
        var frame = Top;
        frame.Pc = pc;
        frame.QueryCursor = cursor;
        for (var index = 1; index < 1 + method.LocalSlotCount; index++)
            _stack[start + index] = heap.GetSlot(cursor, savedFrameStart + index);
        foreach (var reference in method.ReferenceSlots)
            _stackReferences[start + reference] = true;
        heap.SetSlot(cursor, CursorPcSlot, CursorRunning);
    }

    private void ReadQueryCursor(Frame frame, int slot)
    {
        var cursor = new ObjectRef(_stack[frame.SlotBase + slot]);
        CheckNonNull(cursor);
        var heap = _memory.Heap;
        var method = _image.Methods[heap.GetSlot(cursor, CursorMethodSlot)];
        for (var index = 0; index < method.QueryElementSlotCount; index++)
            PushSlot(heap.GetSlot(cursor, CursorCurrentStart + index), method.QueryElementReferences.Contains(index));
    }

    private void YieldQueryValue(Frame frame, int width)
    {
        var cursor = frame.QueryCursor;
        if (cursor.IsNull || width != frame.Method.QueryElementSlotCount)
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "查询产出值与游标不匹配。");

        var heap = _memory.Heap;
        for (var i = 0; i < width; i++)
            heap.SetSlot(cursor, CursorCurrentStart + i, _stack[_sp - width + i]);
        var savedFrameStart = CursorCurrentStart + width;
        for (var i = 1; i < 1 + frame.Method.LocalSlotCount; i++)
            heap.SetSlot(cursor, savedFrameStart + i, _stack[frame.LocalsBase + i - 1]);
        heap.SetSlot(cursor, CursorPcSlot, frame.Pc);
        _callStack.Pop();
        _sp = frame.StackBase;
        PushBool(true);
    }

    private void CompleteQueryCursor(ObjectRef cursor)
    {
        var heap = _memory.Heap;
        heap.SetSlot(cursor, CursorPcSlot, CursorComplete);
        foreach (var slot in TypeAt(heap.GetTypeIndex(cursor)).ReferenceSlots)
            heap.SetSlot(cursor, HeapLayout.HeaderSlots + slot, 0);
    }
}
