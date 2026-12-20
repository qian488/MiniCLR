using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;
using Cil = System.Reflection.Emit.OpCodes;
using OpCode = MiniCLR.Core.Bytecode.OpCode;

namespace MiniCLR.Vm;

public sealed partial class VirtualMachine
{
    private long _jitBlocks;

    private bool TryRunCompiledBlock(Frame frame)
    {
        var plan = frame.CompiledCode ??= CompiledBlocks.Get(frame.Method);
        if (!plan.TryGetBlock(frame.Pc, out var block)) return false;

        try
        {
            plan.Run(this, frame, block.Index);
        }
        catch (VmRuntimeException exception)
        {
            CountCompiledInstructions(frame.Method, block.Start, frame.Pc);
            ThrowException(CreateException(exception.Kind, exception.Message), _lastInstructionSourceLine, _lastInstructionSourceColumn);
            MaybeCollect();
            return true;
        }
        catch
        {
            CountCompiledInstructions(frame.Method, block.Start, frame.Pc);
            throw;
        }

        _jitBlocks++;
        _instructionCount += block.Length;
        if (block.SourceLine > 0)
        {
            _lastInstructionSourceLine = block.SourceLine;
            _lastInstructionSourceColumn = block.SourceColumn;
        }
        if (block.Tail is { } tail) ExecuteCompiledTail(frame, tail);
        return true;
    }

    private void ExecuteCompiledTail(Frame frame, Instruction tail)
    {
        frame.Pc++;
        if (tail.SourceLine > 0)
        {
            _lastInstructionSourceLine = tail.SourceLine;
            _lastInstructionSourceColumn = tail.SourceColumn;
        }

        try
        {
            if (tail.OpCode == OpCode.Call && !EnsureInstructionTypeInitialized(tail)) return;
            _instructionCount++;
            switch (tail.OpCode)
            {
                case OpCode.CallSlot:
                    CallVirtualMethod(tail.Operand);
                    break;
                case OpCode.Call or OpCode.CallVirt:
                    CallMethod(_image.Methods[tail.Operand]);
                    break;
                case OpCode.Ret or OpCode.RetVal:
                    ReturnFromInstruction(frame, tail.OpCode == OpCode.RetVal);
                    break;
            }
        }
        catch (VmRuntimeException exception)
        {
            ThrowException(CreateException(exception.Kind, exception.Message), _lastInstructionSourceLine, _lastInstructionSourceColumn);
            MaybeCollect();
        }
    }

    private void CountCompiledInstructions(ExecutableMethod method, int start, int end)
    {
        end = Math.Clamp(end, start, method.Instructions.Length);
        _instructionCount += end - start;
        for (var pc = end - 1; pc >= start; pc--)
        {
            var instruction = method.Instructions[pc];
            if (instruction.SourceLine <= 0) continue;
            _lastInstructionSourceLine = instruction.SourceLine;
            _lastInstructionSourceColumn = instruction.SourceColumn;
            break;
        }
    }

    // 使用与解释器相同的栈槽和堆句柄表示，普通调用与异常展开直接接续 VM 帧。
    private void LoadLocal(Frame frame, int operand)
    {
        var address = frame.SlotBase + (operand & 0xFFFF);
        var width = Math.Max(1, (operand >> 16) & 0xFF);
        if (width == 1)
        {
            PushSlot(_stack[address], _stackReferences[address]);
            return;
        }

        EnsureStack(width);
        Array.Copy(_stack, address, _stack, _sp, width);
        Array.Copy(_stackReferences, address, _stackReferences, _sp, width);
        _sp += width;
        UpdatePeakStackDepth();
    }

    private void StoreLocal(Frame frame, int operand)
    {
        var address = frame.SlotBase + (operand & 0xFFFF);
        var width = Math.Max(1, (operand >> 16) & 0xFF);
        if (width == 1)
        {
            CopySlot(--_sp, address);
            return;
        }

        var valueStart = _sp - width;
        Array.Copy(_stack, valueStart, _stack, address, width);
        Array.Copy(_stackReferences, valueStart, _stackReferences, address, width);
        _sp = valueStart;
    }

