using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>对 out 参数的值槽执行确定赋值检查。</summary>
internal sealed class OutParameterFlow(
    IEnumerable<LocalVariableSymbol> parameters, Action<string, string, SourceSpan> error)
{
    private readonly LocalVariableSymbol[] _parameters = parameters.ToArray();

    private enum Exit { Next, Return, Break, Continue, Throw }

    private sealed class Paths
    {
        private readonly Dictionary<Exit, HashSet<int>> _states = new();

        public HashSet<int>? this[Exit exit] => _states.GetValueOrDefault(exit);

        public void Add(Exit exit, HashSet<int>? state)
        {
            if (state is null) return;
            if (_states.TryGetValue(exit, out var old)) old.IntersectWith(state);
            else _states.Add(exit, new HashSet<int>(state));
        }

        public void Merge(Paths other, Exit? skip = null)
        {
            foreach (var (exit, state) in other._states)
                if (exit != skip) Add(exit, state);
        }

        public IEnumerable<KeyValuePair<Exit, HashSet<int>>> States => _states;
    }

    internal void Validate(BoundBlockStatement body, SourceSpan span)
    {
        var paths = Visit(body, new HashSet<int>());
        paths.Add(Exit.Next, paths[Exit.Return]);
        if (paths[Exit.Next] is not { } assigned) return;
        foreach (var parameter in _parameters)
        {
            if (!HasSlots(assigned, FirstValueSlot(parameter), parameter.Type.SlotCount))
                error(DiagnosticCodes.ControlFlowViolation, "所有正常退出路径都必须给 out 参数 '" + parameter.Name + "' 赋值。", span);
        }
    }

    private Paths Visit(BoundStatement statement, HashSet<int> input)
    {
        var state = new HashSet<int>(input);
        var paths = new Paths();
        switch (statement)
        {
            case BoundBlockStatement block:
                HashSet<int>? next = state;
                foreach (var child in block.Statements)
                {
                    if (next is null) break;
                    var childPaths = Visit(child, next);
                    paths.Merge(childPaths, Exit.Next);
                    next = childPaths[Exit.Next];
                }
                paths.Add(Exit.Next, next);
                return paths;

            case BoundVariableDeclaration declaration:
                VisitExpression(declaration.Initializer, state);
                break;
            case BoundExpressionStatement expression:
                VisitExpression(expression.Expression, state);
                break;
            case BoundIfStatement branch:
                var (whenTrue, whenFalse) = VisitCondition(branch.Condition, state);
                if (whenTrue is not null) paths.Merge(Visit(branch.Then, whenTrue));
                if (whenFalse is not null)
                {
                    if (branch.Else is { } otherwise) paths.Merge(Visit(otherwise, whenFalse));
                    else paths.Add(Exit.Next, whenFalse);
                }
                return paths;
            case BoundWhileStatement loop:
                return VisitLoop(loop.Condition, loop.Body, increment: null, state);
            case BoundForStatement loop:
                if (loop.Initializer is not { } initializer) return VisitLoop(loop.Condition, loop.Body, loop.Increment, state);
                var initial = Visit(initializer, state);
                paths.Merge(initial, Exit.Next);
                if (initial[Exit.Next] is { } entry) paths.Merge(VisitLoop(loop.Condition, loop.Body, loop.Increment, entry));
                return paths;
            case BoundForeachStatement loop:
                VisitExpression(loop.Iterable, state);
                var body = Visit(loop.Body, state);
                paths.Add(Exit.Return, body[Exit.Return]);
                paths.Add(Exit.Throw, body[Exit.Throw]);
                break;
            case BoundReturnStatement returned:
                VisitExpression(returned.Expression, state);
                paths.Add(Exit.Return, state);
                return paths;
            case BoundThrowStatement thrown:
                VisitExpression(thrown.Expression, state);
                paths.Add(Exit.Throw, state);
                return paths;
            case BoundBreakStatement:
                paths.Add(Exit.Break, state);
                return paths;
            case BoundContinueStatement:
                paths.Add(Exit.Continue, state);
                return paths;
            case BoundTryStatement attempt:
                var attempted = Visit(attempt.TryBlock, state);
                if (attempt.CatchBlock is { } handler)
                {
                    paths.Merge(attempted, Exit.Throw);
                    // 任意可能抛出的求值都可能在 try 中的赋值完成前进入 catch。
                    paths.Merge(Visit(handler, state));
                }
                else paths = attempted;
                if (attempt.FinallyBlock is not { } cleanup) return paths;
                var cleaned = new Paths();
                paths.Add(Exit.Throw, state);
                foreach (var (exit, value) in paths.States)
                {
                    var completion = Visit(cleanup, value);
                    cleaned.Merge(completion, Exit.Next);
                    cleaned.Add(exit, completion[Exit.Next]);
                }
                return cleaned;
            case BoundSwitchStatement selection:
                VisitExpression(selection.Value, state);
                foreach (var section in selection.Sections)
                {
                    var result = Visit(section.Body, state);
                    paths.Merge(result, Exit.Break);
                    paths.Add(Exit.Next, result[Exit.Break]);
                }
                if (!selection.Sections.Any(section => section.IsDefault)) paths.Add(Exit.Next, state);
                return paths;
        }
        paths.Add(Exit.Next, state);
        return paths;
    }

    private Paths VisitLoop(BoundExpression? condition, BoundStatement body, BoundExpression? increment, HashSet<int> state)
    {
        var (whenTrue, whenFalse) = condition is null ? (state, null) : VisitCondition(condition, state);
        var paths = new Paths();
        paths.Add(Exit.Next, whenFalse);
        if (whenTrue is null) return paths;
        var loop = Visit(body, whenTrue);
        paths.Add(Exit.Next, loop[Exit.Break]);
        paths.Add(Exit.Return, loop[Exit.Return]);
        paths.Add(Exit.Throw, loop[Exit.Throw]);
        loop.Add(Exit.Next, loop[Exit.Continue]);
        if (loop[Exit.Next] is { } continued) VisitExpression(increment, continued);
        return paths;
    }

    private void VisitExpression(BoundExpression? expression, HashSet<int> state)
    {
        if (expression is null) return;
        switch (expression)
        {
            case BoundAssignmentExpression assignment:
                if (!TryOutLocation(assignment.Target, out _, out _)) VisitExpression(assignment.Target, state);
                VisitExpression(assignment.Value, state);
                Assign(assignment.Target, state);
                return;
            case BoundReferenceAssignmentExpression assignment:
                VisitExpression(assignment.Target, state);
                return;
            case BoundCompoundAssignmentExpression assignment:
                VisitExpression(assignment.Target, state);
                VisitExpression(assignment.Value, state);
                Assign(assignment.Target, state);
                return;
            case BoundIncrementExpression increment:
                VisitExpression(increment.Target, state);
                VisitExpression(increment.Value, state);
                Assign(increment.Target, state);
                return;
            case BoundReferenceArgumentExpression reference:
                if (reference.PassingMode != ParameterPassingMode.Out || !TryOutLocation(reference.Target, out _, out _))
                    VisitExpression(reference.Target, state);
                return;
            case BoundCallExpression call:
                VisitExpression(call.Receiver, state);
                VisitArguments(call.Arguments, state);
                return;
            case BoundDelegateCallExpression call:
                VisitExpression(call.Delegate, state);
                VisitArguments(call.Arguments, state);
                return;
            case BoundNewObjectExpression creation:
                VisitArguments(creation.Arguments, state);
                foreach (var initializer in creation.Initializers) VisitExpression(initializer.Value, state);
                return;
            case BoundNewStructExpression creation:
                VisitArguments(creation.Arguments, state);
                foreach (var initializer in creation.Initializers) VisitExpression(initializer.Value, state);
                return;
            case BoundNewArrayExpression array:
                VisitExpression(array.Length, state);
                VisitValues(array.Initializers, state);
                return;
            case BoundArrayIndexExpression item:
                VisitExpression(item.Array, state);
                VisitExpression(item.Index, state);
                return;
            case BoundArrayLengthExpression length:
                VisitExpression(length.Array, state);
                return;
            case BoundParamsArrayExpression array:
                VisitValues(array.Elements, state);
                return;
            case BoundConditionalExpression conditional:
                var (whenTrue, whenFalse) = VisitCondition(conditional.Condition, state);
                if (whenTrue is not null) VisitExpression(conditional.WhenTrue, whenTrue);
                if (whenFalse is not null) VisitExpression(conditional.WhenFalse, whenFalse);
                ReplaceState(state, IntersectPaths(whenTrue, whenFalse));
                return;
            case BoundBinaryExpression binary:
                if (binary.Operator.Kind is BinaryKind.LogicalOr or BinaryKind.LogicalAnd)
                {
                    var (succeeded, failed) = VisitCondition(binary, state);
                    ReplaceState(state, IntersectPaths(succeeded, failed));
                    return;
                }
                VisitExpression(binary.Left, state);
                VisitExpression(binary.Right, binary.Operator.Kind == BinaryKind.Coalesce ? new HashSet<int>(state) : state);
                return;
            case BoundUnaryExpression unary: VisitExpression(unary.Operand, state); return;
            case BoundConversionExpression conversion: VisitExpression(conversion.Operand, state); return;
            case BoundIsExpression test: VisitExpression(test.Operand, state); return;
            case BoundPrintExpression print: VisitExpression(print.Value, state); return;
            case BoundNewDelegateExpression creation: VisitExpression(creation.Receiver, state); return;
            case BoundFieldReadExpression field: VisitExpression(field.Receiver, state); return;
        }

        if (TryOutLocation(expression, out var parameter, out var slot))
        {
            if (!HasSlots(state, slot, expression.Type.SlotCount))
                error(DiagnosticCodes.ControlFlowViolation, "out 参数 '" + parameter.Name + "' 的值必须先赋值才能读取。", expression.Span);
        }
        else if (expression is BoundStructFieldExpression field) VisitExpression(field.Receiver, state);
    }

    private (HashSet<int>? True, HashSet<int>? False) VisitCondition(BoundExpression expression, HashSet<int> state)
    {
        if (expression is BoundBinaryExpression binary && binary.Operator.Kind is BinaryKind.LogicalAnd or BinaryKind.LogicalOr)
        {
            var (leftTrue, leftFalse) = VisitCondition(binary.Left, state);
            if (binary.Operator.Kind == BinaryKind.LogicalAnd)
            {
                if (leftTrue is null) return (null, leftFalse);
                var (rightTrue, rightFalse) = VisitCondition(binary.Right, leftTrue);
                return (rightTrue, IntersectPaths(leftFalse, rightFalse));
            }

            if (leftFalse is null) return (leftTrue, null);
            var (whenTrue, whenFalse) = VisitCondition(binary.Right, leftFalse);
            return (IntersectPaths(leftTrue, whenTrue), whenFalse);
        }

        var evaluated = new HashSet<int>(state);
        VisitExpression(expression, evaluated);
        return (IsBoolean(expression, false) ? null : evaluated,
            IsBoolean(expression, true) ? null : new HashSet<int>(evaluated));
    }

    private static HashSet<int>? IntersectPaths(HashSet<int>? left, HashSet<int>? right)
    {
        if (left is null) return right;
        if (right is not null) left.IntersectWith(right);
        return left;
    }

    private static void ReplaceState(HashSet<int> state, HashSet<int>? replacement)
    {
        if (replacement is null) return;
        state.Clear();
        state.UnionWith(replacement);
    }

    private void VisitArguments(IReadOnlyList<BoundExpression> arguments, HashSet<int> state)
    {
        VisitValues(arguments, state);
        foreach (var argument in arguments)
            if (argument is BoundReferenceArgumentExpression { PassingMode: ParameterPassingMode.Out } reference)
                Assign(reference.Target, state);
    }

    private void VisitValues(IReadOnlyList<BoundExpression>? expressions, HashSet<int> state)
    {
        if (expressions is null) return;
        foreach (var expression in expressions) VisitExpression(expression, state);
    }

    private static void Assign(BoundExpression target, HashSet<int> state)
    {
        if (!TryOutLocation(target, out _, out var slot)) return;
        for (var i = 0; i < target.Type.SlotCount; i++) state.Add(slot + i);
    }

    private static bool TryOutLocation(BoundExpression expression, out LocalVariableSymbol parameter, out int slot)
    {
        slot = 0;
        while (expression is BoundStructFieldExpression field)
        {
            slot += field.Field.Slot;
            expression = field.Receiver;
        }
        if (expression is BoundLocalReadExpression { Variable.IsOutParameter: true } local)
        {
            parameter = local.Variable;
            // 预留 256 个值槽，避免不同 out 参数的内部字段号相互重叠。
            slot += FirstValueSlot(parameter);
            return true;
        }
        parameter = null!;
        return false;
    }

    private static int FirstValueSlot(LocalVariableSymbol parameter) => parameter.Slot * 256;

    private static bool HasSlots(HashSet<int> assigned, int slot, int count)
    {
        for (var i = 0; i < count; i++)
            if (!assigned.Contains(slot + i)) return false;
        return true;
    }

    private static bool IsBoolean(BoundExpression? expression, bool value) =>
        expression is BoundLiteralExpression { Value: bool constant } && constant == value;
}
