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
            _protectedFinallyDepth++;
            var tryStart = CurrentOffset;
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

            var leave = EmitBranch(OpCode.Leave);
            Patch(exitBranch, leave);
            foreach (var index in loop.BreakPatches) Patch(index, leave);
            foreach (var index in loop.ContinuePatches) Patch(index, conditionTarget);

            _protectedFinallyDepth--;
            var finallyStart = CurrentOffset;
            Emit(OpCode.QueryDispose, cursorSlot);
            Emit(OpCode.LdcNull);
            Push(1);
            Emit(OpCode.StLoc, cursorSlot);
            Pop(1);
            Emit(OpCode.EndFinally);
            _clauses.Add(new ExceptionClause
            {
                Kind = ExceptionClauseKind.Finally,
                Start = tryStart,
                End = finallyStart,
                HandlerOffset = finallyStart,
                HandlerEnd = CurrentOffset,
            });
            Patch(leave, CurrentOffset);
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
