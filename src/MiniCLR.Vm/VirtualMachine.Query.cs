using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Semantics;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

internal enum QueryKeyKind { Int, Float, Reference }

internal readonly record struct QueryKeySlot(int Offset, QueryKeyKind Kind);

public sealed partial class VirtualMachine
{
    private const int CursorMethodSlot = HeapLayout.HeaderSlots;
    private const int CursorPcSlot = CursorMethodSlot + 1;
    private const int CursorCurrentStart = HeapLayout.HeaderSlots + ImageBuilder.QueryCursorHeaderSlots;
    private const int CursorRunning = -2;
    private const int CursorComplete = -1;

    private void ExecuteQueryKeyIntrinsic(ExecutableMethod method, QueryKeySlot[] slots)
    {
        var start = _sp - method.TotalArgumentSlots;
        if (method.Intrinsic == IntrinsicKind.QueryKeyHash)
        {
            var hash = new HashCode();
            foreach (var slot in slots)
            {
                var index = start + slot.Offset;
                var part = slot.Kind switch
                {
                    QueryKeyKind.Float => ReadQueryKeyDouble(index).GetHashCode(),
                    QueryKeyKind.Reference => HashQueryReference(new ObjectRef(_stack[index])),
                    _ => _stack[index],
                };
                hash.Add(part);
            }
            _sp = start;
            PushSlot(hash.ToHashCode());
            return;
        }

        var right = start + method.ParameterSlotCounts[0];
        var equal = true;
        foreach (var slot in slots)
        {
            var a = start + slot.Offset;
            var b = right + slot.Offset;
            equal = slot.Kind switch
            {
                QueryKeyKind.Float => ReadQueryKeyDouble(a).Equals(ReadQueryKeyDouble(b)),
                QueryKeyKind.Reference => ReferencesEqual(new ObjectRef(_stack[a]), new ObjectRef(_stack[b])),
                _ => _stack[a] == _stack[b],
            };
            if (!equal) break;
        }
        _sp = start;
        PushBool(equal);
    }

    private double ReadQueryKeyDouble(int index) =>
        BitConverter.Int64BitsToDouble((uint)_stack[index] | ((long)_stack[index + 1] << 32));

    private int HashQueryReference(ObjectRef reference)
    {
        if (reference.IsNull) return 0;
        var heap = _memory.Heap;
        if (heap.HasFlag(reference, HeapLayout.FlagString))
            return _memory.GetString(reference).GetHashCode(StringComparison.Ordinal);
        if (!heap.HasFlag(reference, HeapLayout.FlagDelegate)) return reference.Index;

        var hash = new HashCode();
        hash.Add(heap.GetTypeIndex(reference));
        foreach (var target in EnumerateDelegateTargets(reference))
        {
            hash.Add(heap.GetSlot(target, HeapLayout.HeaderSlots));
            hash.Add(heap.GetSlot(target, HeapLayout.HeaderSlots + 1));
        }
        return hash.ToHashCode();
    }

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

        ResumeQueryCursor(caller, cursor, method, pc);
    }

    private void DisposeQueryCursor(Frame caller, int slot)
    {
        var cursor = new ObjectRef(_stack[caller.SlotBase + slot]);
        if (cursor.IsNull) return;
        var heap = _memory.Heap;
        var pc = heap.GetSlot(cursor, CursorPcSlot);
        if (pc == CursorComplete) return;
        if (pc == CursorRunning)
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "查询游标已在执行。");

        var method = _image.Methods[heap.GetSlot(cursor, CursorMethodSlot)];
        // A cursor may only suspend at a yield. Its saved PC points just past that instruction.
        if (pc == 0 || !method.ExceptionClauses.Any(clause => clause.Kind == ExceptionClauseKind.Finally &&
            pc - 1 >= clause.Start && pc - 1 < clause.End))
        {
            CompleteQueryCursor(cursor);
            return;
        }

        var frame = ResumeQueryCursor(caller, cursor, method, pc);
        frame.IsDisposingQuery = true;
        LeaveProtectedRegion(frame, method.Instructions.Length);
    }

    private Frame ResumeQueryCursor(Frame caller, ObjectRef cursor, ExecutableMethod method, int pc)
    {
        var heap = _memory.Heap;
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
        return frame;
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
