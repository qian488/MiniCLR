using System.Globalization;
using System.Text;
using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

/// <summary>MiniCLR 栈式虚拟机的指令分派与执行（<see cref="VirtualMachine"/> 的解释循环部分）。</summary>
public sealed partial class VirtualMachine
{
    // ================================================================== 解释循环 ==================================================================

    private void InterpreterLoop()
    {
        var trace = _options.Trace;
        var maxInstructions = _options.MaxInstructions;
        while (_callStack.Count > 0 || TryPushStartupFrame())
        {
            var frame = Top;
            var instructions = frame.Method.Instructions;
            var pc = frame.Pc;
            if ((uint)pc >= (uint)instructions.Length)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "指令指针越界（" + frame.Method.Name + "）。");
            }

            var instruction = instructions[pc];
            frame.Pc = pc + 1;
            _instructionCount++;

            // 取指时记录源码位置：异常传播会弹出调用栈，构造诊断时无法再取当前帧。
            if (instruction.SourceLine > 0)
            {
                _lastInstructionSourceLine = instruction.SourceLine;
            }

            if (trace)
            {
                _options.Output.WriteLine("[trace] #" + _instructionCount + " " + frame.Method.Name + " pc=" + pc + " " + instruction.OpCode + " " + instruction.Operand + " sp=" + _sp);
            }

            var debugAction = _debugHook?.Invoke(this, frame, instruction) ?? DebugHookResult.Continue;
            if (debugAction == DebugHookResult.PauseBefore)
            {
                frame.Pc = pc;
                _instructionCount--;
                return;
            }

