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
        while (_callStack.Count > 0)
        {
            var frame = Top;
            var instructions = frame.Method.Instructions;
            if (frame.Pc < 0 || frame.Pc >= instructions.Length)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "指令指针越界（" + frame.Method.Name + "）。");
            }

            var instruction = instructions[frame.Pc];
            frame.Pc++;
            _instructionCount++;

            // 记录当前指令的行号：异常传播会清空调用栈，之后 CurrentLocation() 无法再从帧取行号。
            // 编译器合成的方法（如 $div_zero）SourceLine 为 0，此时沿用调用方的行号。
            if (instruction.SourceLine > 0)
            {
                _currentSourceLine = instruction.SourceLine;
            }

            if (_options.Trace)
            {
                _options.Output.WriteLine("[trace] #" + _instructionCount + " " + frame.Method.Name + " pc=" + (frame.Pc - 1) + " " + instruction.OpCode + " " + instruction.Operand + " sp=" + _sp);
            }

            // 调试钩子：在每条指令执行前询问是否暂停（断点 / 单步）。
            // 断点暂停：本指令尚未执行，回退指令指针，恢复执行时重新取到同一条指令；
            // 单步暂停：用户已经「前进」了一步，本指令应当在恢复后执行，因此不回退。
            if (_debugHook is not null)
            {
                var action = _debugHook(this, frame, instruction);
                if (action != DebugHookResult.Continue)
                {
                    if (action == DebugHookResult.PauseBefore)
                    {
                        frame.Pc--;
                        _instructionCount--;
                    }

                    return;
                }
            }

            if (_options.MaxInstructions > 0 && _instructionCount > _options.MaxInstructions)
            {
                throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "已执行指令数超过上限 " + _options.MaxInstructions + "。");
            }

            try
            {
                ExecuteInstruction(instruction, frame);
            }
            catch (VmRuntimeException ex) when (ex.Kind != RuntimeExceptionKind.StackOverflow || _callStack.Count > 0)
            {
                ThrowException(CreateException(ex.Kind, ex.Message));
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
                return;

            case OpCode.LdcNull:
                PushRef(ObjectRef.Null);
                return;

            // ---------------------------------------------------------------- 变量 ----------------------------------------------------------------
            case OpCode.LdLoc:
                {
                    // 操作数低 16 位为槽位号，16~23 位为宽度（float 为 2）。
                    var slot = instruction.Operand & 0xFFFF;
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    for (var i = 0; i < width; i++)
                    {
                        PushSlot(GetLocal(slot + i));
                    }

                    return;
                }

            case OpCode.StLoc:
                {
                    var slot = instruction.Operand & 0xFFFF;
                    var width = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var values = new int[width];
                    for (var i = width - 1; i >= 0; i--)
                    {
                        values[i] = PopSlot();
                    }

                    for (var i = 0; i < width; i++)
                    {
                        SetLocal(slot + i, values[i]);
                    }

                    return;
                }

            case OpCode.LdArg:
                PushSlot(GetArgument(instruction.Operand));
                return;

            case OpCode.StArg:
                SetArgument(instruction.Operand, PopSlot());
                return;

            case OpCode.LdThis:
                PushSlot(GetThis());
                return;

            // ---------------------------------------------------------------- 字段 ----------------------------------------------------------------
            case OpCode.LdFld:
                {
                    // 操作数低 16 位为字段槽位，16~23 位为宽度（float 字段占 2 槽）。
                    var fieldSlot = instruction.Operand & 0xFFFF;
                    var fieldWidth = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var receiver = PopRef();
                    CheckNonNull(receiver);
                    for (var i = 0; i < fieldWidth; i++)
                    {
                        PushSlot(_memory.Heap.GetSlot(receiver, HeapLayout.HeaderSlots + fieldSlot + i));
                    }

                    return;
                }

            case OpCode.StFld:
                {
                    // 栈上：receiver 在值之下；值占「字段宽度」个槽。
                    var fieldSlot = instruction.Operand & 0xFFFF;
                    var fieldWidth = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var fieldValues = new int[fieldWidth];
                    for (var i = fieldWidth - 1; i >= 0; i--)
                    {
                        fieldValues[i] = PopSlot();
                    }

                    var receiver = PopRef();
                    CheckNonNull(receiver);
                    for (var i = 0; i < fieldWidth; i++)
                    {
                        _memory.Heap.SetSlot(receiver, HeapLayout.HeaderSlots + fieldSlot + i, fieldValues[i]);
                    }

                    return;
                }

            case OpCode.LdSfld:
                {
                    var fieldSlot = instruction.Operand & 0xFFFF;
                    var fieldWidth = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    for (var i = 0; i < fieldWidth; i++)
                    {
                        PushSlot(_statics.Get(fieldSlot + i));
                    }

                    return;
                }

            case OpCode.StSfld:
                {
                    var fieldSlot = instruction.Operand & 0xFFFF;
                    var fieldWidth = Math.Max(1, (instruction.Operand >> 16) & 0xFF);
                    var fieldValues = new int[fieldWidth];
                    for (var i = fieldWidth - 1; i >= 0; i--)
                    {
                        fieldValues[i] = PopSlot();
                    }

                    for (var i = 0; i < fieldWidth; i++)
                    {
                        _statics.Set(fieldSlot + i, fieldValues[i]);
                    }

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

                    // 操作数是数组类型索引：元素槽数取自类型信息，并把数组类型写入对象头。
                    var typeIndex = instruction.Operand;
                    var arrayType = typeIndex >= 0 && typeIndex < _image.Types.Count ? _image.Types[typeIndex] : null;
                    var slots = arrayType is not null && arrayType.IsArray ? Math.Max(1, arrayType.ElementSlotCount) : 1;
                    var reference = _memory.Heap.Allocate(arrayType is not null && arrayType.IsArray ? typeIndex : -1, HeapLayout.FlagArray, checked(length * slots), aux: length);
                    PushRef(reference);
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
                        return;
                    }

                    var type = TypeAt(constructor.OwnerTypeIndex);
                    var reference = _memory.NewObject(constructor.OwnerTypeIndex, type.InstanceSlotCount);

                    // 此时栈上只有构造函数的显式实参（不含 this），因此起点按参数槽数计算。
                    var explicitArgumentSlots = constructor.AbsoluteArgumentSlots - 1;
                    var start = _sp - explicitArgumentSlots;
                    EnsureStack(1);

                    for (var i = _sp; i > start; i--)
                    {
                        _stack[i] = _stack[i - 1];
                    }

                    _stack[start] = reference.Index;
                    _sp++;
                    if (_sp > _peakSp)
                    {
                        _peakSp = _sp;
                    }

                    var returnPc = Top.Pc;
                    PushFrame(constructor, constructor.AbsoluteArgumentSlots, returnPc, start, isEntry: false);

                    // 在新帧上标记「返回后需要把接收者留在栈上」。
                    Top.Pc = 0;
                    _framesProducingObject.Add(Top);
                    MaybeCollect();
                    return;
                }

            case OpCode.NewExc:
                PushRef(CreateException((RuntimeExceptionKind)instruction.Operand));
                return;

            case OpCode.CheckNotNull:
                CheckNonNull(PeekRef());
                return;

            case OpCode.Throw:
                {
                    var exception = PopRef();
                    ThrowException(exception);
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
                SetLocal(instruction.Operand, PopSlot());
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
                    PushBool(left == right);
                    return;
                }

            case OpCode.CneRef:
                {
                    var right = PopRef();
                    var left = PopRef();
                    PushBool(left != right);
                    return;
                }

            case OpCode.Not:
                PushBool(!PopBool());
                return;

            // ---------------------------------------------------------------- 控制流 ----------------------------------------------------------------
            case OpCode.Br:
                frame.Pc += instruction.Operand;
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
                CallMethod(_image.Methods[instruction.Operand], isVirtual: false, virtualSlot: -1);
                return;

            case OpCode.CallVirt:
                CallMethod(_image.Methods[instruction.Operand], isVirtual: true, virtualSlot: -1);
                return;

            case OpCode.CallSlot:
                CallMethod(null, isVirtual: true, virtualSlot: instruction.Operand);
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
    /// 数组元素的槽数：优先由数组对象头记录的类型索引取得；
    /// 对象头类型索引缺失时（例如测试中直接分配的原始数组）通过数据槽总数 / 长度反推。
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
    private void CallMethod(ExecutableMethod? target, bool isVirtual, int virtualSlot)
    {
        if (virtualSlot >= 0)
        {
            var receiver = PeekRef();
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

            target = _image.Methods[methodIndex];        }

        if (target is null)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "调用目标为空。");
        }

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
                result = _memory.NewString(text!.Substring(arg0Int));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringSubstring2:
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
                result = text!.IndexOf(_memory.GetString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringContains:
                result = text!.Contains(_memory.GetString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringStartsWith:
                result = text!.StartsWith(_memory.GetString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringEndsWith:
                result = text!.EndsWith(_memory.GetString(arg0Ref), StringComparison.Ordinal);
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringReplace:
                result = _memory.NewString(text!.Replace(_memory.GetString(arg0Ref), _memory.GetString(arg1Ref), StringComparison.Ordinal));
                resultIsReference = true;
                resultSlots = 1;
                break;

            case MiniCLR.Core.Semantics.IntrinsicKind.StringSplit:
                {
                    var parts = text!.Split((char)(ushort)arg0Int);
                    var arrayType = TypeAt(_image.StringTypeIndex >= 0 ? _image.StringTypeIndex : _image.ObjectTypeIndex);
                    _ = arrayType;
                    var arrayRef = _memory.NewArray(TypeIndexOfStringArray(), parts.Length, 1);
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
    /// <summary>string 元素数组（string[]）的类型索引；类型表中没有登记时退回 string 类型索引。</summary>
    private int TypeIndexOfStringArray()
    {
        if (_image.StringTypeIndex >= 0)
        {
            for (var i = 0; i < _image.Types.Count; i++)
            {
                var type = _image.Types[i];
                if (type.IsArray && type.ElementTypeIndex == _image.StringTypeIndex)
                {
                    return i;
                }
            }
        }

        return _image.StringTypeIndex >= 0 ? _image.StringTypeIndex : _image.ObjectTypeIndex;
    }
    /// <summary>按已确定的栈布局进入方法帧。</summary>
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

    /// <summary>
    /// 抛出异常：从当前帧开始向外查找 catch 处理块；没有处理块时清理调用栈并抛出 <see cref="UncaughtExceptionSignal"/>。
    /// </summary>
    private void ThrowException(ObjectRef exception)
    {
        // 先保存调用栈快照：下面的循环会逐帧弹出，之后就无法再还原抛出点。
        var trace = GetStackTrace().Select(f => f.Method.Name + ":" + f.Line).ToList();

        while (_callStack.Count > 0)
        {
            var frame = Top;
            var offset = frame.Pc - 1;
            var handler = FindCatchHandler(frame.Method, offset);
            if (handler is not null)
            {
                _sp = frame.LocalsBase + frame.Method.LocalSlotCount;
                frame.Pc = handler.HandlerOffset;
                PushRef(exception);
                return;
            }

            _callStack.Pop();
            _sp = frame.StackBase;
        }

        throw new UncaughtExceptionSignal(GetExceptionMessage(exception), trace);
    }

    private static ExceptionClause? FindCatchHandler(ExecutableMethod method, int offset)
    {
        foreach (var clause in method.ExceptionClauses)
        {
            if (clause.Kind == ExceptionClauseKind.Catch && offset >= clause.Start && offset < clause.End)
            {
                return clause;
            }
        }

        return null;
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
