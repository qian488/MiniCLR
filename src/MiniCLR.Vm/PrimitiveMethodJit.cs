using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MiniCLR.Core.Bytecode;
using OpCode = MiniCLR.Core.Bytecode.OpCode;
using Cil = System.Reflection.Emit.OpCodes;

namespace MiniCLR.Vm;

/// <summary>编译纯标量方法，验证每个分支汇合处的值类型与槽宽。</summary>
internal sealed class PrimitiveMethodJit
{
    private delegate long Entry(int[] stack, int start, double[] constants, out long instructions, out int peak);
    private enum ValueKind : byte { Int, Double }
    internal sealed record CacheEntry(PrimitiveMethodJit? Method);
    private static readonly MethodInfo DecodeBits = typeof(PrimitiveMethodJit).GetMethod(nameof(Decode), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ConvertToInt = typeof(PrimitiveMethodJit).GetMethod(nameof(ToInt), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo Power = typeof(Math).GetMethod(nameof(Math.Pow), [typeof(double), typeof(double)])!;
    private static readonly MethodInfo EncodeBits = typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits), [typeof(double)])!;
    private readonly Entry _execute;

    private PrimitiveMethodJit(Entry execute, int peak, int lastConstantIndex)
    {
        _execute = execute;
        EvaluationSlots = peak;
        LastConstantIndex = lastConstantIndex;
    }

    internal int EvaluationSlots { get; }
    internal int LastConstantIndex { get; }

    internal long Execute(int[] stack, int start, double[] constants, out long instructions, out int peak) =>
        _execute(stack, start, constants, out instructions, out peak);

    internal static PrimitiveMethodJit? Get(ExecutableMethod method)
    {
        if (Volatile.Read(ref method.ScalarCode) is { } cached) return cached.Method;
        var generated = new CacheEntry(Compile(method));
        return (Interlocked.CompareExchange(ref method.ScalarCode, generated, null) ?? generated).Method;
    }

    private static ValueKind? Scalar(string name) => name switch
    {
        "int" or "bool" or "char" => ValueKind.Int,
        "float" => ValueKind.Double,
        _ => null,
    };

    private static int Width(ValueKind kind) => kind == ValueKind.Double ? 2 : 1;