            if (maxInstructions > 0 && _instructionCount > maxInstructions)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "已执行指令数超过上限 " + maxInstructions + "。");
            }

            try
            {
                ExecuteInstruction(instruction, frame);
            }
            catch (VmRuntimeException ex) when (ex.Kind != RuntimeExceptionKind.StackOverflow || _callStack.Count > 0)
            {
                ThrowException(CreateException(ex.Kind, ex.Message), _lastInstructionSourceLine);
                MaybeCollect();
            }

            if (debugAction == DebugHookResult.PauseAfter)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 执行一条指令。
    /// Conv 与 Cast 的目标类型编码在操作数里：低 8 位为 <see cref="ConversionOp"/>，其余位为目标类型索引。
    /// </summary>
    private void ExecuteInstruction(Instruction instruction, Frame frame)
    {
        switch (instruction.OpCode)
        {
            // ---------------------------------------------------------------- 常量 ----------------------------------------------------------------
            case OpCode.Nop:
                return;

            case OpCode.LdcI4:
                PushSlot(instruction.Operand);
                return;

            case OpCode.LdcR8:
                PushDouble(_image.Doubles[instruction.Operand]);
                return;

            case OpCode.LdcBool:
                PushBool(instruction.Operand != 0);
                return;

            case OpCode.LdcChar:
                PushSlot(instruction.Operand);
                return;

            case OpCode.LdcString:
                PushRef(_memory.NewString(_image.Strings[instruction.Operand]));
                MaybeCollect();
                return;

            case OpCode.LdcNull:
                PushRef(ObjectRef.Null);
                return;

            // ---------------------------------------------------------------- 变量 ----------------------------------------------------------------
            case OpCode.LdLoc:
                {
                    // 操作数低 16 位为槽位号，16~23 位为宽度（float 为 2）。
                    var address = frame.SlotBase + (instruction.Operand & 0xFFFF);
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    if (width == 1)
                    {
                        PushSlot(_stack[address]);
                        return;
                    }

                    EnsureStack(width);
                    Array.Copy(_stack, address, _stack, _sp, width);
                    _sp += width;
                    UpdatePeakStackDepth();
                    return;
                }

            case OpCode.StLoc:
                {
                    var address = frame.SlotBase + (instruction.Operand & 0xFFFF);
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    if (width == 1)
                    {
                        _stack[address] = PopSlot();
                        return;
                    }

                    var valueStart = _sp - width;
                    Array.Copy(_stack, valueStart, _stack, address, width);
                    _sp = valueStart;
                    return;
                }

            case OpCode.LdArg:
                PushSlot(_stack[frame.SlotBase + instruction.Operand]);
                return;

            case OpCode.StArg:
                _stack[frame.SlotBase + instruction.Operand] = PopSlot();
                return;

            case OpCode.LdThis:
                PushSlot(_stack[frame.SlotBase]);
                return;

            // ---------------------------------------------------------------- 字段 ----------------------------------------------------------------
            case OpCode.LdFld:
                {
                    var offset = HeapLayout.HeaderSlots + (instruction.Operand & 0xFFFF);
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var receiver = PopRef();
                    CheckNonNull(receiver);
                    for (var i = 0; i < width; i++)
                    {
                        PushSlot(_memory.Heap.GetSlot(receiver, offset + i));
                    }

                    return;
                }

            case OpCode.StFld:
                {
                    var offset = HeapLayout.HeaderSlots + (instruction.Operand & 0xFFFF);
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var valueStart = _sp - width;
                    var receiver = new ObjectRef(_stack[valueStart - 1]);
                    CheckNonNull(receiver);
                    for (var i = 0; i < width; i++)
                    {
                        _memory.Heap.SetSlot(receiver, offset + i, _stack[valueStart + i]);
                    }

                    _sp = valueStart - 1;
                    return;
                }

            case OpCode.LdSfld:
                {
                    var slot = instruction.Operand & 0xFFFF;
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    for (var i = 0; i < width; i++)
                    {
                        PushSlot(_statics.Get(slot + i));
                    }

                    return;
                }

            case OpCode.StSfld:
                {
                    var slot = instruction.Operand & 0xFFFF;
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var valueStart = _sp - width;
                    for (var i = 0; i < width; i++)
                    {
                        _statics.Set(slot + i, _stack[valueStart + i]);
                    }

                    _sp = valueStart;
                    return;
                }

            // ---------------------------------------------------------------- 栈 ----------------------------------------------------------------
            case OpCode.Dup:
                {
                    var slots = instruction.Operand;
                    var start = _sp - slots;
                    for (var i = 0; i < slots; i++)
                    {
                        PushSlot(_stack[start + i]);
                    }

                    return;
                }

            case OpCode.Dup2:
                {
                    var start = _sp - 2;
                    var first = _stack[start];
                    var second = _stack[start + 1];
                    PushSlot(first);
                    PushSlot(second);
                    return;
                }

            case OpCode.Pop:
                _sp -= instruction.Operand;
                if (_sp < 0)
                {
                    throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "求值栈下溢。");
                }

                return;

            // ---------------------------------------------------------------- 数组 ----------------------------------------------------------------
            case OpCode.NewArr:
                {
                    var length = PopSlot();
                    if (length < 0)
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组长度不能为负数：" + length + "。");
                    }

                    // 元素槽宽和引用布局取自操作数指定的数组类型。
                    var arrayTypeIndex = instruction.Operand;
                    var arrayType = TypeAt(arrayTypeIndex);
                    var slots = Math.Max(1, arrayType.ElementSlotCount);
                    var dataSlots = (long)length * slots;
                    var objectSlots = HeapLayout.HeaderSlots + dataSlots;
                    var heap = _memory.Heap;
                    if (heap.HeapSize + objectSlots > Array.MaxLength)
                    {
                        if (objectSlots < Array.MaxLength)
                        {
                            CollectGarbage();
                        }

                        if (heap.HeapSize + objectSlots > Array.MaxLength)
                        {
                            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组长度超出可用的堆槽位：" + length + "。");
                        }
                    }

                    PushRef(heap.Allocate(arrayTypeIndex, HeapLayout.FlagArray, (int)dataSlots, aux: length));
                    MaybeCollect();
                    return;
                }

            case OpCode.LdLen:
                {
                    // LdLen 消费接收者并压入长度（与代码生成器的栈深度假设一致）。
                    var reference = PopRef();
                    if (reference.IsNull)
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.NullReference, "对 null 求 Length（NullReferenceException）。");
                    }

                    if (_memory.Heap.HasFlag(reference, HeapLayout.FlagString))
                    {
                        PushSlot(_memory.Heap.GetString(reference).Length);
                        return;
                    }

                    if (_memory.Heap.HasFlag(reference, HeapLayout.FlagArray))
                    {
                        PushSlot(_memory.Heap.GetArrayLength(reference));
                        return;
                    }

                    throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对象没有 Length。");
                }

            case OpCode.LdElem:
                {
                    // 操作数 = 元素槽数（float 为 2）。
                    var index = PopSlot();
                    var array = PopRef();
                    PushElement(array, index, Math.Max(1, instruction.Operand));
                    return;
                }
            case OpCode.StElem:
                {
                    // 栈上：array、index、value（value 占「元素槽数」个槽，操作数即为该槽数）。
                    var valueSlots = Math.Max(1, instruction.Operand);
                    for (var i = valueSlots - 1; i >= 0; i--)
                    {
                        _pendingElementValue[i] = PopSlot();
                    }

                    var index = PopSlot();
                    var array = PopRef();
                    StoreElementElements(array, index, _pendingElementValue, valueSlots);
                    return;
                }

            // ---------------------------------------------------------------- 对象 ----------------------------------------------------------------
            case OpCode.NewObj:
                {
                    // NewObj 的语义：栈上是构造函数实参；分配对象并把接收者插到实参之下，
                    // 以 start 为栈基址执行构造函数；构造函数返回后栈上恰好保留对象引用。
                    var constructor = _image.Methods[instruction.Operand];

                    // 内建构造函数（exception(string)）不进入方法帧，直接构造对象。
                    if (constructor.Intrinsic == MiniCLR.Core.Semantics.IntrinsicKind.ExceptionConstructor)
                    {
                        var messageRef = PopRef();
                        var exception = CreateException(RuntimeExceptionKind.User, messageRef.IsNull ? null : _memory.GetString(messageRef));
                        PushRef(exception);
                        MaybeCollect();
                        return;
                    }

                    var type = TypeAt(constructor.OwnerTypeIndex);
                    var reference = _memory.NewObject(constructor.OwnerTypeIndex, type.InstanceSlotCount);

                    // 此时栈上只有构造函数的显式实参（不含 this），因此起点按参数槽数计算。
                    var argumentSlots = constructor.AbsoluteArgumentSlots;
                    var explicitArgumentSlots = argumentSlots - 1;
                    var start = _sp - explicitArgumentSlots;
                    EnsureStack(1);

                    for (var i = _sp; i > start; i--)
                    {
                        _stack[i] = _stack[i - 1];
                    }

                    _stack[start] = reference.Index;
                    _sp++;
                    UpdatePeakStackDepth();

                    var returnPc = Top.Pc;
                    PushFrame(constructor, argumentSlots, returnPc, start, isEntry: false);

                    // 在新帧上标记「返回后需要把接收者留在栈上」。
                    Top.Pc = 0;
                    _framesProducingObject.Add(Top);
                    MaybeCollect();
                    return;
                }

            case OpCode.NewExc:
                PushRef(CreateException((RuntimeExceptionKind)instruction.Operand));
                MaybeCollect();
                return;

            case OpCode.CheckNotNull:
                CheckNonNull(PeekRef());
                return;

            case OpCode.Throw:
                {
                    var exception = PopRef();
                    CheckNonNull(exception);
                    ThrowException(exception, _lastInstructionSourceLine);
                    return;
                }

            case OpCode.TypeOf:
                {
                    var reference = PopRef();
                    PushSlot(reference.IsNull ? -1 : ObjectTypeIndexOf(reference));
                    return;
                }

            case OpCode.ThrowRuntime:
                throw new VmRuntimeException((RuntimeExceptionKind)instruction.Operand, DefaultMessage((RuntimeExceptionKind)instruction.Operand));

            case OpCode.Catch:
                // catch 入口：异常对象已在栈顶（由 ThrowException 压入），保存到局部槽位。
                _stack[frame.SlotBase + instruction.Operand] = PopSlot();
                return;

            // ---------------------------------------------------------------- 整数运算 ----------------------------------------------------------------
            case OpCode.AddI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(unchecked(left + right));
                    return;
                }

            case OpCode.SubI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(unchecked(left - right));
                    return;
                }

            case OpCode.MulI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(unchecked(left * right));
                    return;
                }

            case OpCode.DivI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    if (right == 0)
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.DivideByZero, DefaultMessage(RuntimeExceptionKind.DivideByZero));
                    }

                    PushSlot(right == -1 ? unchecked(-left) : left / right);
                    return;
                }

            case OpCode.RemI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    if (right == 0)
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.DivideByZero, DefaultMessage(RuntimeExceptionKind.DivideByZero));
                    }

                    PushSlot(right == -1 ? 0 : left % right);
                    return;
                }

            case OpCode.NegI4:
                PushSlot(unchecked(-PopSlot()));
                return;

            case OpCode.NotI4:
                PushSlot(~PopSlot());
                return;

            case OpCode.AndI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(left & right);
                    return;
                }

            case OpCode.OrI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(left | right);
                    return;
                }

            case OpCode.XorI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(left ^ right);
                    return;
                }

            case OpCode.ShlI4:
                {
                    var shift = PopSlot();
                    var value = PopSlot();
                    PushSlot(value << (shift & 31));
                    return;
                }

            case OpCode.ShrI4:
                {
                    var shift = PopSlot();
                    var value = PopSlot();
                    PushSlot(value >> (shift & 31));
                    return;
                }

            // ---------------------------------------------------------------- 浮点运算 ----------------------------------------------------------------
            case OpCode.ConvI4F8:
                PushDouble(PopSlot());
                return;

            case OpCode.ConvF8I4:
                {
                    var value = PopDouble();
                    if (double.IsNaN(value))
                    {
                        PushSlot(0);
                    }
                    else if (value >= int.MaxValue)
                    {
                        PushSlot(int.MaxValue);
                    }
                    else if (value <= int.MinValue)
                    {
                        PushSlot(int.MinValue);
                    }
                    else
                    {
                        PushSlot((int)value);
                    }

                    return;
                }

            case OpCode.AddF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushDouble(left + right);
                    return;
                }

            case OpCode.SubF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushDouble(left - right);
                    return;
                }

            case OpCode.MulF8:
                PushDouble(PopDouble() * PopDouble());
                return;

            case OpCode.DivF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushDouble(left / right);
                    return;
                }

            case OpCode.RemF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushDouble(left % right);
                    return;
                }

            case OpCode.NegF8:
                PushDouble(-PopDouble());
                return;

            case OpCode.PowF8:
                {
                    var exponent = PopDouble();
                    var value = PopDouble();
                    PushDouble(Math.Pow(value, exponent));
                    return;
                }

            // ---------------------------------------------------------------- 比较 ----------------------------------------------------------------
            case OpCode.CeqI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left == right);
                    return;
                }

            case OpCode.CneI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left != right);
                    return;
                }

            case OpCode.CltI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left < right);
                    return;
                }

            case OpCode.CleI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left <= right);
                    return;
                }

            case OpCode.CgtI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left > right);
                    return;
                }

            case OpCode.CgeI4:
                {
                    var right = PopSlot();
                    var left = PopSlot();
                    PushBool(left >= right);
                    return;
                }

            case OpCode.CeqF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left == right);
                    return;
                }

            case OpCode.CneF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left != right);
                    return;
                }

            case OpCode.CltF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left < right);
                    return;
                }

            case OpCode.CleF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left <= right);
                    return;
                }

            case OpCode.CgtF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left > right);
                    return;
                }

            case OpCode.CgeF8:
                {
                    var right = PopDouble();
                    var left = PopDouble();
                    PushBool(left >= right);
                    return;
                }

            case OpCode.CeqRef:
                {
                    var right = PopRef();
                    var left = PopRef();
                    PushBool(ReferencesEqual(left, right));
                    return;
                }

            case OpCode.CneRef:
                {
                    var right = PopRef();
                    var left = PopRef();
                    PushBool(!ReferencesEqual(left, right));
                    return;
                }

            case OpCode.Not:
                PushBool(!PopBool());
                return;

            // ---------------------------------------------------------------- 控制流 ----------------------------------------------------------------
            case OpCode.Br:
                frame.Pc += instruction.Operand;
                return;

            case OpCode.Leave:
                LeaveProtectedRegion(frame, frame.Pc + instruction.Operand);
                return;

            case OpCode.BrFalse:
                if (!PopBool())
                {
                    frame.Pc += instruction.Operand;
                }

                return;

            case OpCode.BrTrue:
                if (PopBool())
                {
                    frame.Pc += instruction.Operand;
                }

                return;

            case OpCode.Ret:
                if (!ReturnFromFrame(hasValue: false, returnSlots: 0))
                {
                    _callStack.Clear();
                }

                return;

            case OpCode.RetVal:
                {
                    var returnSlots = frame.Method.ReturnSlotCount;
                    if (!ReturnFromFrame(hasValue: true, returnSlots: returnSlots))
                    {
                        _callStack.Clear();
                    }

                    return;
                }

            // ---------------------------------------------------------------- 调用 ----------------------------------------------------------------
            case OpCode.Call:
            case OpCode.CallVirt:
                CallMethod(_image.Methods[instruction.Operand]);
                return;

            case OpCode.CallSlot:
                CallVirtualMethod(instruction.Operand);
                return;

            // ---------------------------------------------------------------- 类型 ----------------------------------------------------------------
            case OpCode.Conv:
                {
                    var conversion = (ConversionOp)(instruction.Operand & 0xFF);
                    var targetIndex = instruction.Operand >> 8;
                    ExecuteConversion(conversion, targetIndex);
                    return;
                }

            case OpCode.IsInst:
                {
                    var reference = PopRef();
                    if (reference.IsNull)
                    {
                        PushBool(false);
                        return;
                    }

                    PushBool(IsAssignable(ObjectTypeIndexOf(reference), instruction.Operand));
                    return;
                }

            case OpCode.EndFinally:
                EndFinally(frame);
                return;

            // ---------------------------------------------------------------- 平台 ----------------------------------------------------------------
            case OpCode.Print:
                PrintValue((ValueKindCode)instruction.Operand);
                return;

            case OpCode.Println:
                _options.Output.WriteLine();
                return;

            case OpCode.Assert:
                if (!PopBool())
                {
                    throw new VmRuntimeException(RuntimeExceptionKind.Assertion, DefaultMessage(RuntimeExceptionKind.Assertion));
                }

                return;

            case OpCode.StringFormat:
                StringFormat(instruction.Operand);
                MaybeCollect();
                return;

            default:
                throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "未实现的指令：" + instruction.OpCode);
        }
    }

    // ================================================================== 指令实现辅助 ==================================================================

    private void CheckNonNull(ObjectRef reference)
    {
        if (reference.IsNull)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.NullReference, DefaultMessage(RuntimeExceptionKind.NullReference));
        }
    }

    /// <summary>
    /// 引用相等：字符串按内容比较（符合 C# 与直觉，也让 string switch 可用），
    /// 其余引用按句柄比较。null 仅与 null 相等。
    /// </summary>
    private bool ReferencesEqual(ObjectRef left, ObjectRef right)
    {
        if (left == right)
        {
            return true;
        }

        if (left.IsNull || right.IsNull)
        {
            return false;
        }

        var leftIsString = _memory.Heap.HasFlag(left, HeapLayout.FlagString);
        var rightIsString = _memory.Heap.HasFlag(right, HeapLayout.FlagString);
        return leftIsString && rightIsString &&
               string.Equals(_memory.GetString(left), _memory.GetString(right), StringComparison.Ordinal);
    }

    /// <summary>
    /// 数组元素的槽数：由 NewArr 时记录的元素宽度决定。
    /// 由于数组对象头不再保存元素类型索引，这里通过数据槽总数 / 长度反推。
    /// </summary>
    private static int ArrayElementSlotCount(ObjectRef array, ManagedHeap heap)
    {
        var length = heap.GetArrayLength(array);
        if (length <= 0)
        {
            return 1;
        }

        var dataSlots = heap.GetObjectSize(array) - HeapLayout.HeaderSlots;
        return Math.Max(1, dataSlots / length);
    }

    /// <summary>暂存正在写入的数组元素值（float 需要 2 槽）。</summary>
    private readonly int[] _pendingElementValue = new int[2];

    /// <summary>按元素槽数把值写入数组元素。</summary>
    private void StoreElementElements(ObjectRef array, int index, int[] slots, int slotCount)
    {
        CheckNonNull(array);
        if (!_memory.Heap.HasFlag(array, HeapLayout.FlagArray))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对非数组对象使用下标赋值。");
        }

        var length = _memory.Heap.GetArrayLength(array);
        if (index < 0 || index >= length)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组下标 " + index + " 越界（长度 " + length + "）。");
        }

        // 元素宽度由指令操作数给出，不再从堆中反推（对象可能已被回收/布局变化）。
        var baseSlot = HeapLayout.HeaderSlots + index * Math.Max(1, slotCount);
        for (var i = 0; i < slotCount; i++)
        {
            _memory.Heap.SetSlot(array, baseSlot + i, slots[i]);
        }
    }

    /// <summary>按元素槽数把数组元素压栈。</summary>
    private void PushElement(ObjectRef array, int index, int slotCount)
    {
        CheckNonNull(array);
        if (_memory.Heap.HasFlag(array, HeapLayout.FlagString))
        {
            var text = _memory.Heap.GetString(array);
            if (index < 0 || index >= text.Length)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "字符串下标 " + index + " 越界（长度 " + text.Length + "）。");
            }

            PushSlot(text[index]);
            return;
        }

        if (!_memory.Heap.HasFlag(array, HeapLayout.FlagArray))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对非数组对象使用下标访问。");
        }

        var length = _memory.Heap.GetArrayLength(array);
        if (index < 0 || index >= length)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组下标 " + index + " 越界（长度 " + length + "）。");
        }

        var baseSlot = HeapLayout.HeaderSlots + index * slotCount;
        for (var i = 0; i < slotCount; i++)
        {
            PushSlot(_memory.Heap.GetSlot(array, baseSlot + i));
        }
    }

    private int LoadElement(ObjectRef array, int index)
    {
        CheckNonNull(array);
        if (_memory.Heap.HasFlag(array, HeapLayout.FlagString))
        {
            var text = _memory.Heap.GetString(array);
            if (index < 0 || index >= text.Length)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "字符串下标 " + index + " 越界（长度 " + text.Length + "）。");
            }

            return text[index];
        }

        if (!_memory.Heap.HasFlag(array, HeapLayout.FlagArray))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对非数组对象使用下标访问。");
        }

        var length = _memory.Heap.GetArrayLength(array);
        if (index < 0 || index >= length)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组下标 " + index + " 越界（长度 " + length + "）。");
        }

        var slotCount = ArrayElementSlotCount(array, _memory.Heap);
        return _memory.Heap.GetSlot(array, HeapLayout.HeaderSlots + index * slotCount);
    }

    private void StoreElement(ObjectRef array, int index, int value)
    {
        CheckNonNull(array);
        if (!_memory.Heap.HasFlag(array, HeapLayout.FlagArray))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对非数组对象使用下标赋值。");
        }

        var length = _memory.Heap.GetArrayLength(array);
        if (index < 0 || index >= length)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "数组下标 " + index + " 越界（长度 " + length + "）。");
        }

        var elementType = TypeAt(_memory.Heap.GetTypeIndex(array));
        var slot = HeapLayout.HeaderSlots + index * Math.Max(1, elementType.ElementSlotCount);
        _memory.Heap.SetSlot(array, slot, value);
    }

    private void ExecuteConversion(ConversionOp conversion, int targetIndex)
    {
        switch (conversion)
        {
            case ConversionOp.CastReference:
            case ConversionOp.CastArray:
                {
                    var reference = PopRef();
                    if (reference.IsNull)
                    {
                        PushRef(reference);
                        return;
                    }

                    if (!IsAssignable(ObjectTypeIndexOf(reference), targetIndex))
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast,
                            "无法把类型 '" + TypeAt(ObjectTypeIndexOf(reference)).Name + "' 的对象转换为 '" + TypeAt(targetIndex).Name + "'。");
                    }

                    PushRef(reference);
                    return;
                }

            case ConversionOp.AsReference:
                {
                    var reference = PopRef();
                    if (reference.IsNull || IsAssignable(ObjectTypeIndexOf(reference), targetIndex))
                    {
                        PushRef(reference);
                    }
                    else
                    {
                        PushRef(ObjectRef.Null);
                    }

                    return;
                }

            default:
                return;
        }
    }

    /// <summary>
    /// 调用方法。
    ///
    /// 栈布局约定：
    ///  - 静态方法：实参；
    ///  - 实例方法：接收者在实参之下，即 [receiver, arg1..argN]（NewObj 会把新对象放在实参之下）；
    ///  - 构造函数（.ctor）：调用方只压入实参，接收者是即将分配的新对象；NewObj 负责分配并调用它。
    /// </summary>
    private void CallVirtualMethod(int operand)
    {
        var virtualSlot = operand & 0xFFFF;
        var argumentSlots = (int)((uint)operand >> 16);
        var receiver = new ObjectRef(_stack[_sp - 1 - argumentSlots]);
        CheckNonNull(receiver);
        var actualType = TypeAt(ObjectTypeIndexOf(receiver));
        if (virtualSlot >= actualType.VirtualTable.Length)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "虚方法槽 " + virtualSlot + " 在类型 '" + actualType.Name + "' 上不存在。");
        }

        var methodIndex = actualType.VirtualTable[virtualSlot];
        if (methodIndex < 0)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "虚方法槽 " + virtualSlot + " 在类型 '" + actualType.Name + "' 上未绑定实现。");
        }

        CallMethod(_image.Methods[methodIndex]);
    }

    private void CallMethod(ExecutableMethod target)
    {
        // 内建方法（string 的 Length / Substring / ToUpper 等）由宿主直接实现。
        if (target.Intrinsic != MiniCLR.Core.Semantics.IntrinsicKind.None)
        {
            ExecuteIntrinsic(target);
            return;
        }

        ExecuteCall(target);
    }

    /// <summary>
    /// 执行内建方法（string 的 Length / Substring / ToUpper 等）。
    /// 调用方已把接收者与实参压栈；这里按顺序取出、执行宿主实现、把结果压回。
    /// </summary>
    private void ExecuteIntrinsic(ExecutableMethod method)
    {
        var parameterSlots = 0;
        foreach (var slotCount in method.ParameterSlotCounts)
        {
            parameterSlots += slotCount;
        }

        var receiverSlots = method.IsStatic ? 0 : 1;
        var totalSlots = parameterSlots + receiverSlots;
        var baseIndex = _sp - totalSlots;

        var receiver = method.IsStatic ? ObjectRef.Null : new ObjectRef(_stack[baseIndex]);
        if (!method.IsStatic)
        {
            CheckNonNull(receiver);
        }

        // 读取实参（位于接收者之后）。
        var argumentStart = baseIndex + receiverSlots;
        var arg0Int = 0;
        var arg1Int = 0;
        var arg0Ref = ObjectRef.Null;
        var arg1Ref = ObjectRef.Null;
        if (method.ParameterSlotCounts.Length > 0)
        {
            arg0Int = _stack[argumentStart];
            arg0Ref = new ObjectRef(arg0Int);
        }

        if (method.ParameterSlotCounts.Length > 1)
        {
            var secondOffset = argumentStart + (method.ParameterSlotCounts[0] == 2 ? 2 : 1);
            arg1Int = _stack[secondOffset];
            arg1Ref = new ObjectRef(arg1Int);
        }

        // 仅当接收者确实是字符串时才解码文本（exception.Message 等其余内建方法不读取）。
        var receiverIsString = !receiver.IsNull && _memory.Heap.HasFlag(receiver, HeapLayout.FlagString);
        var text = receiverIsString ? _memory.GetString(receiver) : null;
        object? result = null;
        var resultIsReference = false;
        var resultSlots = 0;

        switch (method.Intrinsic)
        {
            // exception 的构造由 NewObj 单独处理（见 OpCode.NewObj 的内建构造函数分支），
            // 这里只处理在已存在的异常对象上调用 Message。
            case MiniCLR.Core.Semantics.IntrinsicKind.ExceptionMessage:
                result = _memory.NewString(GetExceptionMessage(receiver));
                resultIsReference = true;
                resultSlots = 1;
                break;
            case MiniCLR.Core.Semantics.IntrinsicKind.FormatInt:
                result = _memory.NewString(arg0Int.ToString(System.Globalization.CultureInfo.InvariantCulture));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.FormatFloat:
                result = _memory.NewString(FormatDouble(BitConverter.Int64BitsToDouble((long)arg0Int | ((long)_stack[argumentStart + 1] << 32))));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.FormatChar:
                result = _memory.NewString(((char)(ushort)arg0Int).ToString());
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.FormatBool:
                result = _memory.NewString(arg0Int != 0 ? "true" : "false");
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.FormatReference:
                {
                    var target = new ObjectRef(arg0Int);
                    result = _memory.NewString(arg0Int == 0 ? "null" : GetObjectDisplayName(target));
                    resultIsReference = true;
                    resultSlots = 1;
                    break;
                }

            case MiniCLR.Core.Semantics.IntrinsicKind.CharToString:
                result = _memory.NewString(((char)(ushort)arg0Int).ToString());
                resultIsReference = true;
                resultSlots = 1;
                break;
            case MiniCLR.Core.Semantics.IntrinsicKind.StringLength:
                result = text?.Length ?? 0;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringEquals:
                result = string.Equals(
                    arg0Ref.IsNull ? null : _memory.GetString(arg0Ref),
                    arg1Ref.IsNull ? null : _memory.GetString(arg1Ref),
                    StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringIsNullOrEmpty:
                result = string.IsNullOrEmpty(arg0Ref.IsNull ? null : _memory.GetString(arg0Ref));
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringSubstring1:
                CheckSubstringRange(text!, arg0Int, 0);
                result = _memory.NewString(text!.Substring(arg0Int));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringSubstring2:
                CheckSubstringRange(text!, arg0Int, arg1Int);
                result = _memory.NewString(text!.Substring(arg0Int, arg1Int));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringToUpper:
                result = _memory.NewString(text!.ToUpperInvariant());
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringToLower:
                result = _memory.NewString(text!.ToLowerInvariant());
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringTrim:
                result = _memory.NewString(text!.Trim());
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringIndexOf:
                result = text!.IndexOf(GetRequiredString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringContains:
                result = text!.Contains(GetRequiredString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringStartsWith:
                result = text!.StartsWith(GetRequiredString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringEndsWith:
                result = text!.EndsWith(GetRequiredString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringReplace:
                {
                    var oldText = GetRequiredString(arg0Ref);
                    var newText = GetRequiredString(arg1Ref);
                    if (oldText.Length == 0)
                    {
                        throw new VmRuntimeException(RuntimeExceptionKind.User, "Replace 的查找文本不能为空字符串。");
                    }

                    result = _memory.NewString(text!.Replace(oldText, newText, StringComparison.Ordinal));
                    resultIsReference = true;
                    resultSlots = 1;
                    break;
                }

            case MiniCLR.Core.Semantics.IntrinsicKind.StringSplit:
                {
                    var parts = text!.Split((char)(ushort)arg0Int);
                    var arrayRef = _memory.NewArray(_image.StringArrayTypeIndex, parts.Length, 1);
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var element = _memory.NewString(parts[i]);
                        _memory.Heap.SetSlot(arrayRef, MiniCLR.Runtime.HeapLayout.HeaderSlots + i, element.Index);
                    }

                    result = arrayRef;
                    resultIsReference = true;
                    resultSlots = 1;
                    break;
                }

            default:
                throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "未实现的内建方法：" + method.Name);
        }

        // 清理调用方已压入的槽位，再压回结果。
        _sp = baseIndex;
        if (resultSlots > 0)
        {
            if (resultIsReference && result is ObjectRef reference)
            {
                PushRef(reference);
                MaybeCollect();
            }
            else if (result is int intResult)
            {
                PushSlot(intResult);
            }
            else if (result is bool boolResult)
            {
                PushBool(boolResult);
            }
            else if (result is double doubleResult)
            {
                PushDouble(doubleResult);
            }
            else
            {
                PushRef(ObjectRef.Null);
            }
        }
    }

    private static void CheckSubstringRange(string text, int start, int length)
    {
        if ((uint)start > (uint)text.Length || (uint)length > (uint)(text.Length - start))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange,
                "Substring 的起点或长度超出字符串范围（长度 " + text.Length + "）。");
        }
    }

    private string GetRequiredString(ObjectRef reference)
    {
        CheckNonNull(reference);
        return _memory.GetString(reference);
    }

    /// <summary>对象在字符串转换时的显示名（类型名，null 为 "null"）。</summary>
    private string GetObjectDisplayName(ObjectRef reference)
    {
        if (reference.IsNull)
        {
            return "null";
        }

        if (_memory.Heap.HasFlag(reference, MiniCLR.Runtime.HeapLayout.FlagString))
        {
            return _memory.Heap.GetString(reference);
        }

        if (_memory.Heap.HasFlag(reference, MiniCLR.Runtime.HeapLayout.FlagException))
        {
            return _memory.GetExceptionMessage(reference);
        }

        var typeIndex = _memory.Heap.GetTypeIndex(reference);
        return typeIndex >= 0 && typeIndex < _image.Types.Count ? _image.Types[typeIndex].Name : "object";
    }

    /// <summary>按调用方约定进入方法帧（接收者在实参之下）。</summary>
    private void ExecuteCall(ExecutableMethod target)
    {
        var argumentSlots = target.AbsoluteArgumentSlots;
        var stackBase = _sp - argumentSlots;
        var returnPc = Top.Pc;
        PushFrame(target, argumentSlots, returnPc, stackBase, isEntry: false);
    }

    /// <summary>尝试触发自动 GC（堆高水位超过阈值时回收）。</summary>
    private void MaybeCollect()
    {
        if (_memory.Heap.HeapSize >= _gc.AutoCollectionThreshold)
        {
            CollectGarbage();
        }
    }

    // ================================================================== 异常处理 ==================================================================

    private readonly record struct FinallyContinuation(
        Frame Frame, ExceptionClause Handler, int? Target, ObjectRef Exception, int ExceptionSourceLine,
        IReadOnlyList<string>? ExceptionStackTrace = null);

    private Stack<FinallyContinuation>? _pendingFinally;

    private void LeaveProtectedRegion(Frame frame, int target)
    {
        var handler = FindHandler(frame, target);
        if (handler is null)
        {
            frame.Pc = target;
            return;
        }

        EnterFinally(new FinallyContinuation(frame, handler, target, ObjectRef.Null, 0));
    }

    private void ThrowException(ObjectRef exception, int sourceLine, IReadOnlyList<string>? stackTrace = null)
    {
        while (_callStack.Count > 0)
        {
            var frame = Top;
            var handler = FindHandler(frame, target: null);
            DiscardExitedFinallyHandlers(frame, handler?.HandlerOffset ?? -1);
            if (handler is { Kind: ExceptionClauseKind.Catch })
            {
                _sp = frame.LocalsBase + frame.Method.LocalSlotCount;
                frame.Pc = handler.HandlerOffset;
                PushRef(exception);
                return;
            }

            // 进入 finally 或弹帧前保存原始调用栈。当前帧直接捕获异常时无需快照。
            stackTrace ??= CaptureExceptionStackTrace();
            if (handler is not null)
            {
                EnterFinally(new FinallyContinuation(frame, handler, null, exception, sourceLine, stackTrace));
                return;
            }

            _callStack.Pop();
            _framesProducingObject.Remove(frame);
            _sp = frame.StackBase;
        }

        _lastInstructionSourceLine = sourceLine;
        throw new UncaughtExceptionSignal(GetExceptionMessage(exception), stackTrace ?? Array.Empty<string>());
    }

    private string[] CaptureExceptionStackTrace()
    {
        var frames = new string[_callStack.Count];
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = _callStack[frames.Length - 1 - i];
            frames[i] = frame.Method.Name + ":" + frame.Line;
        }

        return frames;
    }

    private void EnterFinally(FinallyContinuation continuation)
    {
        (_pendingFinally ??= new Stack<FinallyContinuation>()).Push(continuation);
        var frame = continuation.Frame;
        _sp = frame.LocalsBase + frame.Method.LocalSlotCount;
        frame.Pc = continuation.Handler.HandlerOffset;
    }

    private void EndFinally(Frame frame)
    {
        if (_pendingFinally is null || !_pendingFinally.TryPeek(out var continuation) ||
            !ReferenceEquals(continuation.Frame, frame) || continuation.Handler.HandlerEnd != frame.Pc)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "EndFinally 没有对应的活动处理块。");
        }

        _pendingFinally.Pop();
        // EndFinally 位于当前保护区间之外，仍位于任何外层保护区间内。
        if (continuation.Target is int target)
        {
            LeaveProtectedRegion(frame, target);
        }
        else
        {
            ThrowException(continuation.Exception, continuation.ExceptionSourceLine, continuation.ExceptionStackTrace);
        }
    }

    private void DiscardExitedFinallyHandlers(Frame frame, int destination)
    {
        // finally 内部捕获的异常不影响其原有续点；传出该块时，新异常接管控制流。
        while (_pendingFinally is not null && _pendingFinally.TryPeek(out var pending) &&
               ReferenceEquals(pending.Frame, frame) &&
               (destination < pending.Handler.HandlerOffset || destination >= pending.Handler.HandlerEnd))
        {
            _pendingFinally.Pop();
        }
    }

    private static ExceptionClause? FindHandler(Frame frame, int? target)
    {
        var offset = frame.Pc - 1;
        ExceptionClause? innermost = null;
        foreach (var clause in frame.Method.ExceptionClauses)
        {
            if (offset < clause.Start || offset >= clause.End ||
                (target is int destination && (clause.Kind != ExceptionClauseKind.Finally ||
                    (destination >= clause.Start && destination < clause.End))))
            {
                continue;
            }

            // 保护区间相同的 catch 先处理异常，finally 在退出 catch 时运行。
            if (innermost is null || clause.Start > innermost.Start ||
                (clause.Start == innermost.Start && (clause.End < innermost.End ||
                    (clause.End == innermost.End && clause.Kind == ExceptionClauseKind.Catch))))
            {
                innermost = clause;
            }
        }

        return innermost;
    }

    // ================================================================== 平台操作 ==================================================================

    private void PrintValue(ValueKindCode kind)
    {
        switch (kind)
        {
            case ValueKindCode.Int:
                {
                    _options.Output.Write(PopSlot().ToString(CultureInfo.InvariantCulture));
                    return;
                }

            case ValueKindCode.Float:
                {
                    _options.Output.Write(FormatDouble(PopDouble()));
                    return;
                }

            case ValueKindCode.Bool:
                {
                    _options.Output.Write(PopBool() ? "true" : "false");
                    return;
                }

            case ValueKindCode.Char:
                {
                    _options.Output.Write((char)(ushort)PopSlot());
                    return;
                }

            default:
                {
                    var reference = PopRef();
                    _options.Output.Write(reference.IsNull ? "null" : _memory.Heap.GetString(reference));
                    return;
                }
        }
    }

    /// <summary>浮点格式化：与 C# <c>double.ToString("R")</c> 一致（最短往返表示）。</summary>
    internal static string FormatDouble(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>字符串插值 / 拼接：栈上依次为模板字符串、各参数（均为字符串引用），模板中的 {N} 被替换为对应参数。</summary>
    private void StringFormat(int argumentCount)
    {
        var values = new string[argumentCount];
        for (var i = argumentCount - 1; i >= 0; i--)
        {
            values[i] = PopString();
        }

        var template = PopString();
        var builder = new StringBuilder(template.Length + 16);
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && char.IsAsciiDigit(template[i + 1]))
            {
                var start = i + 1;
                var end = start;
                while (end < template.Length && char.IsAsciiDigit(template[end]))
                {
                    end++;
                }

                if (end < template.Length && template[end] == '}')
                {
                    var index = int.Parse(template.AsSpan(start, end - start), CultureInfo.InvariantCulture);
                    if (index >= 0 && index < values.Length)
                    {
                        builder.Append(values[index]);
                        i = end;
                        continue;
                    }
                }
            }

            builder.Append(c);
        }

        PushRef(_memory.NewString(builder.ToString()));
    }

    private string PopString()
    {
        var reference = PopRef();
        return reference.IsNull ? "null" : _memory.Heap.GetString(reference);
    }
}
