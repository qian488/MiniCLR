using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MiniCLR.Core.Bytecode;
using OpCode = MiniCLR.Core.Bytecode.OpCode;
using Cil = System.Reflection.Emit.OpCodes;

namespace MiniCLR.Vm;

/// <summary>将无副作用的标量字节码翻译为宿主 CLR 方法，由宿主 JIT 生成机器码。</summary>
internal sealed class PrimitiveMethodJit
{
    private delegate int Entry(int[] stack, int start, out long instructions, out int peak);
    private readonly Entry _execute;

    private PrimitiveMethodJit(Entry execute, int evaluationSlots)
    {
        _execute = execute;
        EvaluationSlots = evaluationSlots;
    }

    internal int EvaluationSlots { get; }
    internal int Execute(int[] stack, int start, out long instructions, out int peak) =>
        _execute(stack, start, out instructions, out peak);

    private sealed record CacheEntry(PrimitiveMethodJit? Method);
    private static readonly ConditionalWeakTable<ExecutableMethod, CacheEntry> Cache = new();

    internal static PrimitiveMethodJit? Get(ExecutableMethod method) =>
        Cache.GetValue(method, static target => new CacheEntry(Compile(target))).Method;

    private static PrimitiveMethodJit? Compile(ExecutableMethod method)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !method.IsStatic || method.ReturnSlotCount != 1 ||
            !IsScalar(method.ReturnTypeName) || method.ReferenceSlots.Count != 0 || method.ExceptionClauses.Length != 0 ||
            method.ParameterTypeNames.Length != method.ParameterSlotCounts.Length ||
            method.ParameterTypeNames.Any(name => !IsScalar(name)) || method.ParameterSlotCounts.Any(count => count != 1))
        {
            return null;
        }

        var argumentSlots = method.TotalArgumentSlots;
        var frameSlots = argumentSlots + method.LocalSlotCount;
        var instructions = method.Instructions;
        if (instructions.Length == 0 || argumentSlots < 0 || frameSlots < argumentSlots || frameSlots > ushort.MaxValue - 2)
        {
            return null;
        }

        var depths = new int[instructions.Length];
        Array.Fill(depths, -1);
        var blockStarts = new bool[instructions.Length];
        var pending = new Queue<int>();
        depths[0] = 0;
        blockStarts[0] = true;
        pending.Enqueue(0);
        var peak = 0;
        while (pending.TryDequeue(out var pc))
        {
            var instruction = instructions[pc];
            var depth = depths[pc];
            var slot = instruction.Operand & 0xffff;
            var width = Math.Max(1, (instruction.Operand >> 16) & 0xff);
            switch (instruction.OpCode)
            {
                case OpCode.Nop:
                    break;
                case OpCode.LdcI4:
                case OpCode.LdcBool:
                case OpCode.LdcChar:
                    depth++;
                    break;
                case OpCode.LdLoc when width == 1 && slot < frameSlots:
                    depth++;
                    break;
                case OpCode.StLoc when width == 1 && slot < frameSlots && depth > 0:
                    depth--;
                    break;
                case OpCode.Dup when instruction.Operand == 1 && depth > 0:
                    depth++;
                    break;
                case OpCode.Pop when instruction.Operand == 1 && depth > 0:
                    depth--;
                    break;
                case OpCode.NegI4:
                case OpCode.NotI4:
                case OpCode.Not:
                    if (depth < 1) return null;
                    break;
                case OpCode.AddI4:
                case OpCode.SubI4:
                case OpCode.MulI4:
                case OpCode.AndI4:
                case OpCode.OrI4:
                case OpCode.XorI4:
                case OpCode.ShlI4:
                case OpCode.ShrI4:
                case OpCode.CeqI4:
                case OpCode.CneI4:
                case OpCode.CltI4:
                case OpCode.CleI4:
                case OpCode.CgtI4:
                case OpCode.CgeI4:
                    if (depth < 2) return null;
                    depth--;
                    break;
                case OpCode.BrFalse or OpCode.BrTrue when depth > 0:
                    depth--;
                    break;
                case OpCode.Br:
                    break;
                case OpCode.RetVal when depth == 1:
                    if (pc + 1 < instructions.Length)
                    {
                        blockStarts[pc + 1] = true;
                    }
                    continue;
                default:
                    return null;
            }

            peak = Math.Max(peak, depth);
            var isBranch = instruction.OpCode is OpCode.Br or OpCode.BrTrue or OpCode.BrFalse;
            if (isBranch)
            {
                var target = (long)pc + 1 + instruction.Operand;
                if (target < 0 || target >= instructions.Length || !Visit((int)target, depth))
                {
                    return null;
                }
                blockStarts[(int)target] = true;
                if (pc + 1 < instructions.Length)
                {
                    blockStarts[pc + 1] = true;
                }
            }

            if (instruction.OpCode != OpCode.Br && !Visit(pc + 1, depth))
            {
                return null;
            }
        }

        bool Visit(int pc, int depth)
        {
            if (pc >= instructions.Length) return false;
            if (depths[pc] >= 0) return depths[pc] == depth;
            depths[pc] = depth;
            pending.Enqueue(pc);
            return true;
        }

        var generated = new DynamicMethod(method.Name, typeof(int),
            [typeof(int[]), typeof(int), typeof(long).MakeByRefType(), typeof(int).MakeByRefType()], typeof(PrimitiveMethodJit).Module);
        var il = generated.GetILGenerator();
        var locals = new LocalBuilder[frameSlots];
        for (var i = 0; i < locals.Length; i++)
        {
            locals[i] = il.DeclareLocal(typeof(int));
            if (i < argumentSlots)
            {
                il.Emit(Cil.Ldarg_0);
                il.Emit(Cil.Ldarg_1);
                il.Emit(Cil.Ldc_I4, i);
                il.Emit(Cil.Add);
                il.Emit(Cil.Ldelem_I4);
                il.Emit(Cil.Stloc, locals[i]);
            }
        }

        var instructionCount = il.DeclareLocal(typeof(long));
        var evaluationPeak = il.DeclareLocal(typeof(int));
        var labels = new Label[instructions.Length];
        for (var pc = 0; pc < instructions.Length; pc++)
        {
            if (blockStarts[pc] && depths[pc] >= 0) labels[pc] = il.DefineLabel();
        }

        for (var pc = 0; pc < instructions.Length; pc++)
        {
            if (depths[pc] < 0) continue;
            if (blockStarts[pc])
            {
                il.MarkLabel(labels[pc]);
                var end = pc + 1;
                var blockPeak = depths[pc];
                while (end < instructions.Length && depths[end] >= 0 && !blockStarts[end])
                {
                    blockPeak = Math.Max(blockPeak, depths[end]);
                    end++;
                }
                EmitBlockCounters(il, instructionCount, evaluationPeak, end - pc, blockPeak);
            }

            var instruction = instructions[pc];
            switch (instruction.OpCode)
            {
                case OpCode.LdcI4:
                case OpCode.LdcChar:
                    il.Emit(Cil.Ldc_I4, instruction.Operand);
                    break;
                case OpCode.LdcBool:
                    il.Emit(Cil.Ldc_I4, instruction.Operand == 0 ? 0 : 1);
                    break;
                case OpCode.LdLoc:
                    il.Emit(Cil.Ldloc, locals[instruction.Operand & 0xffff]);
                    break;
                case OpCode.StLoc:
                    il.Emit(Cil.Stloc, locals[instruction.Operand & 0xffff]);
                    break;
                case OpCode.CneI4:
                    il.Emit(Cil.Ceq);
                    EmitNot(il);
                    break;
                case OpCode.CleI4:
                    il.Emit(Cil.Cgt);
                    EmitNot(il);
                    break;
                case OpCode.CgeI4:
                    il.Emit(Cil.Clt);
                    EmitNot(il);
                    break;
                case OpCode.Not:
                    EmitNot(il);
                    break;
                case OpCode.Br:
                case OpCode.BrFalse:
                case OpCode.BrTrue:
                    il.Emit(instruction.OpCode switch
                    {
                        OpCode.Br => Cil.Br,
                        OpCode.BrFalse => Cil.Brfalse,
                        _ => Cil.Brtrue,
                    }, labels[pc + 1 + instruction.Operand]);
                    break;
                case OpCode.RetVal:
                    il.Emit(Cil.Ldarg_2);
                    il.Emit(Cil.Ldloc, instructionCount);
                    il.Emit(Cil.Stind_I8);
                    il.Emit(Cil.Ldarg_3);
                    il.Emit(Cil.Ldloc, evaluationPeak);
                    il.Emit(Cil.Stind_I4);
                    il.Emit(Cil.Ret);
                    break;
                default:
                    il.Emit(instruction.OpCode switch
                    {
                        OpCode.Nop => Cil.Nop,
                        OpCode.Dup => Cil.Dup,
                        OpCode.Pop => Cil.Pop,
                        OpCode.NegI4 => Cil.Neg,
                        OpCode.NotI4 => Cil.Not,
                        OpCode.AddI4 => Cil.Add,
                        OpCode.SubI4 => Cil.Sub,
                        OpCode.MulI4 => Cil.Mul,
                        OpCode.AndI4 => Cil.And,
                        OpCode.OrI4 => Cil.Or,
                        OpCode.XorI4 => Cil.Xor,
                        OpCode.ShlI4 => Cil.Shl,
                        OpCode.ShrI4 => Cil.Shr,
                        OpCode.CeqI4 => Cil.Ceq,
                        OpCode.CltI4 => Cil.Clt,
                        OpCode.CgtI4 => Cil.Cgt,
                        _ => throw new InvalidOperationException("Unsupported JIT instruction"),
                    });
                    break;
            }
        }

        return new PrimitiveMethodJit(generated.CreateDelegate<Entry>(), peak);
    }

    private static void EmitBlockCounters(ILGenerator il, LocalBuilder instructionCount, LocalBuilder evaluationPeak,
        int length, int peak)
    {
        il.Emit(Cil.Ldloc, instructionCount);
        il.Emit(Cil.Ldc_I8, (long)length);
        il.Emit(Cil.Add);
        il.Emit(Cil.Stloc, instructionCount);

        var done = il.DefineLabel();
        il.Emit(Cil.Ldloc, evaluationPeak);
        il.Emit(Cil.Ldc_I4, peak);
        il.Emit(Cil.Bge, done);
        il.Emit(Cil.Ldc_I4, peak);
        il.Emit(Cil.Stloc, evaluationPeak);
        il.MarkLabel(done);
    }

    private static bool IsScalar(string name) => name is "int" or "bool" or "char";

    private static void EmitNot(ILGenerator il)
    {
        il.Emit(Cil.Ldc_I4_0);
        il.Emit(Cil.Ceq);
    }
}
