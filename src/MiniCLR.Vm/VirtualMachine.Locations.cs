using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

public sealed partial class VirtualMachine
{
    private const int StackLocation = -2;
    private const int StaticLocation = -1;

    /// <summary>读取托管位置引用的值的第一个槽，供调试器使用。</summary>
    public int ReadLocationSlot(int address)
    {
        var offset = _stack[address + 1];
        return _stack[address] switch
        {
            0 => 0,
            StackLocation => _stack[offset],
            StaticLocation => _statics.Get(offset),
            var owner => _memory.Heap.GetSlot(new ObjectRef(owner), offset),
        };
    }

    private void ValidateReturnedLocation(Frame frame)
    {
        var owner = _stack[_sp - 2];
        var offset = _stack[_sp - 1];
        if (owner == 0 || owner == StackLocation && (uint)offset >= (uint)frame.StackBase)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "不能返回当前帧中的托管位置。");
        }
    }

    private void PushLocation(int owner, int offset)
    {
        PushSlot(owner, isReference: owner > 0);
        PushSlot(offset);
    }

    private void LoadIndirect(int width)
    {
        var offset = PopSlot();
        var owner = PopSlot();
        if (owner == StackLocation)
        {
            EnsureStack(width);
            Array.Copy(_stack, offset, _stack, _sp, width);
            Array.Copy(_stackReferences, offset, _stackReferences, _sp, width);
            _sp += width;
            UpdatePeakStackDepth();
        }
        else if (owner == StaticLocation)
        {
            for (var slot = offset; slot < offset + width; slot++)
            {
                PushSlot(_statics.Get(slot), _staticSlotReferences[slot]);
            }
        }
        else
        {
            var reference = new ObjectRef(owner);
            var heap = _memory.Heap;
            var typeIndex = heap.GetTypeIndex(reference);
            var type = (uint)typeIndex < (uint)_image.Types.Count ? TypeAt(typeIndex) : null;
            for (var slot = offset; slot < offset + width; slot++)
            {
                var relative = slot - HeapLayout.HeaderSlots;
                var isReference = type is null || (type.IsArray
                    ? type.ElementsAreReferences && relative % type.ElementSlotCount == 0 ||
                        type.ElementReferenceSlots.Contains(relative % type.ElementSlotCount)
                    : type.ReferenceSlots.Contains(relative));
                PushSlot(heap.GetSlot(reference, slot), isReference);
            }
        }
    }

    private void StoreIndirect(int width)
    {
        var value = _sp - width;
        var offset = _stack[value - 1];
        var owner = _stack[value - 2];
        if (owner == StackLocation)
        {
            Array.Copy(_stack, value, _stack, offset, width);
            Array.Copy(_stackReferences, value, _stackReferences, offset, width);
        }
        else if (owner == StaticLocation)
        {
            for (var i = 0; i < width; i++)
            {
                _statics.Set(offset + i, _stack[value + i]);
            }
        }
        else
        {
            var reference = new ObjectRef(owner);
            for (var i = 0; i < width; i++)
            {
                _memory.Heap.SetSlot(reference, offset + i, _stack[value + i]);
            }
        }

        _sp = value - 2;
    }

    private void InsertBoxedReceiver(int start, ObjectRef receiver, int argumentSlots)
    {
        EnsureStack(1);
        Array.Copy(_stack, start + 1, _stack, start + 2, argumentSlots);
        Array.Copy(_stackReferences, start + 1, _stackReferences, start + 2, argumentSlots);
        _stack[start] = receiver.Index;
        _stackReferences[start] = true;
        _stack[start + 1] = HeapLayout.HeaderSlots;
        _stackReferences[start + 1] = false;
        _sp++;
        UpdatePeakStackDepth();
    }
}
