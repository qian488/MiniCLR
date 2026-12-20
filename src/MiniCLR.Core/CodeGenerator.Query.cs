using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Core;

internal sealed partial class CodeGenerator
{
    private sealed partial class MethodEmitter
    {
        private void EmitQueryForeach(BoundForeachStatement statement)
        {
            var cursorSlot = AllocateTemp(1, _owner.Compilation.ObjectType.Type);
            EmitExpression(statement.QueryProducer!);
            Emit(OpCode.NewQueryCursor);
            Emit(OpCode.StLoc, cursorSlot);
            Pop(1);
            var conditionTarget = CurrentOffset;
            Emit(OpCode.QueryMoveNext, cursorSlot);
            Push(1);
            var exitBranch = EmitBranch(OpCode.BrFalse);
            Pop(1);

            var raw = statement.RawElement ?? statement.Variable;
            Emit(OpCode.QueryCurrent, cursorSlot);
            Push(raw.Type.SlotCount);
            StoreForeachElement(statement);

            var loop = new LoopState(_protectedFinallyDepth);
            _loops.Push(loop);
            _breakScopes.Push(loop);
            EmitStatement(statement.Body);
            _loops.Pop();
            _breakScopes.Pop();
            Patch(EmitBranch(OpCode.Br), conditionTarget);

            var exitTarget = CurrentOffset;
            Patch(exitBranch, exitTarget);
            foreach (var index in loop.BreakPatches) Patch(index, exitTarget);
            foreach (var index in loop.ContinuePatches) Patch(index, conditionTarget);

            Emit(OpCode.LdcNull);
            Push(1);
            Emit(OpCode.StLoc, cursorSlot);
            Pop(1);
        }

        private void StoreForeachElement(BoundForeachStatement statement)
        {
            if (statement.RawElement is { } raw)
            {
                Emit(OpCode.StLoc, PackSlotWidth(raw.Slot, raw.Type.SlotCount));
                Pop(raw.Type.SlotCount);
                EmitExpression(statement.ConvertedElement!);
            }

            Emit(OpCode.StLoc, PackSlotWidth(statement.Variable.Slot, statement.Variable.Type.SlotCount));
            Pop(statement.Variable.Type.SlotCount);
            EmitCapturedCellInitialization(statement.Variable);
        }
    }
}