    private static PrimitiveMethodJit? Compile(ExecutableMethod method)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !method.IsStatic || method.AsyncTaskTypeIndex >= 0 ||
            Scalar(method.ReturnTypeName) is not { } returnKind || Width(returnKind) != method.ReturnSlotCount ||
            method.ExceptionClauses.Length != 0 || method.ReferenceSlots.Count != 0 ||
            method.ParameterSlotCounts.Length != method.ParameterTypeNames.Length)
            return null;

        var frameSize = method.TotalArgumentSlots + method.LocalSlotCount;
        if (frameSize is < 0 or > ushort.MaxValue - 2 || method.Instructions.Length == 0) return null;
        var locals = new ValueKind?[frameSize];
        var tail = new bool[frameSize];
        var parameterSlot = 0;
        for (var i = 0; i < method.ParameterSlotCounts.Length; i++)
        {
            if (Scalar(method.ParameterTypeNames[i]) is not { } kind || Width(kind) != method.ParameterSlotCounts[i] ||
                !DefineLocal(parameterSlot, kind)) return null;
            parameterSlot += Width(kind);
        }

        var code = method.Instructions;
        var states = new ValueKind[]?[code.Length];
        var blocks = new bool[code.Length];
        var pending = new Queue<int>();
        states[0] = [];
        blocks[0] = true;
        pending.Enqueue(0);
        var peak = 0;
        var lastConstantIndex = -1;

        while (pending.TryDequeue(out var pc))
        {
            var values = new List<ValueKind>(states[pc]!);
            var instruction = code[pc];
            var op = instruction.OpCode;
            var slot = instruction.Operand & 0xffff;
            var width = Math.Max(1, (instruction.Operand >> 16) & 0xff);
            switch (op)
            {
                case OpCode.Nop: break;
                case OpCode.LdcI4 or OpCode.LdcChar or OpCode.LdcBool: values.Add(ValueKind.Int);
                break;
                case OpCode.LdcR8:
                    if (instruction.Operand < 0) return null;
                    lastConstantIndex = Math.Max(lastConstantIndex, instruction.Operand);
                    values.Add(ValueKind.Double);
                    break;
                case OpCode.LdLoc or OpCode.StLoc when width is 1 or 2:
                    var kind = width == 1 ? ValueKind.Int : ValueKind.Double;
                    if (!DefineLocal(slot, kind)) return null;
                    if (op == OpCode.LdLoc) values.Add(kind);
                    else if (!Pop(kind)) return null;
                    break;
                case OpCode.Dup:
                    if (values.Count == 0 || Width(values[^1]) != instruction.Operand) return null;
                    values.Add(values[^1]);
                    break;
                case OpCode.Pop:
                    if (values.Count == 0 || Width(values[^1]) != instruction.Operand) return null;
                    values.RemoveAt(values.Count - 1);
                    break;
                case OpCode.NegI4 or OpCode.NotI4 or OpCode.Not:
                    if (!Unary(ValueKind.Int, ValueKind.Int)) return null;
                    break;
                case OpCode.NegF8:
                    if (!Unary(ValueKind.Double, ValueKind.Double)) return null;
                    break;
                case OpCode.ConvI4F8:
                    if (!Unary(ValueKind.Int, ValueKind.Double)) return null;
                    break;
                case OpCode.ConvF8I4:
                    if (!Unary(ValueKind.Double, ValueKind.Int)) return null;
                    break;
                case OpCode.AddI4 or OpCode.SubI4 or OpCode.MulI4 or OpCode.AndI4 or OpCode.OrI4 or OpCode.XorI4 or
                     OpCode.ShlI4 or OpCode.ShrI4 or OpCode.CeqI4 or OpCode.CneI4 or OpCode.CltI4 or OpCode.CleI4 or OpCode.CgtI4 or OpCode.CgeI4:
                    if (!Binary(ValueKind.Int, ValueKind.Int)) return null;
                    break;
                case OpCode.AddF8 or OpCode.SubF8 or OpCode.MulF8 or OpCode.DivF8 or OpCode.RemF8 or OpCode.PowF8:
                    if (!Binary(ValueKind.Double, ValueKind.Double)) return null;
                    break;
                case OpCode.CeqF8 or OpCode.CneF8 or OpCode.CltF8 or OpCode.CleF8 or OpCode.CgtF8 or OpCode.CgeF8:
                    if (!Binary(ValueKind.Double, ValueKind.Int)) return null;
                    break;
                case OpCode.BrFalse or OpCode.BrTrue:
                    if (!Pop(ValueKind.Int)) return null;
                    break;
                case OpCode.Br: break;
                case OpCode.RetVal:
                    if (values.Count != 1 || !Pop(returnKind)) return null;
                    if (pc + 1 < code.Length) blocks[pc + 1] = true;
                    continue;
                default: return null;
            }

            peak = Math.Max(peak, values.Sum(Width));
            if (op is OpCode.Br or OpCode.BrFalse or OpCode.BrTrue)
            {
                var target = (long)pc + 1 + instruction.Operand;
                if (target < 0 || target >= code.Length || !Visit((int)target, values)) return null;
                blocks[(int)target] = true;
                if (pc + 1 < code.Length) blocks[pc + 1] = true;
            }
            if (op != OpCode.Br && !Visit(pc + 1, values)) return null;

            bool Pop(ValueKind expected)
            {
                if (values.Count == 0 || values[^1] != expected) return false;
                values.RemoveAt(values.Count - 1);
                return true;
            }
            bool Unary(ValueKind operand, ValueKind result)
            {
                if (!Pop(operand)) return false;
                values.Add(result);
                return true;
            }
            bool Binary(ValueKind operand, ValueKind result) => Pop(operand) && Unary(operand, result);
        }

        var generated = new DynamicMethod(method.Name, typeof(long),
            [typeof(int[]), typeof(int), typeof(double[]), typeof(long).MakeByRefType(), typeof(int).MakeByRefType()], typeof(PrimitiveMethodJit).Module);
        var il = generated.GetILGenerator();
        var storage = new LocalBuilder?[frameSize];
        for (var i = 0; i < frameSize; i++)
        {
            if (locals[i] is not { } kind) continue;
            storage[i] = il.DeclareLocal(kind == ValueKind.Int ? typeof(int) : typeof(double));
            if (i >= parameterSlot) continue;
            LoadArgument(i);
            if (kind == ValueKind.Double)
            {
                LoadArgument(i + 1);
                il.Emit(Cil.Call, DecodeBits);
            }
            il.Emit(Cil.Stloc, storage[i]!);
        }

        var count = il.DeclareLocal(typeof(long));
        var observedPeak = il.DeclareLocal(typeof(int));
        var labels = new Label[code.Length];
        for (var pc = 0; pc < code.Length; pc++) if (blocks[pc] && states[pc] is not null) labels[pc] = il.DefineLabel();
        for (var pc = 0; pc < code.Length; pc++)
        {
            if (states[pc] is null) continue;
            if (blocks[pc])
            {
                il.MarkLabel(labels[pc]);
                var end = pc + 1;
                var blockPeak = states[pc]!.Sum(Width);
                while (end < code.Length && states[end] is not null && !blocks[end])
                {
                    blockPeak = Math.Max(blockPeak, states[end]!.Sum(Width));
                    end++;
                }
                EmitCounters(il, count, observedPeak, end - pc, blockPeak);
            }

            var instruction = code[pc];
            switch (instruction.OpCode)
            {
                case OpCode.LdcI4 or OpCode.LdcChar: il.Emit(Cil.Ldc_I4, instruction.Operand);
                break;
                case OpCode.LdcBool: il.Emit(Cil.Ldc_I4, instruction.Operand == 0 ? 0 : 1);
                break;
                case OpCode.LdcR8:
                    il.Emit(Cil.Ldarg_2);
                    il.Emit(Cil.Ldc_I4, instruction.Operand);
                    il.Emit(Cil.Ldelem_R8);
                    break;
                case OpCode.LdLoc: il.Emit(Cil.Ldloc, storage[instruction.Operand & 0xffff]!);
                break;
                case OpCode.StLoc: il.Emit(Cil.Stloc, storage[instruction.Operand & 0xffff]!);
                break;
                case OpCode.CneI4 or OpCode.CneF8: il.Emit(Cil.Ceq);
                EmitNot(il);
                break;
                case OpCode.CleI4: il.Emit(Cil.Cgt);
                EmitNot(il);
                break;
                case OpCode.CgeI4: il.Emit(Cil.Clt);
                EmitNot(il);
                break;
                case OpCode.CleF8: il.Emit(Cil.Cgt_Un);
                EmitNot(il);
                break;
                case OpCode.CgeF8: il.Emit(Cil.Clt_Un);
                EmitNot(il);
                break;
                case OpCode.Not: EmitNot(il);
                break;
                case OpCode.ConvF8I4:
                    il.Emit(Cil.Call, ConvertToInt);
                    break;
                case OpCode.PowF8:
                    il.Emit(Cil.Call, Power);
                    break;
                case OpCode.Br or OpCode.BrFalse or OpCode.BrTrue:
                    il.Emit(instruction.OpCode switch { OpCode.Br => Cil.Br, OpCode.BrFalse => Cil.Brfalse, _ => Cil.Brtrue }, labels[pc + 1 + instruction.Operand]);
                    break;
                case OpCode.RetVal:
                    il.Emit(Cil.Ldarg_3);
                    il.Emit(Cil.Ldloc, count);
                    il.Emit(Cil.Stind_I8);
                    il.Emit(Cil.Ldarg_S, (byte)4);
                    il.Emit(Cil.Ldloc, observedPeak);
                    il.Emit(Cil.Stind_I4);
                    if (returnKind == ValueKind.Double)
                        il.Emit(Cil.Call, EncodeBits);
                    else il.Emit(Cil.Conv_I8);
                    il.Emit(Cil.Ret);
                    break;
                default:
                    il.Emit(instruction.OpCode switch
                    {
                        OpCode.Nop => Cil.Nop, OpCode.Dup => Cil.Dup, OpCode.Pop => Cil.Pop,
                        OpCode.NegI4 or OpCode.NegF8 => Cil.Neg, OpCode.NotI4 => Cil.Not,
                        OpCode.AddI4 or OpCode.AddF8 => Cil.Add, OpCode.SubI4 or OpCode.SubF8 => Cil.Sub,
                        OpCode.MulI4 or OpCode.MulF8 => Cil.Mul, OpCode.DivF8 => Cil.Div, OpCode.RemF8 => Cil.Rem,
                        OpCode.AndI4 => Cil.And, OpCode.OrI4 => Cil.Or, OpCode.XorI4 => Cil.Xor,
                        OpCode.ShlI4 => Cil.Shl, OpCode.ShrI4 => Cil.Shr, OpCode.ConvI4F8 => Cil.Conv_R8,
                        OpCode.CeqI4 or OpCode.CeqF8 => Cil.Ceq, OpCode.CltI4 or OpCode.CltF8 => Cil.Clt,
                        OpCode.CgtI4 or OpCode.CgtF8 => Cil.Cgt,
                        _ => throw new InvalidOperationException("Unsupported scalar instruction."),
                    });
                    break;
            }
        }
        return new PrimitiveMethodJit(generated.CreateDelegate<Entry>(), peak, lastConstantIndex);

        bool DefineLocal(int slot, ValueKind kind)
        {
            if (slot < 0 || slot + Width(kind) > frameSize || tail[slot] || locals[slot] is { } known && known != kind) return false;
            if (kind == ValueKind.Double)
            {
                if (locals[slot + 1] is not null) return false;
                tail[slot + 1] = true;
            }
            locals[slot] = kind;
            return true;
        }

        bool Visit(int pc, List<ValueKind> values)
        {
            if (pc >= code.Length) return false;
            if (states[pc] is { } previous) return previous.SequenceEqual(values);
            states[pc] = values.ToArray();
            pending.Enqueue(pc);
            return true;
        }

        void LoadArgument(int slot)
        {
            il.Emit(Cil.Ldarg_0);
            il.Emit(Cil.Ldarg_1);
            il.Emit(Cil.Ldc_I4, slot);
            il.Emit(Cil.Add);
            il.Emit(Cil.Ldelem_I4);
        }
    }

    private static void EmitCounters(ILGenerator il, LocalBuilder count, LocalBuilder peak, int instructions, int depth)
    {
        il.Emit(Cil.Ldloc, count);
        il.Emit(Cil.Ldc_I8, (long)instructions);
        il.Emit(Cil.Add);
        il.Emit(Cil.Stloc, count);
        var done = il.DefineLabel();
        il.Emit(Cil.Ldloc, peak);
        il.Emit(Cil.Ldc_I4, depth);
        il.Emit(Cil.Bge, done);
        il.Emit(Cil.Ldc_I4, depth);
        il.Emit(Cil.Stloc, peak);
        il.MarkLabel(done);
    }

    private static void EmitNot(ILGenerator il)
    {
        il.Emit(Cil.Ldc_I4_0);
        il.Emit(Cil.Ceq);
    }

    private static double Decode(int low, int high) => BitConverter.Int64BitsToDouble((long)high << 32 | (uint)low);

    private static int ToInt(double value) => double.IsNaN(value) ? 0 : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;
}