    private void LoadField(int operand)
    {
        var offset = operand & 0xFFFF;
        var width = Math.Max(1, (operand >> 16) & 0xFF);
        var receiver = PopRef();
        CheckNonNull(receiver);
        var references = GetFieldReferenceSlots(receiver);
        for (var i = 0; i < width; i++)
        {
            PushSlot(_memory.Heap.GetSlot(receiver, HeapLayout.HeaderSlots + offset + i), references.Contains(offset + i));
        }
    }

    private void StoreField(int operand)
    {
        var offset = HeapLayout.HeaderSlots + (operand & 0xFFFF);
        var width = Math.Max(1, (operand >> 16) & 0xFF);
        var valueStart = _sp - width;
        var receiver = new ObjectRef(_stack[valueStart - 1]);
        CheckNonNull(receiver);
        for (var i = 0; i < width; i++) _memory.Heap.SetSlot(receiver, offset + i, _stack[valueStart + i]);
        _sp = valueStart - 1;
    }

    private void LoadElementSlotsIntoStack(int offset, int width)
    {
        var index = PopSlot();
        PushElement(PopRef(), index, offset, width);
    }

    private void LoadLength()
    {
        var reference = PopRef();
        if (reference.IsNull)
            throw new VmRuntimeException(RuntimeExceptionKind.NullReference, "对 null 求 Length（NullReferenceException）。");
        var heap = _memory.Heap;
        if (heap.HasFlag(reference, HeapLayout.FlagString))
        {
            PushSlot(heap.GetString(reference).Length);
            return;
        }
        if (heap.HasFlag(reference, HeapLayout.FlagArray))
        {
            PushSlot(heap.GetArrayLength(reference));
            return;
        }
        throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "对象没有 Length。");
    }

    private void DuplicateSlots(int width)
    {
        EnsureStack(width);
        Array.Copy(_stack, _sp - width, _stack, _sp, width);
        Array.Copy(_stackReferences, _sp - width, _stackReferences, _sp, width);
        _sp += width;
        UpdatePeakStackDepth();
    }

    private void DropSlots(int width)
    {
        _sp -= width;
        if (_sp < 0) throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "求值栈下溢。");
    }

    private void CheckTopReference() => CheckNonNull(PeekRef());

    private void IntegerDivision(bool remainder)
    {
        var right = PopSlot();
        var left = PopSlot();
        if (right == 0)
            throw new VmRuntimeException(RuntimeExceptionKind.DivideByZero, DefaultMessage(RuntimeExceptionKind.DivideByZero));
        if (remainder) PushSlot(right == -1 ? 0 : left % right);
        else PushSlot(right == -1 ? unchecked(-left) : left / right);
    }

    internal sealed class CompiledBlocks
    {
        internal readonly record struct Block(int Index, int Start, int Length, int SourceLine, int SourceColumn, Instruction? Tail);

        private static readonly CompiledBlocks Empty = new([], [], static (_, _, _) => { });
        private static readonly FieldInfo ProgramCounter = typeof(Frame).GetField(nameof(Frame.Pc))!;
        private static readonly MethodInfo PopInteger = Operation(nameof(PopSlot));
        private static readonly MethodInfo PushInteger = Operation(nameof(PushSlot));
        private static readonly MethodInfo PopFloating = Operation(nameof(PopDouble));
        private static readonly MethodInfo PushFloating = Operation(nameof(PushDouble));
        private static readonly MethodInfo LoadLocalSlots = Operation(nameof(LoadLocal));
        private static readonly MethodInfo StoreLocalSlots = Operation(nameof(StoreLocal));
        private static readonly MethodInfo LoadFieldSlots = Operation(nameof(LoadField));
        private static readonly MethodInfo StoreFieldSlots = Operation(nameof(StoreField));
        private static readonly MethodInfo LoadElementSlots = Operation(nameof(LoadElementSlotsIntoStack));
        private static readonly MethodInfo StoreElement = Operation(nameof(StoreElementSlots));
        private static readonly MethodInfo ReadLength = Operation(nameof(LoadLength));
        private static readonly MethodInfo CopyTop = Operation(nameof(DuplicateSlots));
        private static readonly MethodInfo DropTop = Operation(nameof(DropSlots));
        private static readonly MethodInfo RequireReference = Operation(nameof(CheckTopReference));
        private static readonly MethodInfo DivideInteger = Operation(nameof(IntegerDivision));

        private readonly int[] _lookup;
        private readonly Block[] _blocks;
        private readonly Action<VirtualMachine, Frame, int> _execute;

        private CompiledBlocks(int[] lookup, Block[] blocks, Action<VirtualMachine, Frame, int> execute)
        {
            _lookup = lookup;
            _blocks = blocks;
            _execute = execute;
        }

        internal static CompiledBlocks Get(ExecutableMethod method)
        {
            if (Volatile.Read(ref method.BasicBlocks) is { } cached) return cached;
            var generated = Compile(method);
            return Interlocked.CompareExchange(ref method.BasicBlocks, generated, null) ?? generated;
        }

        internal bool TryGetBlock(int pc, out Block block)
        {
            if ((uint)pc < (uint)_lookup.Length && _lookup[pc] > 0)
            {
                block = _blocks[_lookup[pc] - 1];
                return true;
            }
            block = default;
            return false;
        }

        internal void Run(VirtualMachine vm, Frame frame, int index) => _execute(vm, frame, index);

        private static CompiledBlocks Compile(ExecutableMethod method)
        {
            if (!RuntimeFeature.IsDynamicCodeSupported) return Empty;
            var code = method.Instructions;
            var targets = new bool[code.Length];
            for (var pc = 0; pc < code.Length; pc++)
            {
                if (!IsBranch(code[pc].OpCode) && code[pc].OpCode != OpCode.Leave) continue;
                var target = (long)pc + 1 + code[pc].Operand;
                if (target < 0 || target >= code.Length) return Empty;
                targets[(int)target] = true;
            }
            foreach (var clause in method.ExceptionClauses)
            {
                if ((uint)clause.HandlerOffset < (uint)targets.Length) targets[clause.HandlerOffset] = true;
            }

            var blocks = new List<Block>();
            var lookup = new int[code.Length];
            for (var pc = 0; pc < code.Length;)
            {
                var start = pc;
                var line = 0;
                var column = 0;
                while (pc < code.Length && (pc == start || !targets[pc]) && pc - start < 64 && CanEmit(code[pc].OpCode))
                {
                    var instruction = code[pc++];
                    if (instruction.SourceLine > 0)
                    {
                        line = instruction.SourceLine;
                        column = instruction.SourceColumn;
                    }
                    if (IsBranch(instruction.OpCode)) break;
                }

                var length = pc - start;
                var tail = pc < code.Length && !targets[pc] && length > 0 && !IsBranch(code[pc - 1].OpCode) && IsTail(code[pc].OpCode)
                    ? code[pc++] : (Instruction?)null;
                if (length >= 2 || tail is not null)
                {
                    lookup[start] = blocks.Count + 1;
                    blocks.Add(new Block(blocks.Count, start, length, line, column, tail));
                }
                if (pc == start) pc++;
            }

            if (blocks.Count == 0) return Empty;
            var generated = new DynamicMethod(method.Name + "$blocks", typeof(void),
                [typeof(VirtualMachine), typeof(Frame), typeof(int)], typeof(VirtualMachine).Module);
            var il = generated.GetILGenerator();
            var integer = il.DeclareLocal(typeof(int));
            var floating = il.DeclareLocal(typeof(double));
            var labels = blocks.Select(_ => il.DefineLabel()).ToArray();
            il.Emit(Cil.Ldarg_2);
            il.Emit(Cil.Switch, labels);
            il.Emit(Cil.Ret);
            foreach (var block in blocks)
            {
                il.MarkLabel(labels[block.Index]);
                var end = block.Start + block.Length;
                for (var pc = block.Start; pc < end; pc++) EmitInstruction(il, integer, floating, code[pc], pc);
                il.Emit(Cil.Ret);
            }
            return new CompiledBlocks(lookup, blocks.ToArray(), generated.CreateDelegate<Action<VirtualMachine, Frame, int>>());
        }

        private static bool CanEmit(OpCode op) => IsBranch(op) || Arithmetic(op) is not null || op is
            OpCode.Nop or OpCode.LdcI4 or OpCode.LdcChar or OpCode.LdcBool or OpCode.LdcNull or OpCode.LdLoc or OpCode.StLoc or
            OpCode.LdArg or OpCode.StArg or OpCode.LdThis or OpCode.LdFld or OpCode.StFld or OpCode.LdElem or OpCode.StElem or
            OpCode.LdElemField or OpCode.StElemField or OpCode.LdLen or OpCode.Dup or OpCode.Dup2 or OpCode.Pop or
            OpCode.CheckNotNull or OpCode.DivI4 or OpCode.RemI4 or OpCode.NegI4 or OpCode.NegF8 or OpCode.NotI4 or OpCode.Not;

        private static bool IsBranch(OpCode op) => op is OpCode.Br or OpCode.BrTrue or OpCode.BrFalse;
        private static bool IsTail(OpCode op) => op is OpCode.Call or OpCode.CallVirt or OpCode.CallSlot or OpCode.Ret or OpCode.RetVal;

        private static bool IsFloating(OpCode op) => op is OpCode.AddF8 or OpCode.SubF8 or OpCode.MulF8 or OpCode.DivF8 or OpCode.RemF8 or
            OpCode.CeqF8 or OpCode.CneF8 or OpCode.CltF8 or OpCode.CleF8 or OpCode.CgtF8 or OpCode.CgeF8;

        private static bool IsFloatingResult(OpCode op) => op is OpCode.AddF8 or OpCode.SubF8 or OpCode.MulF8 or OpCode.DivF8 or OpCode.RemF8;

        private static bool Invert(OpCode op) => op is OpCode.CneI4 or OpCode.CleI4 or OpCode.CgeI4 or OpCode.CneF8 or OpCode.CleF8 or OpCode.CgeF8;

        private static System.Reflection.Emit.OpCode? Arithmetic(OpCode op) => op switch
        {
            OpCode.AddI4 or OpCode.AddF8 => Cil.Add,
            OpCode.SubI4 or OpCode.SubF8 => Cil.Sub,
            OpCode.MulI4 or OpCode.MulF8 => Cil.Mul,
            OpCode.DivF8 => Cil.Div,
            OpCode.RemF8 => Cil.Rem,
            OpCode.AndI4 => Cil.And,
            OpCode.OrI4 => Cil.Or,
            OpCode.XorI4 => Cil.Xor,
            OpCode.ShlI4 => Cil.Shl,
            OpCode.ShrI4 => Cil.Shr,
            OpCode.CeqI4 or OpCode.CneI4 or OpCode.CeqF8 or OpCode.CneF8 => Cil.Ceq,
            OpCode.CltI4 or OpCode.CgeI4 or OpCode.CltF8 => Cil.Clt,
            OpCode.CgtI4 or OpCode.CleI4 or OpCode.CgtF8 => Cil.Cgt,
            OpCode.CleF8 => Cil.Cgt_Un,
            OpCode.CgeF8 => Cil.Clt_Un,
            _ => null,
        };

        private static void EmitInstruction(ILGenerator il, LocalBuilder integer, LocalBuilder floating, Instruction instruction, int pc)
        {
            var op = instruction.OpCode;
            var operand = instruction.Operand;
            SetPc(il, pc + 1);
            if (Arithmetic(op) is { } arithmetic)
            {
                var real = IsFloating(op);
                var pop = real ? PopFloating : PopInteger;
                var right = real ? floating : integer;
                EmitVmCall(il, pop);
                il.Emit(Cil.Stloc, right);
                il.Emit(Cil.Ldarg_0);
                EmitVmCall(il, pop);
                il.Emit(Cil.Ldloc, right);
                if (op is OpCode.ShlI4 or OpCode.ShrI4)
                {
                    il.Emit(Cil.Ldc_I4, 31);
                    il.Emit(Cil.And);
                }
                il.Emit(arithmetic);
                if (Invert(op)) EmitBooleanNot(il);
                if (IsFloatingResult(op)) il.EmitCall(Cil.Call, PushFloating, null);
                else PushInt(il, isReference: false);
                return;
            }

            switch (op)
            {
                case OpCode.Nop: return;
                case OpCode.Br:
                    SetPc(il, pc + 1 + operand);
                    return;
                case OpCode.BrTrue or OpCode.BrFalse:
                    var skip = il.DefineLabel();
                    EmitVmCall(il, PopInteger);
                    il.Emit(op == OpCode.BrTrue ? Cil.Brfalse : Cil.Brtrue, skip);
                    SetPc(il, pc + 1 + operand);
                    il.MarkLabel(skip);
                    return;
                case OpCode.LdcI4 or OpCode.LdcChar or OpCode.LdcBool or OpCode.LdcNull:
                    il.Emit(Cil.Ldarg_0);
                    il.Emit(Cil.Ldc_I4, op == OpCode.LdcNull ? 0 : op == OpCode.LdcBool ? (operand == 0 ? 0 : 1) : operand);
                    PushInt(il, isReference: op == OpCode.LdcNull);
                    return;
                case OpCode.LdLoc or OpCode.StLoc or OpCode.LdArg or OpCode.StArg or OpCode.LdThis:
                    il.Emit(Cil.Ldarg_0);
                    il.Emit(Cil.Ldarg_1);
                    il.Emit(Cil.Ldc_I4, op == OpCode.LdThis ? 0 : operand);
                    il.Emit(Cil.Call, op is OpCode.StLoc or OpCode.StArg ? StoreLocalSlots : LoadLocalSlots);
                    return;
                case OpCode.LdFld or OpCode.StFld:
                    EmitVmCall(il, op == OpCode.LdFld ? LoadFieldSlots : StoreFieldSlots, operand);
                    return;
                case OpCode.LdElem or OpCode.StElem or OpCode.LdElemField or OpCode.StElemField:
                    var field = op is OpCode.LdElemField or OpCode.StElemField;
                    EmitVmCall(il, op is OpCode.LdElem or OpCode.LdElemField ? LoadElementSlots : StoreElement,
                        field ? operand & 0xFFFF : 0, Math.Max(1, field ? (operand >> 16) & 0xFF : operand));
                    return;
                case OpCode.LdLen:
                    EmitVmCall(il, ReadLength);
                    return;
                case OpCode.CheckNotNull:
                    EmitVmCall(il, RequireReference);
                    return;
                case OpCode.Dup or OpCode.Dup2:
                    EmitVmCall(il, CopyTop, op == OpCode.Dup2 ? 2 : operand);
                    return;
                case OpCode.Pop:
                    EmitVmCall(il, DropTop, operand);
                    return;
                case OpCode.DivI4 or OpCode.RemI4:
                    EmitVmCall(il, DivideInteger, op == OpCode.RemI4 ? 1 : 0);
                    return;
                case OpCode.NegI4 or OpCode.NotI4 or OpCode.Not or OpCode.NegF8:
                    il.Emit(Cil.Ldarg_0);
                    EmitVmCall(il, op == OpCode.NegF8 ? PopFloating : PopInteger);
                    if (op == OpCode.Not) EmitBooleanNot(il);
                    else il.Emit(op == OpCode.NotI4 ? Cil.Not : Cil.Neg);
                    if (op == OpCode.NegF8) il.EmitCall(Cil.Call, PushFloating, null);
                    else PushInt(il, isReference: false);
                    return;
                default:
                    throw new InvalidOperationException("Unsupported compiled instruction: " + op);
            }
        }

        private static void SetPc(ILGenerator il, int pc)
        {
            il.Emit(Cil.Ldarg_1);
            il.Emit(Cil.Ldc_I4, pc);
            il.Emit(Cil.Stfld, ProgramCounter);
        }

        private static void EmitBooleanNot(ILGenerator il)
        {
            il.Emit(Cil.Ldc_I4_0);
            il.Emit(Cil.Ceq);
        }

        private static void PushInt(ILGenerator il, bool isReference)
        {
            il.Emit(isReference ? Cil.Ldc_I4_1 : Cil.Ldc_I4_0);
            il.Emit(Cil.Call, PushInteger);
        }

        private static void EmitVmCall(ILGenerator il, MethodInfo method, params int[] arguments)
        {
            il.Emit(Cil.Ldarg_0);
            foreach (var argument in arguments) il.Emit(Cil.Ldc_I4, argument);
            il.Emit(Cil.Call, method);
        }

        private static MethodInfo Operation(string name) => typeof(VirtualMachine).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    }
}
