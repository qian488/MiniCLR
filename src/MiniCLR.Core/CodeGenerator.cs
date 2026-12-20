using MiniCLR.Core.Ast;
using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Core;

/// <summary>
/// 字节码生成器：把语义分析的绑定树翻译成栈机器指令。
///
/// 设计约定：
///  - 栈式求值：表达式从操作数栈取操作数、把结果放回操作数栈；
///  - 平台能力（print、字符串格式化、断言、运行时异常）展开为对编译器生成的辅助方法的普通调用；
///  - 数据（方法索引、类型索引、虚方法槽位、转换种类、跳转目标）集中放在 <see cref="Instruction.Operand"/> 中，
///    虚拟机按操作码解释该操作数，指令流是一条「单指令流 + 旁路数据」的规则序列；
///  - 生成过程中同步跟踪栈深度，得到每个方法的 MaxStack。
/// </summary>
internal sealed partial class CodeGenerator
{
    private readonly Compilation _compilation;
    private readonly DiagnosticBag _diagnostics;
    private readonly Dictionary<MethodSymbol, MethodBody> _bodies = new();

    internal CodeGenerator(Compilation compilation, ImageData image, DiagnosticBag diagnostics)
    {
        _compilation = compilation;
        Image = image;
        _diagnostics = diagnostics;
    }

    /// <summary>程序级登记表（方法索引 / 类型索引 / 常量池）。</summary>
    internal ImageData Image { get; }

    /// <summary>编译环境（类型与方法元数据）。</summary>
    internal Compilation Compilation => _compilation;

    internal DiagnosticBag Diagnostics => _diagnostics;

    internal void Error(string code, string message, SourceSpan span) =>
        _diagnostics.ReportError(code, message, span, CompilationStage.CodeGeneration);

    internal int MethodIndex(MethodSymbol method) => Image.GetMethodIndex(method);

    internal int TypeIndex(TypeSymbol type) => Image.GetTypeInfoIndex(type);

    /// <summary>
    /// 打包「槽位 + 宽度」：低 16 位为槽位号，16~23 位为占用的槽数。
    /// float 变量占 2 个槽，读写时必须知道宽度，否则会破坏相邻变量。
    /// </summary>
    internal static int PackSlotWidth(int slot, int slotCount)
    {
        var width = Math.Max(1, Math.Min(byte.MaxValue, slotCount));
        return (slot & 0xFFFF) | (width << 16);
    }

    internal int StringIndex(string value) => Image.GetStringIndex(value);

    internal int DoubleIndex(double value) => Image.GetDoubleIndex(value);

    /// <summary>打印输出时使用的值种类。</summary>
    internal static ValueKindCode ValueKindOf(Semantics.TypeSymbol type)
    {
        if (type.IsInt || type.IsEnum) return ValueKindCode.Int;
        if (type.IsFloat) return ValueKindCode.Float;
        if (type.IsBool) return ValueKindCode.Bool;
        if (type.IsChar) return ValueKindCode.Char;
        return ValueKindCode.String;
    }

    private IEnumerable<MethodSymbol> RuntimeHelperMethods => new[]
    {
        _compilation.PrintInt,
        _compilation.PrintFloat,
        _compilation.PrintChar,
        _compilation.PrintBool,
        _compilation.PrintString,
        _compilation.FormatInt,
        _compilation.FormatFloat,
        _compilation.FormatChar,
        _compilation.FormatBool,
        _compilation.FormatReference,
        _compilation.RuntimeCharToString,
        _compilation.RuntimeStringFormat,
        _compilation.RuntimeArrayClear,
        _compilation.RuntimeAssert,
        _compilation.RuntimeDivZero,
        _compilation.RuntimeStackOverflow,
        _compilation.RuntimeNullRef,
        _compilation.RuntimeIndexOutOfRange,
    };

    /// <summary>为所有被使用的方法生成字节码，返回 方法 → 方法体。</summary>
    internal IReadOnlyDictionary<MethodSymbol, MethodBody> Emit(ProgramNode program)
    {
        _ = program;

        // 入口最先登记，随后是运行时辅助方法：保证入口索引稳定。
        var entry = _compilation.EntryPoint!;
        Image.GetMethodIndex(entry);
        if (_compilation.BoundMethodBodies.TryGetValue(entry, out var entryBody))
        {
            CompileMethod(entry, entryBody);
        }

        foreach (var helper in RuntimeHelperMethods)
        {
            Image.GetMethodIndex(helper);
            EmitHelper(helper);
        }

        foreach (var pair in _compilation.BoundMethodBodies)
        {
            if (ReferenceEquals(pair.Key, entry) || pair.Key.IsIntrinsic)
            {
                continue;
            }

            Image.GetMethodIndex(pair.Key);
            CompileMethod(pair.Key, pair.Value);
        }

        // 被引用但未生成体的方法（内建 string 方法、外部方法等）补一个合法的空体。
        foreach (var method in Image.Methods.ToList())
        {
            if (!_bodies.ContainsKey(method))
            {
                _bodies[method] = CreateEmptyBody(method);
            }
        }

        return _bodies;
    }

    private void CompileMethod(MethodSymbol method, SemanticAnalyzer.BoundMethod bound)
    {
        var body = new MethodEmitter(this, method, bound).Emit();
        _bodies[method] = body;
        method.CompiledBody = body;
    }

    private void EmitHelper(MethodSymbol helper)
    {
        var body = RuntimeHelpers.Emit(helper);
        _bodies[helper] = body;
        helper.CompiledBody = body;
    }

    /// <summary>生成合法的空方法体（直接返回，返回类型非 void 时返回默认值）。</summary>
    internal MethodBody CreateEmptyBody(MethodSymbol method)
    {
        var instructions = method.ReturnType.IsVoid
            ? new List<Instruction> { new(OpCode.Ret, 0, 0) }
            : new List<Instruction> { new(OpCode.LdcNull, 0, 0), new(OpCode.RetVal, 0, 0) };

        return new MethodBody
        {
            Name = method.QualifiedName,
            ReturnType = method.ReturnType,
            Parameters = method.Parameters,
            IsStatic = method.IsStatic,
            Instructions = instructions,
            LocalSlotCount = 0,
            MaxStack = 1,
            ExceptionClauses = Array.Empty<ExceptionClause>(),
        };
    }

    // ================================================================== 表达式器 ==================================================================

    /// <summary>单个方法的发射器：指令缓存、跳转修补、行号、栈深度。</summary>
    private sealed partial class MethodEmitter
    {
        private readonly CodeGenerator _owner;
        private readonly MethodSymbol _method;
        private readonly SemanticAnalyzer.BoundMethod _bound;
        private readonly List<Instruction> _instructions = new();
        private readonly Stack<LoopState> _loops = new();
        private readonly Stack<LoopState> _breakScopes = new();
        private readonly List<ExceptionClause> _clauses = new();
        private readonly List<int> _returnPatches = new();
        private readonly int _argumentSlots;
        private int _stackDepth;
        private int _maxStack;
        private int _line;
        private int _column;
        private int _tempSlotStart;
        private int _protectedFinallyDepth;
        private int _furthestBranchTarget = -1;
        private int _returnSlot = -1;
        private readonly HashSet<int> _referenceSlots;

        public MethodEmitter(CodeGenerator owner, MethodSymbol method, SemanticAnalyzer.BoundMethod bound)
        {
            _owner = owner;
            _method = method;
            _bound = bound;
            // 槽位编号把 this 与参数排在最前面（this=0），临时槽位必须从「参数槽数 + 局部槽数」之后开始。
            _argumentSlots = method.ReceiverSlotCount + method.Parameters.Sum(parameter => parameter.SlotCount);
            _tempSlotStart = _argumentSlots + bound.LocalSlotCount;
            _referenceSlots = new HashSet<int>(bound.ReferenceSlots);
        }

        private int CurrentOffset => _instructions.Count;

        private sealed class LoopState(int protectedFinallyDepth)
        {
            public int ProtectedFinallyDepth { get; } = protectedFinallyDepth;

            public List<int> BreakPatches { get; } = new();

            public List<int> ContinuePatches { get; } = new();
        }

        public MethodBody Emit()
        {
            foreach (var parameter in _bound.CapturedParameters)
                EmitCapturedCellInitialization(parameter);
            EmitBlock(_bound.Body);

            if (_returnPatches.Count > 0)
            {
                foreach (var branch in _returnPatches)
                {
                    Patch(branch, CurrentOffset);
                }

                if (_returnSlot >= 0)
                {
                    var slots = _method.ReturnsByReference ? 2 : _method.BodyReturnType.SlotCount;
                    Emit(OpCode.LdLoc, PackSlotWidth(_returnSlot, slots));
                    Push(slots);
                    Emit(OpCode.RetVal);
                    Pop(slots);
                }
                else
                {
                    Emit(OpCode.Ret);
                }
            }
            else
            {
                EnsureTerminator();
            }

            if (_tempSlotStart > ushort.MaxValue + 1)
            {
                _owner.Error(DiagnosticCodes.InvalidBytecode, "方法局部变量和临时槽位超过 65536。", _method.Span);
            }

            return new MethodBody
            {
                Name = _method.QualifiedName,
                ReturnType = _method.ReturnType,
                Parameters = _method.Parameters,
                IsStatic = _method.IsStatic,
                Instructions = _instructions,
                LocalSlotCount = _tempSlotStart - _argumentSlots,
                MaxStack = _maxStack + 2,
                ExceptionClauses = _clauses,
                SlotNames = _bound.SlotNames,
                ReferenceSlots = _referenceSlots.Order().ToArray(),
                RefLocalSlots = _bound.RefLocalSlots,
            };
        }

        private void EnsureTerminator()
        {
            // 控制流可能跳到方法体最后一条语句之后，例如 if (condition) return;。
            var end = CurrentOffset;
            var last = end > 0 ? _instructions[^1].OpCode : (OpCode?)null;
            if (_furthestBranchTarget != end && last is OpCode.Ret or OpCode.RetVal or OpCode.Throw or OpCode.ThrowRuntime)
            {
                return;
            }

            if (_method.BodyReturnType.IsVoid)
            {
                Emit(OpCode.Ret);
                return;
            }

            if (_method.ReturnsByReference)
            {
                Emit(OpCode.ThrowRuntime, (int)RuntimeExceptionKind.InvalidCast);
                return;
            }

            EmitDefaultValue(_method.BodyReturnType);
            Emit(OpCode.RetVal);
            Pop(_method.BodyReturnType.SlotCount);
        }

        // ---------------------------------------------------------------- 指令与栈深度 ----------------------------------------------------------------

        private int Emit(OpCode op, int operand = 0)
        {
            _instructions.Add(new Instruction(op, operand, _line) { SourceColumn = _column });
            return _instructions.Count - 1;
        }

        private int EmitBranch(OpCode op) => Emit(op, 0);

        private void MarkLine(SourceSpan span)
        {
            if (span.Line > 0)
            {
                _line = span.Line;
                _column = span.Column;
            }
        }

        private void Push(int slots)
        {
            _stackDepth += slots;
            if (_stackDepth > _maxStack)
            {
                _maxStack = _stackDepth;
            }
        }

        private void Pop(int slots) => _stackDepth = Math.Max(0, _stackDepth - slots);

        private void Patch(int instructionIndex, int target)
        {
            var instruction = _instructions[instructionIndex];
            _instructions[instructionIndex] = instruction with { Operand = target - (instructionIndex + 1) };
            _furthestBranchTarget = Math.Max(_furthestBranchTarget, target);
        }

        private int AllocateTemp(int slots, TypeSymbol? type = null)
        {
            var slot = _tempSlotStart;
            if (type is not null)
            {
                foreach (var offset in type.ReferenceSlotOffsets)
                {
                    _referenceSlots.Add(slot + offset);
                }
            }

            _tempSlotStart += slots;
            return slot;
        }

        // ---------------------------------------------------------------- 语句 ----------------------------------------------------------------

        private void EmitBlock(BoundBlockStatement block)
        {
            foreach (var statement in block.Statements)
            {
                EmitStatement(statement);
            }
        }

        private void EmitStatement(BoundStatement statement)
        {
            MarkLine(statement.Span);
            switch (statement)
            {
                case BoundBlockStatement block:
                    EmitBlock(block);
                    return;

                case BoundVariableDeclaration declaration:
                    if (declaration.Variable.IsRefLocal)
                    {
                        EmitManagedAddress(declaration.Initializer!);
                        Emit(OpCode.StLoc, PackSlotWidth(declaration.Variable.Slot, 2));
                        Pop(2);
                        return;
                    }

                    if (declaration.Initializer is not null)
                    {
                        EmitExpression(declaration.Initializer);
                    }
                    else
                    {
                        EmitDefaultValue(declaration.Variable.Type);
                    }

                    Emit(OpCode.StLoc, PackSlotWidth(declaration.Variable.Slot, declaration.Variable.Type.SlotCount));
                    Pop(declaration.Variable.Type.SlotCount);
                    EmitCapturedCellInitialization(declaration.Variable);
                    return;

                case BoundExpressionStatement expressionStatement:
                    EmitDiscard(expressionStatement.Expression);
                    return;

                case BoundIfStatement ifStatement:
                    EmitIf(ifStatement);
                    return;

                case BoundWhileStatement whileStatement:
                    EmitWhile(whileStatement);
                    return;

                case BoundForStatement forStatement:
                    EmitFor(forStatement);
                    return;

                case BoundForeachStatement foreachStatement:
                    EmitForeach(foreachStatement);
                    return;

                case BoundQueryYieldStatement yielded:
                    EmitExpression(yielded.Value);
                    Emit(OpCode.QueryYield, yielded.Value.Type.SlotCount);
                    Pop(yielded.Value.Type.SlotCount);
                    return;

                case BoundSwitchStatement switchStatement:
                    EmitSwitch(switchStatement);
                    return;

                case BoundReturnStatement returnStatement:
                    EmitReturn(returnStatement);
                    return;

                case BoundBreakStatement:
                    EmitLoopExit(isBreak: true);
                    return;

                case BoundContinueStatement:
                    EmitLoopExit(isBreak: false);
                    return;

                case BoundThrowStatement throwStatement:
                    EmitExpression(throwStatement.Expression);
                    Emit(OpCode.Throw);
                    Pop(1);
                    return;

                case BoundTryStatement tryStatement:
                    EmitTry(tryStatement);
                    return;

                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "无法生成语句 " + statement.GetType().Name + " 的字节码。", statement.Span);
                    return;
            }
        }

        private void EmitDefaultValue(TypeSymbol type)
        {
            if (type.IsStruct)
            {
                for (var i = 0; i < type.SlotCount; i++)
                {
                    Emit(type.ReferenceSlotOffsets.Contains(i) ? OpCode.LdcNull : OpCode.LdcI4, 0);
                    Push(1);
                }
            }
            else if (type.IsFloat)
            {
                Emit(OpCode.LdcR8, _owner.DoubleIndex(0.0));
                Push(2);
            }
            else if (type.IsInt || type.IsEnum || type.IsChar || type.IsBool)
            {
                Emit(OpCode.LdcI4, 0);
                Push(1);
            }
            else
            {
                Emit(OpCode.LdcNull);
                Push(1);
            }
        }

        private static int StaticFieldOperand(FieldSymbol field) =>
            PackSlotWidth(field.DeclaringType.StaticSlotBase + field.StaticSlot, field.Type.SlotCount);

        private void EmitDiscard(BoundExpression expression)
        {
            if (expression is BoundIncrementExpression increment)
            {
                MarkLine(increment.Span);
                EmitIncrement(increment, returnOldValue: false);
            }
            else
            {
                EmitExpression(expression);
            }
            if (!expression.Type.IsVoid)
            {
                Emit(OpCode.Pop, expression.Type.SlotCount);
                Pop(expression.Type.SlotCount);
            }
        }

        private void EmitReturn(BoundReturnStatement statement)
        {
            if (statement.Expression is { } expression)
            {
                if (statement.IsReferenceReturn) EmitManagedAddress(expression);
                else EmitExpression(expression);
                var slots = statement.IsReferenceReturn ? 2 : expression.Type.SlotCount;
                if (_protectedFinallyDepth > 0)
                {
                    if (_returnSlot < 0)
                    {
                        _returnSlot = AllocateTemp(slots, statement.IsReferenceReturn ? _owner.Compilation.ObjectType.Type : _method.BodyReturnType);
                    }

                    Emit(OpCode.StLoc, PackSlotWidth(_returnSlot, slots));
                }
                else
                {
                    Emit(OpCode.RetVal);
                }

                Pop(slots);
            }
            else if (_protectedFinallyDepth == 0)
            {
                Emit(OpCode.Ret);
            }

            if (_protectedFinallyDepth > 0)
            {
                _returnPatches.Add(EmitBranch(OpCode.Leave));
            }
        }

        private void EmitLoopExit(bool isBreak)
        {
            var scopes = isBreak ? _breakScopes : _loops;
            if (!scopes.TryPeek(out var loop))
            {
                return;
            }

            var patches = isBreak ? loop.BreakPatches : loop.ContinuePatches;
            var branch = _protectedFinallyDepth > loop.ProtectedFinallyDepth ? OpCode.Leave : OpCode.Br;
            patches.Add(EmitBranch(branch));
        }

        private void EmitIf(BoundIfStatement statement)
        {
            EmitExpression(statement.Condition);
            var elseBranch = EmitBranch(OpCode.BrFalse);

            EmitStatement(statement.Then);

            if (statement.Else is null)
            {
                Patch(elseBranch, CurrentOffset);
                return;
            }

            var endBranch = EmitBranch(OpCode.Br);
            Patch(elseBranch, CurrentOffset);
            EmitStatement(statement.Else);
            Patch(endBranch, CurrentOffset);
        }

        private void EmitWhile(BoundWhileStatement statement)
        {
            var conditionTarget = CurrentOffset;
            EmitExpression(statement.Condition);
            var exitBranch = EmitBranch(OpCode.BrFalse);

            var loop = new LoopState(_protectedFinallyDepth);
            _loops.Push(loop);
            _breakScopes.Push(loop);
            EmitStatement(statement.Body);
            _loops.Pop();
            _breakScopes.Pop();

            Patch(EmitBranch(OpCode.Br), conditionTarget);

            var exitTarget = CurrentOffset;
            Patch(exitBranch, exitTarget);
            foreach (var index in loop.BreakPatches)
            {
                Patch(index, exitTarget);
            }

            foreach (var index in loop.ContinuePatches)
            {
                Patch(index, conditionTarget);
            }
        }

        private void EmitFor(BoundForStatement statement)
        {
            if (statement.Initializer is not null)
            {
                EmitStatement(statement.Initializer);
            }

            var conditionTarget = CurrentOffset;
            int? exitBranch = null;
            if (statement.Condition is not null)
            {
                EmitExpression(statement.Condition);
                exitBranch = EmitBranch(OpCode.BrFalse);
            }

            var loop = new LoopState(_protectedFinallyDepth);
            _loops.Push(loop);
            _breakScopes.Push(loop);
            EmitStatement(statement.Body);
            _loops.Pop();
            _breakScopes.Pop();

            var continueTarget = CurrentOffset;
            if (statement.Increment is not null)
            {
                EmitDiscard(statement.Increment);
            }

            Patch(EmitBranch(OpCode.Br), conditionTarget);

            var exitTarget = CurrentOffset;
            if (exitBranch is { } branch)
            {
                Patch(branch, exitTarget);
            }

            foreach (var index in loop.BreakPatches)
            {
                Patch(index, exitTarget);
            }

            foreach (var index in loop.ContinuePatches)
            {
                Patch(index, continueTarget);
            }
        }

        /// <summary>foreach 展开为 while 循环（$n 保存数组 / 字符串，$i 为隐藏下标）。</summary>
        private void EmitForeach(BoundForeachStatement statement)
        {
            if (statement.QueryProducer is not null)
            {
                EmitQueryForeach(statement);
                return;
            }
            var iterableSlot = AllocateTemp(1, statement.Iterable.Type);
            EmitExpression(statement.Iterable);
            Emit(OpCode.StLoc, iterableSlot);
            Pop(1);

            Emit(OpCode.LdcI4, 0);
            Push(1);
            Emit(OpCode.StLoc, statement.IndexVariable.Slot);
            Pop(1);

            var conditionTarget = CurrentOffset;
            Emit(OpCode.LdLoc, statement.IndexVariable.Slot);
            Push(1);
            Emit(OpCode.LdLoc, iterableSlot);
            Push(1);
            Emit(OpCode.LdLen);
            Pop(1);
            Push(1);
            Emit(OpCode.CltI4);
            Pop(2);
            Push(1);
            var exitBranch = EmitBranch(OpCode.BrFalse);
            Pop(1);

            Emit(OpCode.LdLoc, iterableSlot);
            Push(1);
            Emit(OpCode.LdLoc, statement.IndexVariable.Slot);
            Push(1);
            var raw = statement.RawElement ?? statement.Variable;
            Emit(OpCode.LdElem, Math.Max(1, raw.Type.SlotCount));
            Pop(2);
            Push(raw.Type.SlotCount);
            StoreForeachElement(statement);

            var loop = new LoopState(_protectedFinallyDepth);
            _loops.Push(loop);
            _breakScopes.Push(loop);
            EmitStatement(statement.Body);
            _loops.Pop();
            _breakScopes.Pop();

            var continueTarget = CurrentOffset;
            Emit(OpCode.LdLoc, statement.IndexVariable.Slot);
            Push(1);
            Emit(OpCode.LdcI4, 1);
            Push(1);
            Emit(OpCode.AddI4);
            Pop(2);
            Push(1);
            Emit(OpCode.StLoc, statement.IndexVariable.Slot);
            Pop(1);

            Patch(EmitBranch(OpCode.Br), conditionTarget);

            var exitTarget = CurrentOffset;
            Patch(exitBranch, exitTarget);
            foreach (var index in loop.BreakPatches)
            {
                Patch(index, exitTarget);
            }

            foreach (var index in loop.ContinuePatches)
            {
                Patch(index, continueTarget);
            }
        }

        /// <summary>
        /// switch 展开：求值一次选择值存入临时局部变量，依次与各 case 常量比较并跳转；
        /// 都不匹配时跳到 default（没有 default 则跳到结束）。break 跳出整个 switch。
        /// </summary>
        private void EmitSwitch(BoundSwitchStatement statement)
        {
            var valueSlots = Math.Max(1, statement.Value.Type.SlotCount);
            var valueSlot = AllocateTemp(valueSlots, statement.Value.Type);

            EmitExpression(statement.Value);
            Emit(OpCode.StLoc, PackSlotWidth(valueSlot, valueSlots));
            Pop(valueSlots);

            var breakState = new LoopState(_protectedFinallyDepth);
            _breakScopes.Push(breakState);

            var isString = statement.Value.Type.IsString;
            var branchPatches = new Dictionary<BoundSwitchSection, List<int>>();

            foreach (var section in statement.Sections)
            {
                if (section.IsDefault)
                {
                    continue;
                }

                foreach (var label in section.Labels)
                {
                    Emit(OpCode.LdLoc, PackSlotWidth(valueSlot, valueSlots));
                    Push(valueSlots);
                    EmitExpression(label);
                    if (isString)
                    {
                        Emit(OpCode.Call, _owner.MethodIndex(_owner.Compilation.RuntimeStringEquals));
                        Pop(2);
                        Push(1);
                    }
                    else
                    {
                        Emit(OpCode.CeqI4);
                        Pop(2);
                        Push(1);
                    }

                    if (!branchPatches.TryGetValue(section, out var patches))
                    {
                        patches = new List<int>();
                        branchPatches.Add(section, patches);
                    }

                    patches.Add(EmitBranch(OpCode.BrTrue));
                    Pop(1);
                }
            }

            // 所有 case 都不匹配：跳到 default 分支（没有 default 则跳到结束）。
            var defaultBranch = EmitBranch(OpCode.Br);

            var sectionOffsets = new Dictionary<BoundSwitchSection, int>();
            foreach (var section in statement.Sections)
            {
                sectionOffsets[section] = CurrentOffset;
                if (branchPatches.TryGetValue(section, out var patches))
                {
                    foreach (var branch in patches)
                    {
                        Patch(branch, CurrentOffset);
                    }
                }

                EmitBlock(section.Body);
            }

            var exitOffset = CurrentOffset;
            if (defaultBranch >= 0)
            {
                var defaultSection = statement.Sections.FirstOrDefault(s => s.IsDefault);
                Patch(defaultBranch, defaultSection is not null && sectionOffsets.TryGetValue(defaultSection, out var offset) ? offset : exitOffset);
            }

            _breakScopes.Pop();
            foreach (var patch in breakState.BreakPatches)
            {
                Patch(patch, exitOffset);
            }
        }

        /// <summary>catch 保护 try，finally 保护 try 和 catch，处理块只发射一次。</summary>
        private void EmitTry(BoundTryStatement statement)
        {
            var hasFinally = statement.FinallyBlock is not null;
            if (hasFinally)
            {
                _protectedFinallyDepth++;
            }

            var tryStart = CurrentOffset;
            EmitBlock(statement.TryBlock);
            var exitOp = hasFinally ? OpCode.Leave : OpCode.Br;
            var leaveTry = EmitBranch(exitOp);
            var tryEnd = CurrentOffset;
            var leaveCatch = -1;
            if (statement.CatchBlock is { } catchBlock)
            {
                var catchStart = CurrentOffset;
                var catchSlot = statement.CatchVariable?.Slot ?? AllocateTemp(1, TypeSymbol.Exception);
                Emit(OpCode.Catch, catchSlot);
                if (statement.CatchVariable is { } catchVariable)
                    EmitCapturedCellInitialization(catchVariable);
                EmitBlock(catchBlock);
                if (hasFinally)
                {
                    leaveCatch = EmitBranch(OpCode.Leave);
                }

                _clauses.Add(new ExceptionClause
                {
                    Kind = ExceptionClauseKind.Catch,
                    Start = tryStart,
                    End = tryEnd,
                    HandlerOffset = catchStart,
                    HandlerEnd = CurrentOffset,
                });
            }

            if (statement.FinallyBlock is { } finallyBlock)
            {
                _protectedFinallyDepth--;
                var finallyStart = CurrentOffset;
                EmitBlock(finallyBlock);
                Emit(OpCode.EndFinally);

                _clauses.Add(new ExceptionClause
                {
                    Kind = ExceptionClauseKind.Finally,
                    Start = tryStart,
                    End = finallyStart,
                    HandlerOffset = finallyStart,
                    HandlerEnd = CurrentOffset,
                });
            }

            Patch(leaveTry, CurrentOffset);
            if (leaveCatch >= 0)
            {
                Patch(leaveCatch, CurrentOffset);
            }
        }

        private void EmitPrint(BoundPrintExpression print)
        {
            if (print.Value is not null)
            {
                EmitExpression(print.Value);
                Emit(OpCode.Print, (int)ValueKindOf(print.Value.Type));
                Pop(print.Value.Type.SlotCount);
            }

            if (print.Newline)
            {
                Emit(OpCode.Println);
            }
        }

        private static ValueKindCode ValueKindOf(TypeSymbol type) => CodeGenerator.ValueKindOf(type);

        // ---------------------------------------------------------------- 表达式 ----------------------------------------------------------------

        private void EmitExpression(BoundExpression expression)
        {
            switch (expression)
            {
                case BoundLiteralExpression literal:
                    EmitLiteral(literal);
                    return;

                case BoundStringLiteralExpression stringLiteral:
                    Emit(OpCode.LdcString, _owner.StringIndex(stringLiteral.Value));
                    Push(1);
                    return;

                case BoundNullExpression:
                    Emit(OpCode.LdcNull);
                    Push(1);
                    return;

                case BoundAwaitExpression awaited:
                    EmitExpression(awaited.Operand);
                    Emit(OpCode.AwaitTask, awaited.Type.SlotCount);
                    Pop(1);
                    Push(awaited.Type.SlotCount);
                    return;

                case BoundYieldTaskExpression yield:
                    Emit(OpCode.YieldTask, _owner.TypeIndex(yield.Type));
                    Push(1);
                    return;

                case BoundLocalReadExpression local:
                    if (local.Variable.Capture is not null)
                    {
                        EmitExpression(CapturedLocalField(local));
                        return;
                    }
                    if (local.Variable.IsManagedReference)
                    {
                        EmitManagedAddress(local);
                        Emit(OpCode.LdIndirect, local.Type.SlotCount);
                        Pop(2);
                    }
                    else Emit(OpCode.LdLoc, PackSlotWidth(local.Variable.Slot, local.Variable.Type.SlotCount));
                    Push(local.Variable.Type.SlotCount);
                    return;

                case BoundThisExpression:
                    Emit(OpCode.LdThis);
                    Push(1);
                    return;

                case BoundReferenceArgumentExpression reference:
                    EmitManagedAddress(reference.Target);
                    return;

                case BoundAssignmentExpression assignment:
                    EmitAssignment(assignment);
                    return;

                case BoundReferenceAssignmentExpression assignment:
                    EmitReferenceAssignment(assignment);
                    Emit(OpCode.LdIndirect, assignment.Type.SlotCount);
                    Pop(2);
                    Push(assignment.Type.SlotCount);
                    return;

                case BoundCompoundAssignmentExpression compound:
                    EmitCompoundAssignment(compound);
                    return;

                case BoundIncrementExpression increment:
                    EmitIncrement(increment, returnOldValue: !increment.IsPrefix);
                    return;

                case BoundFieldReadExpression fieldRead:
                    EmitExpression(fieldRead.Receiver);
                    Emit(OpCode.LdFld, PackSlotWidth(fieldRead.Field.Slot, fieldRead.Field.Type.SlotCount));
                    Pop(1);
                    Push(fieldRead.Field.Type.SlotCount);
                    return;

                case BoundStructFieldExpression field:
                    EmitStructFieldRead(field);
                    return;

                case BoundNewStructExpression newStruct:
                    EmitNewStruct(newStruct);
                    return;

                case BoundStaticFieldReadExpression staticRead:
                    Emit(OpCode.LdSfld, StaticFieldOperand(staticRead.Field));
                    Push(staticRead.Field.Type.SlotCount);
                    return;

                case BoundArrayLengthExpression length:
                    EmitExpression(length.Array);
                    Emit(OpCode.LdLen);
                    Pop(1);
                    Push(1);
                    return;

                case BoundArrayIndexExpression index:
                    EmitExpression(index.Array);
                    EmitExpression(index.Index);
                    Emit(OpCode.LdElem, Math.Max(1, index.Type.SlotCount));
                    Pop(2);
                    Push(index.Type.SlotCount);
                    return;

                case BoundUnaryExpression unary:
                    EmitExpression(unary.Operand);
                    Emit(UnaryOpCode(unary.Operator));
                    if (expression.Type.SlotCount != unary.Operand.Type.SlotCount)
                    {
                        Pop(unary.Operand.Type.SlotCount);
                        Push(expression.Type.SlotCount);
                    }

                    return;

                case BoundBinaryExpression binary:
                    EmitBinary(binary);
                    return;

                case BoundConditionalExpression conditional:
                    EmitConditional(conditional);
                    return;

                case BoundCallExpression call:
                    EmitCall(call);
                    return;

                case BoundNewObjectExpression newObject:
                    EmitNewObject(newObject);
                    return;

                case BoundNewDelegateExpression newDelegate:
                    EmitNewDelegate(newDelegate);
                    return;

                case BoundDelegateCallExpression delegateCall:
                    EmitDelegateCall(delegateCall);
                    return;

                case BoundNewArrayExpression newArray:
                    EmitExpression(newArray.Length);
                    // 操作数 = 数组类型索引，运行时据此取得元素槽数并写入对象头（GC 依赖它精确扫描元素）。
                    Emit(OpCode.NewArr, _owner.TypeIndex(newArray.Type));
                    Pop(1);
                    Push(1);
                    return;

                case BoundConversionExpression conversion:
                    EmitConversion(conversion);
                    return;

                case BoundIsExpression isExpression:
                    EmitExpression(isExpression.Operand);
                    Emit(OpCode.IsInst, _owner.TypeIndex(isExpression.TargetType));
                    Pop(1);
                    Push(1);
                    return;

                case BoundParamsArrayExpression paramsArray:
                    EmitParamsArray(paramsArray);
                    return;

                case BoundPrintExpression print:
                    EmitPrint(print);
                    return;

                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "无法生成表达式 " + expression.GetType().Name + " 的字节码。", expression.Span);
                    return;
            }
        }

        private void EmitLiteral(BoundLiteralExpression literal)
        {
            switch (literal.Value)
            {
                case null:
                    Emit(OpCode.LdcNull);
                    Push(1);
                    return;
                case int i:
                    Emit(OpCode.LdcI4, i);
                    Push(1);
                    return;
                case bool b:
                    Emit(OpCode.LdcBool, b ? 1 : 0);
                    Push(1);
                    return;
                case char c:
                    Emit(OpCode.LdcChar, c);
                    Push(1);
                    return;
                case double d:
                    Emit(OpCode.LdcR8, _owner.DoubleIndex(d));
                    Push(2);
                    return;
                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "无法编码的字面量类型 " + literal.Value.GetType().Name + "。", literal.Span);
                    return;
            }
        }

        private void EmitBinary(BoundBinaryExpression binary)
        {
            var kind = binary.Operator.Kind;
            if (binary.Operator.IsShortCircuit)
            {
                if (kind == BinaryKind.Coalesce && ReferenceEquals(binary.Left.Type, TypeSymbol.Null))
                {
                    EmitExpression(binary.Right);
                    return;
                }

                EmitExpression(binary.Left);
                Emit(OpCode.Dup, 1);
                Push(1);
                var done = EmitBranch(kind == BinaryKind.LogicalAnd ? OpCode.BrFalse : OpCode.BrTrue);
                Pop(1);
                Emit(OpCode.Pop, 1);
                Pop(1);
                EmitExpression(binary.Right);
                Patch(done, CurrentOffset);
                return;
            }

            EmitExpression(binary.Left);
            EmitExpression(binary.Right);
            Emit(BinaryOpCode(kind));
            Pop(binary.Left.Type.SlotCount + binary.Right.Type.SlotCount);
            Push(binary.Type.SlotCount);
        }

        private void EmitConditional(BoundConditionalExpression conditional)
        {
            var baseline = _stackDepth;
            EmitExpression(conditional.Condition);
            var falseBranch = EmitBranch(OpCode.BrFalse);
            Pop(conditional.Condition.Type.SlotCount);
            EmitExpression(conditional.WhenTrue);
            var endBranch = EmitBranch(OpCode.Br);
            var resultDepth = _stackDepth;
            Patch(falseBranch, CurrentOffset);
            _stackDepth = resultDepth - conditional.WhenTrue.Type.SlotCount;
            EmitExpression(conditional.WhenFalse);
            Patch(endBranch, CurrentOffset);
            _stackDepth = baseline + conditional.Type.SlotCount;
        }

        private static OpCode UnaryOpCode(UnaryKind kind) => kind switch
        {
            UnaryKind.NegateInt => OpCode.NegI4,
            UnaryKind.NegateFloat => OpCode.NegF8,
            UnaryKind.LogicalNot => OpCode.Not,
            UnaryKind.BitwiseNotInt => OpCode.NotI4,
            _ => OpCode.Nop,
        };

        private static OpCode BinaryOpCode(BinaryKind kind) => kind switch
        {
            BinaryKind.AddInt => OpCode.AddI4,
            BinaryKind.SubtractInt => OpCode.SubI4,
            BinaryKind.MultiplyInt => OpCode.MulI4,
            BinaryKind.DivideInt => OpCode.DivI4,
            BinaryKind.ModuloInt => OpCode.RemI4,
            BinaryKind.BitwiseAndInt => OpCode.AndI4,
            BinaryKind.BitwiseOrInt => OpCode.OrI4,
            BinaryKind.BitwiseXorInt => OpCode.XorI4,
            BinaryKind.ShiftLeftInt => OpCode.ShlI4,
            BinaryKind.ShiftRightInt => OpCode.ShrI4,
            BinaryKind.EqualInt => OpCode.CeqI4,
            BinaryKind.NotEqualInt => OpCode.CneI4,
            BinaryKind.LessInt => OpCode.CltI4,
            BinaryKind.LessEqualInt => OpCode.CleI4,
            BinaryKind.GreaterInt => OpCode.CgtI4,
            BinaryKind.GreaterEqualInt => OpCode.CgeI4,
            BinaryKind.EqualBool => OpCode.CeqI4,
            BinaryKind.NotEqualBool => OpCode.CneI4,
            BinaryKind.EqualReference => OpCode.CeqRef,
            BinaryKind.NotEqualReference => OpCode.CneRef,
            BinaryKind.DelegateCombine => OpCode.CombineDelegate,
            BinaryKind.DelegateRemove => OpCode.RemoveDelegate,
            BinaryKind.AddFloat => OpCode.AddF8,
            BinaryKind.SubtractFloat => OpCode.SubF8,
            BinaryKind.MultiplyFloat => OpCode.MulF8,
            BinaryKind.DivideFloat => OpCode.DivF8,
            BinaryKind.ModuloFloat => OpCode.RemF8,
            BinaryKind.PowerFloat => OpCode.PowF8,
            BinaryKind.EqualFloat => OpCode.CeqF8,
            BinaryKind.NotEqualFloat => OpCode.CneF8,
            BinaryKind.LessFloat => OpCode.CltF8,
            BinaryKind.LessEqualFloat => OpCode.CleF8,
            BinaryKind.GreaterFloat => OpCode.CgtF8,
            BinaryKind.GreaterEqualFloat => OpCode.CgeF8,
            _ => OpCode.Nop,
        };

        // ---------------------------------------------------------------- 赋值 ----------------------------------------------------------------

        private (BoundExpression Root, int Offset) StructFieldRoot(BoundStructFieldExpression field)
        {
            BoundExpression root = field;
            var offset = 0;
            while (root is BoundStructFieldExpression component)
            {
                offset += component.Field.Slot;
                root = component.Receiver;
            }
            if (root is BoundLocalReadExpression { Variable.Capture: not null } local)
                root = CapturedLocalField(local);
            return (root, offset);
        }

        private void EmitManagedAddress(BoundExpression expression, bool copyReadOnly = false)
        {
            var (root, offset) = expression is BoundStructFieldExpression field
                ? StructFieldRoot(field) : (expression, 0);
            if (root is BoundLocalReadExpression { Variable.Capture: not null } captured)
                root = CapturedLocalField(captured);
            if (copyReadOnly && !expression.HasWritableStorage)
            {
                var temporary = AllocateTemp(expression.Type.SlotCount, expression.Type);
                EmitExpression(expression);
                Emit(OpCode.StLoc, PackSlotWidth(temporary, expression.Type.SlotCount));
                Pop(expression.Type.SlotCount);
                Emit(OpCode.LdLocAddress, temporary);
                Push(2);
                return;
            }

            switch (root)
            {
                case BoundCallExpression { Method.ReturnsByReference: true } call:
                    EmitCall(call, preserveLocation: true);
                    if (offset != 0) Emit(OpCode.OffsetAddress, offset);
                    return;
                case BoundDelegateCallExpression { ReturnsByReference: true } call:
                    EmitDelegateCall(call, preserveLocation: true);
                    if (offset != 0) Emit(OpCode.OffsetAddress, offset);
                    return;
                case BoundReferenceAssignmentExpression assignment:
                    EmitReferenceAssignment(assignment);
                    if (offset != 0) Emit(OpCode.OffsetAddress, offset);
                    return;
                case BoundLocalReadExpression { Variable.IsManagedReference: true } local:
                    Emit(OpCode.LdLoc, PackSlotWidth(local.Variable.Slot, 2));
                    if (offset != 0) Emit(OpCode.OffsetAddress, offset);
                    break;
                case BoundLocalReadExpression local:
                    Emit(OpCode.LdLocAddress, local.Variable.Slot + offset);
                    break;
                case BoundStaticFieldReadExpression staticField:
                    Emit(OpCode.LdStaticAddress, staticField.Field.DeclaringType.StaticSlotBase + staticField.Field.StaticSlot + offset);
                    break;
                case BoundFieldReadExpression instanceField:
                    EmitExpression(instanceField.Receiver);
                    Emit(OpCode.LdFieldAddress, instanceField.Field.Slot + offset);
                    Pop(1);
                    break;
                case BoundArrayIndexExpression element:
                    EmitExpression(element.Array);
                    EmitExpression(element.Index);
                    Emit(OpCode.LdElementAddress, PackSlotWidth(offset, expression.Type.SlotCount));
                    Pop(2);
                    break;
                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "表达式缺少可写存储位置。", expression.Span);
                    return;
            }
            Push(2);
        }

        private void EmitReferenceAssignment(BoundReferenceAssignmentExpression assignment)
        {
            EmitManagedAddress(assignment.Target);
            Emit(OpCode.Dup2);
            Push(2);
            Emit(OpCode.StLoc, PackSlotWidth(assignment.Variable.Slot, 2));
            Pop(2);
        }

        private static BoundFieldReadExpression CapturedLocalField(BoundLocalReadExpression expression)
        {
            var capture = expression.Variable.Capture!;
            return new BoundFieldReadExpression
            {
                Receiver = new BoundLocalReadExpression { Variable = capture.Storage, Type = capture.Storage.Type, Span = expression.Span },
                Field = capture.ValueField,
                Type = expression.Type,
                Span = expression.Span,
            };
        }

        private void EmitCapturedCellInitialization(LocalVariableSymbol variable)
        {
            if (variable.Capture is not { } capture) return;
            Emit(OpCode.NewObj, _owner.MethodIndex(capture.Constructor));
            Push(1);
            Emit(OpCode.Dup, 1);
            Push(1);
            var width = variable.Type.SlotCount;
            Emit(OpCode.LdLoc, PackSlotWidth(variable.Slot, width));
            Push(width);
            Emit(OpCode.StFld, PackSlotWidth(capture.ValueField.Slot, width));
            Pop(width + 1);
            Emit(OpCode.StLoc, PackSlotWidth(capture.Storage.Slot, 1));
            Pop(1);
        }

        private void EmitStructFieldRead(BoundStructFieldExpression field)
        {
            var (root, offset) = StructFieldRoot(field);
            var width = field.Type.SlotCount;
            switch (root)
            {
                case BoundLocalReadExpression { Variable.IsManagedReference: true }:
                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                case BoundReferenceAssignmentExpression:
                    EmitManagedAddress(field);
                    Emit(OpCode.LdIndirect, width);
                    Pop(2);
                    break;
                case BoundLocalReadExpression local:
                    Emit(OpCode.LdLoc, PackSlotWidth(local.Variable.Slot + offset, width));
                    break;
                case BoundStaticFieldReadExpression staticField:
                    Emit(OpCode.LdSfld, PackSlotWidth(staticField.Field.DeclaringType.StaticSlotBase + staticField.Field.StaticSlot + offset, width));
                    break;
                case BoundFieldReadExpression instanceField:
                    EmitExpression(instanceField.Receiver);
                    Emit(OpCode.LdFld, PackSlotWidth(instanceField.Field.Slot + offset, width));
                    Pop(1);
                    break;
                case BoundArrayIndexExpression element:
                    EmitExpression(element.Array);
                    EmitExpression(element.Index);
                    Emit(OpCode.LdElemField, PackSlotWidth(offset, width));
                    Pop(2);
                    break;
                default:
                    var temporary = AllocateTemp(root.Type.SlotCount, root.Type);
                    EmitExpression(root);
                    Emit(OpCode.StLoc, PackSlotWidth(temporary, root.Type.SlotCount));
                    Pop(root.Type.SlotCount);
                    Emit(OpCode.LdLoc, PackSlotWidth(temporary + offset, width));
                    break;
            }
            Push(width);
        }

        private void EmitStructFieldAssignment(BoundStructFieldExpression field, BoundExpression value)
        {
            var (root, offset) = StructFieldRoot(field);
            var width = value.Type.SlotCount;
            switch (root)
            {
                case BoundLocalReadExpression { Variable.IsManagedReference: true }:
                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                case BoundReferenceAssignmentExpression:
                    EmitIndirectAssignment(field, value);
                    return;
                case BoundLocalReadExpression local:
                    EmitExpression(value);
                    Emit(OpCode.Dup, width);
                    Push(width);
                    Emit(OpCode.StLoc, PackSlotWidth(local.Variable.Slot + offset, width));
                    Pop(width);
                    return;
                case BoundStaticFieldReadExpression staticField:
                    EmitExpression(value);
                    Emit(OpCode.Dup, width);
                    Push(width);
                    Emit(OpCode.StSfld, PackSlotWidth(staticField.Field.DeclaringType.StaticSlotBase + staticField.Field.StaticSlot + offset, width));
                    Pop(width);
                    return;
                case BoundFieldReadExpression instanceField:
                    EmitExpression(instanceField.Receiver);
                    Emit(OpCode.Dup, 1);
                    Push(1);
                    EmitExpression(value);
                    Emit(OpCode.StFld, PackSlotWidth(instanceField.Field.Slot + offset, width));
                    Pop(1 + width);
                    Emit(OpCode.LdFld, PackSlotWidth(instanceField.Field.Slot + offset, width));
                    Pop(1);
                    Push(width);
                    return;
                case BoundArrayIndexExpression element:
                    EmitExpression(element.Array);
                    EmitExpression(element.Index);
                    Emit(OpCode.Dup2);
                    Push(2);
                    EmitExpression(value);
                    Emit(OpCode.StElemField, PackSlotWidth(offset, width));
                    Pop(2 + width);
                    Emit(OpCode.LdElemField, PackSlotWidth(offset, width));
                    Pop(2);
                    Push(width);
                    return;
                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "结构体字段缺少可写存储位置。", field.Span);
                    return;
            }
        }

        private void EmitNewStruct(BoundNewStructExpression expression)
        {
            var width = expression.Type.SlotCount;
            if (expression.Constructor is { } constructor)
            {
                foreach (var argument in expression.Arguments)
                {
                    EmitExpression(argument);
                }

                Emit(OpCode.NewValue, _owner.MethodIndex(constructor));
                Pop(constructor.Parameters.Sum(parameter => parameter.SlotCount));
                Push(width);
            }
            else
            {
                EmitDefaultValue(expression.Type);
            }

            if (expression.Initializers.Count == 0)
            {
                return;
            }

            var temporary = AllocateTemp(width, expression.Type);
            Emit(OpCode.StLoc, PackSlotWidth(temporary, width));
            Pop(width);
            foreach (var initializer in expression.Initializers)
            {
                var (field, setter, value) = initializer;
                if (setter is not null)
                {
                    Emit(OpCode.LdLocAddress, temporary);
                    Push(2);
                    EmitExpression(value);
                    EmitAccessorCall(setter, value.Type.SlotCount);
                    Pop(2 + value.Type.SlotCount);
                    continue;
                }

                EmitExpression(value);
                Emit(OpCode.StLoc, PackSlotWidth(temporary + field!.Slot, field.Type.SlotCount));
                Pop(field.Type.SlotCount);
            }
            Emit(OpCode.LdLoc, PackSlotWidth(temporary, width));
            Push(width);
        }

        private void EmitAssignment(BoundAssignmentExpression assignment)
        {
            var valueSlots = assignment.Value.Type.SlotCount;
            var target = assignment.Target is BoundLocalReadExpression { Variable.Capture: not null } capturedLocal
                ? CapturedLocalField(capturedLocal) : assignment.Target;
            switch (target)
            {
                case BoundStructFieldExpression structField:
                    EmitStructFieldAssignment(structField, assignment.Value);
                    return;

                case BoundLocalReadExpression { Variable.IsManagedReference: true }:
                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                    EmitIndirectAssignment(target, assignment.Value);
                    return;

                case BoundLocalReadExpression local:
                    EmitExpression(assignment.Value);
                    Emit(OpCode.Dup, valueSlots);
                    Push(valueSlots);
                    Emit(OpCode.StLoc, PackSlotWidth(local.Variable.Slot, valueSlots));
                    Pop(valueSlots);
                    return;

                case BoundFieldReadExpression field:
                    EmitExpression(field.Receiver);
                    Emit(OpCode.Dup, 1);
                    Push(1);
                    EmitExpression(assignment.Value);
                    Emit(OpCode.StFld, PackSlotWidth(field.Field.Slot, field.Field.Type.SlotCount));
                    Pop(1 + valueSlots);
                    Emit(OpCode.LdFld, PackSlotWidth(field.Field.Slot, field.Field.Type.SlotCount));
                    Pop(1);
                    Push(field.Field.Type.SlotCount);
                    return;

                case BoundStaticFieldReadExpression staticField:
                    EmitExpression(assignment.Value);
                    Emit(OpCode.Dup, valueSlots);
                    Push(valueSlots);
                    Emit(OpCode.StSfld, StaticFieldOperand(staticField.Field));
                    Pop(valueSlots);
                    return;

                case BoundArrayIndexExpression index:
                    EmitExpression(index.Array);
                    EmitExpression(index.Index);
                    Emit(OpCode.Dup2);
                    Push(2);
                    EmitExpression(assignment.Value);
                    Emit(OpCode.StElem, Math.Max(1, index.Type.SlotCount));
                    Pop(2 + valueSlots);
                    Emit(OpCode.LdElem, Math.Max(1, index.Type.SlotCount));
                    Pop(2);
                    Push(index.Type.SlotCount);
                    return;

                case BoundCallExpression call when call.Method.IsAccessor && call.Method.AccessorFor?.Setter is { } setter:
                    // 调用 setter 后仍须保留赋值表达式的值。
                    var resultSlot = AllocateTemp(valueSlots, assignment.Type);
                    if (call.Receiver is not null)
                    {
                        EmitCallReceiver(setter, call.Receiver);
                    }
                    EmitExpression(assignment.Value);
                    Emit(OpCode.Dup, valueSlots);
                    Push(valueSlots);
                    Emit(OpCode.StLoc, PackSlotWidth(resultSlot, valueSlots));
                    Pop(valueSlots);
                    EmitAccessorCall(setter, valueSlots);
                    Pop(valueSlots + setter.ReceiverSlotCount);
                    Emit(OpCode.LdLoc, PackSlotWidth(resultSlot, valueSlots));
                    Push(valueSlots);
                    return;

                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "无法为赋值目标生成字节码。", assignment.Span);
                    return;
            }
        }

        private void EmitIncrement(BoundIncrementExpression increment, bool returnOldValue)
        {
            var op = BinaryOpCode(increment.Operator.Kind);
            if (increment.Target is BoundCallExpression property && property.Method.AccessorFor?.Setter is { } setter)
            {
                EmitPropertyCompoundAssignment(property, setter, increment.Value, op, returnOldValue);
                return;
            }

            if (increment.Target is not BoundLocalReadExpression { Variable: { IsManagedReference: false, Capture: null } })
            {
                EmitIndirectCompoundAssignment(increment.Target, increment.Value, op, returnOldValue);
                return;
            }

            if (returnOldValue) EmitExpression(increment.Target);
            EmitCompoundAssignment(new BoundCompoundAssignmentExpression
            {
                Target = increment.Target, Operator = increment.Operator, Value = increment.Value, Type = increment.Type, Span = increment.Span,
            });
            if (returnOldValue)
            {
                Emit(OpCode.Pop, increment.Type.SlotCount);
                Pop(increment.Type.SlotCount);
            }
        }

        private void EmitCompoundAssignment(BoundCompoundAssignmentExpression compound)
        {
            if (compound.Operator.Kind == BinaryKind.ConcatString)
            {
                if (compound.Target is BoundCallExpression property && property.Method.AccessorFor?.Setter is { } setter)
                    EmitPropertyCompoundAssignment(property, setter, compound.Value, OpCode.StringFormat);
                else
                    EmitIndirectCompoundAssignment(compound.Target, compound.Value, OpCode.StringFormat);
                return;
            }

            var resultSlots = compound.Type.SlotCount;
            var valueSlots = compound.Value.Type.SlotCount;
            var op = BinaryOpCode(compound.Operator.Kind);

            var target = compound.Target is BoundLocalReadExpression { Variable.Capture: not null } capturedLocal
                ? CapturedLocalField(capturedLocal) : compound.Target;
            switch (target)
            {
                case BoundStructFieldExpression field:
                    EmitStructFieldCompoundAssignment(field, compound.Value, op);
                    return;

                case BoundLocalReadExpression { Variable.IsManagedReference: true }:
                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                    EmitIndirectCompoundAssignment(target, compound.Value, op);
                    return;

                case BoundLocalReadExpression local:
                    Emit(OpCode.LdLoc, PackSlotWidth(local.Variable.Slot, local.Variable.Type.SlotCount));
                    Push(local.Variable.Type.SlotCount);
                    EmitExpression(compound.Value);
                    Emit(op);
                    Pop(local.Variable.Type.SlotCount + valueSlots);
                    Push(resultSlots);
                    if (local.Type.IsChar) EmitCharMask();
                    Emit(OpCode.Dup, resultSlots);
                    Push(resultSlots);
                    Emit(OpCode.StLoc, PackSlotWidth(local.Variable.Slot, valueSlots));
                    Pop(resultSlots);
                    return;

                case BoundFieldReadExpression field:
                    {
                        // 复合赋值需要保留接收者以便 StFld 后还能把结果留在栈上：
                        // 先用临时槽保存结果，再写入字段，最后从临时槽读回结果。
                        var fieldResultSlot = AllocateTemp(Math.Max(1, resultSlots), field.Field.Type);
                        EmitExpression(field.Receiver);
                        Emit(OpCode.Dup, 1);
                        Push(1);
                        Emit(OpCode.LdFld, PackSlotWidth(field.Field.Slot, field.Field.Type.SlotCount));
                        Pop(1);
                        Push(field.Field.Type.SlotCount);
                        EmitExpression(compound.Value);
                        Emit(op);
                        Pop(field.Field.Type.SlotCount + valueSlots);
                        Push(resultSlots);
                        Emit(OpCode.Dup, resultSlots);
                        Push(resultSlots);
                        Emit(OpCode.StLoc, PackSlotWidth(fieldResultSlot, resultSlots));
                        Pop(resultSlots);
                        Emit(OpCode.StFld, PackSlotWidth(field.Field.Slot, field.Field.Type.SlotCount));
                        Pop(1 + resultSlots);
                        Emit(OpCode.LdLoc, PackSlotWidth(fieldResultSlot, resultSlots));
                        Push(resultSlots);
                        return;
                    }

                case BoundStaticFieldReadExpression staticField:
                    Emit(OpCode.LdSfld, StaticFieldOperand(staticField.Field));
                    Push(staticField.Field.Type.SlotCount);
                    EmitExpression(compound.Value);
                    Emit(op);
                    Pop(staticField.Field.Type.SlotCount + valueSlots);
                    Push(resultSlots);
                    Emit(OpCode.Dup, resultSlots);
                    Push(resultSlots);
                    Emit(OpCode.StSfld, StaticFieldOperand(staticField.Field));
                    Pop(resultSlots);
                    return;

                case BoundArrayIndexExpression index:
                    var savedResult = AllocateTemp(resultSlots, compound.Type);
                    EmitExpression(index.Array);
                    EmitExpression(index.Index);
                    Emit(OpCode.Dup2);
                    Push(2);
                    Emit(OpCode.LdElem, Math.Max(1, index.Type.SlotCount));
                    Pop(2);
                    Push(index.Type.SlotCount);
                    EmitExpression(compound.Value);
                    Emit(op);
                    Pop(index.Type.SlotCount + valueSlots);
                    Push(resultSlots);
                    Emit(OpCode.Dup, resultSlots);
                    Push(resultSlots);
                    Emit(OpCode.StLoc, PackSlotWidth(savedResult, resultSlots));
                    Pop(resultSlots);
                    Emit(OpCode.StElem, Math.Max(1, index.Type.SlotCount));
                    Pop(2 + resultSlots);
                    Emit(OpCode.LdLoc, PackSlotWidth(savedResult, resultSlots));
                    Push(resultSlots);
                    return;

                case BoundCallExpression property when property.Method.AccessorFor?.Setter is { } setter:
                    EmitPropertyCompoundAssignment(property, setter, compound.Value, op);
                    return;

                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "复合赋值目标不可生成代码。", compound.Span);
                    return;
            }
        }

        private void EmitCallReceiver(MethodSymbol method, BoundExpression receiver)
        {
            if (method.HasManagedReceiver)
            {
                EmitManagedAddress(receiver, copyReadOnly: true);
            }
            else
            {
                EmitExpression(receiver);
                if (!receiver.Type.IsStruct) Emit(OpCode.CheckNotNull);
            }
        }

        private void EmitPropertyCompoundAssignment(BoundCallExpression property, MethodSymbol setter, BoundExpression value, OpCode op,
            bool returnOldValue = false)
        {
            var receiverWidth = setter.ReceiverSlotCount;
            var width = property.Type.SlotCount;
            if (property.Receiver is not null)
            {
                EmitCallReceiver(setter, property.Receiver);
                Emit(OpCode.Dup, receiverWidth);
                Push(receiverWidth);
            }

            EmitAccessorCall(property.Method.AccessorFor!.Getter!, 0);
            Pop(receiverWidth);
            Push(width);
            var resultSlot = AllocateTemp(width, property.Type);
            if (returnOldValue) SaveAssignmentResult(resultSlot, width);
            EmitCompoundOperator(op, value);
            if (property.Type.IsChar) EmitCharMask();
            if (!returnOldValue) SaveAssignmentResult(resultSlot, width);
            EmitAccessorCall(setter, width);
            Pop(receiverWidth + width);
            Emit(OpCode.LdLoc, PackSlotWidth(resultSlot, width));
            Push(width);
        }

        private void SaveAssignmentResult(int slot, int width)
        {
            Emit(OpCode.Dup, width);
            Push(width);
            Emit(OpCode.StLoc, PackSlotWidth(slot, width));
            Pop(width);
        }

        private void EmitIndirectAssignment(BoundExpression target, BoundExpression value)
        {
            var width = target.Type.SlotCount;
            var result = AllocateTemp(width, target.Type);
            EmitManagedAddress(target);
            EmitExpression(value);
            SaveAssignmentResult(result, width);
            Emit(OpCode.StIndirect, width);
            Pop(width + 2);
            Emit(OpCode.LdLoc, PackSlotWidth(result, width));
            Push(width);
        }

        private void EmitIndirectCompoundAssignment(BoundExpression target, BoundExpression value, OpCode op, bool returnOldValue = false)
        {
            var width = target.Type.SlotCount;
            var result = AllocateTemp(width, target.Type);
            EmitManagedAddress(target);
            Emit(OpCode.Dup2);
            Push(2);
            Emit(OpCode.LdIndirect, width);
            Pop(2);
            Push(width);
            if (returnOldValue) SaveAssignmentResult(result, width);
            EmitCompoundOperator(op, value);
            if (target.Type.IsChar) EmitCharMask();
            if (!returnOldValue) SaveAssignmentResult(result, width);
            Emit(OpCode.StIndirect, width);
            Pop(width + 2);
            Emit(OpCode.LdLoc, PackSlotWidth(result, width));
            Push(width);
        }

        private void EmitCompoundOperator(OpCode op, BoundExpression value)
        {
            if (op == OpCode.StringFormat)
            {
                var stringType = _owner.Compilation.StringType.Type;
                var previous = AllocateTemp(1, stringType);
                Emit(OpCode.StLoc, previous);
                Pop(1);
                EmitExpression(new BoundStringLiteralExpression { Value = "{0}{1}", Type = stringType, Span = value.Span });
                Emit(OpCode.LdLoc, previous);
                Push(1);
                EmitExpression(value);
                Emit(OpCode.StringFormat, 2);
                Pop(2);
            }
            else
            {
                EmitExpression(value);
                Emit(op);
                Pop(value.Type.SlotCount);
            }
        }

        private void EmitAccessorCall(MethodSymbol accessor, int argumentSlots)
        {
            if (accessor.IsStatic)
                Emit(OpCode.Call, _owner.MethodIndex(accessor));
            else if (accessor.IsVirtual && accessor.VirtualSlot >= 0)
                Emit(OpCode.CallSlot, accessor.VirtualSlot | (argumentSlots << 16));
            else
                Emit(OpCode.CallVirt, _owner.MethodIndex(accessor));
        }

        private void EmitStructFieldCompoundAssignment(BoundStructFieldExpression field, BoundExpression value, OpCode op, bool returnOldValue = false)
        {
            var (root, offset) = StructFieldRoot(field);
            var width = field.Type.SlotCount;
            OpCode load;
            OpCode store;
            int operand;
            int addressSlots = 0;
            switch (root)
            {
                case BoundLocalReadExpression { Variable.IsManagedReference: true }:
                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                case BoundReferenceAssignmentExpression:
                    EmitIndirectCompoundAssignment(field, value, op, returnOldValue);
                    return;
                case BoundLocalReadExpression local:
                    load = OpCode.LdLoc;
                    store = OpCode.StLoc;
                    operand = PackSlotWidth(local.Variable.Slot + offset, width);
                    break;
                case BoundStaticFieldReadExpression staticField:
                    load = OpCode.LdSfld;
                    store = OpCode.StSfld;
                    operand = PackSlotWidth(staticField.Field.DeclaringType.StaticSlotBase + staticField.Field.StaticSlot + offset, width);
                    break;
                case BoundFieldReadExpression instanceField:
                    EmitExpression(instanceField.Receiver);
                    Emit(OpCode.Dup, 1);
                    Push(1);
                    addressSlots = 1;
                    load = OpCode.LdFld;
                    store = OpCode.StFld;
                    operand = PackSlotWidth(instanceField.Field.Slot + offset, width);
                    break;
                case BoundArrayIndexExpression element:
                    EmitExpression(element.Array);
                    EmitExpression(element.Index);
                    Emit(OpCode.Dup2);
                    Push(2);
                    addressSlots = 2;
                    load = OpCode.LdElemField;
                    store = OpCode.StElemField;
                    operand = PackSlotWidth(offset, width);
                    break;
                default:
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "结构体字段缺少可写存储位置。", field.Span);
                    return;
            }

            Emit(load, operand);
            Pop(addressSlots);
            Push(width);
            var temporary = AllocateTemp(width, field.Type);
            if (returnOldValue)
            {
                Emit(OpCode.Dup, width);
                Push(width);
                Emit(OpCode.StLoc, PackSlotWidth(temporary, width));
                Pop(width);
            }
            EmitExpression(value);
            Emit(op);
            Pop(width + value.Type.SlotCount);
            Push(width);
            if (!returnOldValue)
            {
                Emit(OpCode.Dup, width);
                Push(width);
                Emit(OpCode.StLoc, PackSlotWidth(temporary, width));
                Pop(width);
            }
            Emit(store, operand);
            Pop(width + addressSlots);
            Emit(OpCode.LdLoc, PackSlotWidth(temporary, width));
            Push(width);
        }

        // ---------------------------------------------------------------- 调用与对象 ----------------------------------------------------------------

        private void EmitCall(BoundCallExpression call, bool preserveLocation = false)
        {
            // 数组返回值（如 string.Split 的 string[]）需要在类型表中登记数组类型，
            // 虚拟机执行内建方法时会按数组类型索引分配结果对象。
            if (call.Method.ReturnType.IsArray)
            {
                _owner.TypeIndex(call.Method.ReturnType);
            }

            var isInstance = call.Receiver is not null;
            var argumentSlots = call.Arguments.Sum(ArgumentWidth);
            var operandSlots = argumentSlots + (isInstance ? call.Method.ReceiverSlotCount : 0);

            if (isInstance)
            {
                EmitCallReceiver(call.Method, call.Receiver!);
            }

            foreach (var argument in call.Arguments)
            {
                EmitExpression(argument);
            }

            // $string_format(template, a1..aN) 直接映射到虚拟机的 StringFormat 指令（操作数为参数个数）。
            if (ReferenceEquals(call.Method, _owner.Compilation.RuntimeStringFormat))
            {
                Emit(OpCode.StringFormat, call.Arguments.Count - 1);
                Pop(operandSlots);
                if (!call.Method.ReturnType.IsVoid)
                {
                    Push(call.Method.ReturnType.SlotCount);
                }

                return;
            }

            if (ReferenceEquals(call.Method, _owner.Compilation.RuntimeAssert))
            {
                Emit(OpCode.Assert);
                Pop(1);
                return;
            }

            if (call.Method.IsStatic)
            {
                Emit(OpCode.Call, _owner.MethodIndex(call.Method));
            }
            else if (call.IsVirtualCall && call.Method.VirtualSlot >= 0)
            {
                if (call.Method.VirtualSlot > ushort.MaxValue || argumentSlots > ushort.MaxValue)
                {
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "虚方法槽或参数槽数超出字节码范围。", call.Span);
                }

                Emit(OpCode.CallSlot, call.Method.VirtualSlot | (argumentSlots << 16));
            }
            else
            {
                Emit(OpCode.CallVirt, _owner.MethodIndex(call.Method));
            }

            Pop(operandSlots);
            EmitCallResult(call.Method.ReturnsByReference, call.Type.SlotCount, preserveLocation);
        }

        private void EmitNewObject(BoundNewObjectExpression newObject)
        {
            // 经典 .NET 语义：先压入构造函数实参，NewObj 分配对象、把接收者插到实参之下并直接执行构造函数，
            // 构造完成后栈上只剩对象引用。
            foreach (var argument in newObject.Arguments)
            {
                EmitExpression(argument);
            }

            var argumentSlots = newObject.Arguments.Sum(ArgumentWidth);
            Emit(OpCode.NewObj, _owner.MethodIndex(newObject.Constructor));
            Pop(argumentSlots);
            Push(1);

            foreach (var initializer in newObject.Initializers)
            {
                Emit(OpCode.Dup, 1);
                Push(1);
                EmitExpression(initializer.Value);
                if (initializer.Target is BoundFieldReadExpression field)
                {
                    Emit(OpCode.StFld, PackSlotWidth(field.Field.Slot, field.Field.Type.SlotCount));
                }
                else if (initializer.Target is BoundCallExpression { Method.AccessorFor.Setter: { } setter })
                {
                    EmitAccessorCall(setter, initializer.Value.Type.SlotCount);
                }
                else
                {
                    _owner.Error(DiagnosticCodes.InvalidBytecode, "对象初始化器目标必须是实例字段或可写属性。", initializer.Span);
                }
                Pop(1 + initializer.Value.Type.SlotCount);
            }
        }

        private void EmitNewDelegate(BoundNewDelegateExpression expression)
        {
            if (expression.Receiver is null)
            {
                Emit(OpCode.LdcNull);
                Push(1);
            }
            else EmitExpression(expression.Receiver);

            var methodIndex = _owner.MethodIndex(expression.Method);
            var typeIndex = _owner.TypeIndex(expression.Type);
            if ((uint)methodIndex > ushort.MaxValue || (uint)typeIndex > ushort.MaxValue)
                _owner.Error(DiagnosticCodes.InvalidBytecode, "委托方法或类型索引超出范围。", expression.Span);
            Emit(OpCode.NewDelegate, methodIndex | (typeIndex << 16));
            Pop(1);
            Push(1);
        }

        private void EmitDelegateCall(BoundDelegateCallExpression expression, bool preserveLocation = false)
        {
            EmitExpression(expression.Delegate);
            foreach (var argument in expression.Arguments) EmitExpression(argument);
            var argumentSlots = expression.Arguments.Sum(ArgumentWidth);
            Emit(OpCode.InvokeDelegate, argumentSlots);
            Pop(argumentSlots + 1);
            EmitCallResult(expression.ReturnsByReference, expression.Type.SlotCount, preserveLocation);
        }

        private void EmitCallResult(bool returnsByReference, int valueWidth, bool preserveLocation)
        {
            if (returnsByReference && !preserveLocation) Emit(OpCode.LdIndirect, valueWidth);
            Push(returnsByReference && preserveLocation ? 2 : valueWidth);
        }

        private static int ArgumentWidth(BoundExpression argument) => argument is BoundReferenceArgumentExpression ? 2 : argument.Type.SlotCount;

        /// <summary>生成 params 实参数组：创建数组后逐个写入元素，最后栈顶保留数组引用。</summary>
        private void EmitParamsArray(BoundParamsArrayExpression paramsArray)
        {
            var elementSlots = Math.Max(1, paramsArray.ElementType.SlotCount);
            Emit(OpCode.LdcI4, paramsArray.Elements.Count);
            Push(1);
            Emit(OpCode.NewArr, _owner.TypeIndex(paramsArray.Type));
            Pop(1);
            Push(1);

            for (var i = 0; i < paramsArray.Elements.Count; i++)
            {
                Emit(OpCode.Dup, 1);
                Push(1);
                Emit(OpCode.LdcI4, i);
                Push(1);
                EmitExpression(paramsArray.Elements[i]);
                Emit(OpCode.StElem, elementSlots);
                Pop(2 + elementSlots);
            }
        }

        private void EmitConversion(BoundConversionExpression conversion)
        {
            EmitExpression(conversion.Operand);
            var from = conversion.Operand.Type;
            var to = conversion.Type;

            switch (conversion.Kind)
            {
                case ConversionKind.IntToFloat:
                    Emit(OpCode.ConvI4F8);
                    Pop(from.SlotCount);
                    Push(to.SlotCount);
                    return;

                case ConversionKind.FloatToInt:
                    Emit(OpCode.ConvF8I4);
                    Pop(from.SlotCount);
                    Push(to.SlotCount);
                    return;

                case ConversionKind.IntToChar:
                    EmitCharMask();
                    return;
                case ConversionKind.CharToInt:
                case ConversionKind.EnumConversion:
                    // char 与 int 在求值栈上都占一个槽位，且 char 以整数保存。
                    return;

                default:
                    Emit(OpCode.Conv, (int)ToConversionOp(conversion.Kind) |
                        _owner.TypeIndex(conversion.Kind == ConversionKind.BoxValue ? from : to) << 8);
                    Pop(from.SlotCount);
                    Push(to.SlotCount);
                    return;
            }
        }

        private void EmitCharMask()
        {
            Emit(OpCode.LdcI4, ushort.MaxValue);
            Push(1);
            Emit(OpCode.AndI4);
            Pop(1);
        }

        private static ConversionOp ToConversionOp(ConversionKind kind) => kind switch
        {
            ConversionKind.CastArray => ConversionOp.CastArray,
            ConversionKind.AsReference => ConversionOp.AsReference,
            ConversionKind.BoxValue => ConversionOp.BoxValue,
            ConversionKind.UnboxValue => ConversionOp.UnboxValue,
            _ => ConversionOp.CastReference,
        };
    }

    // ================================================================== 运行时辅助方法 ==================================================================

    /// <summary>生成 $print_*、$assert、运行时异常方法的方法体（其余由虚拟机直接实现）。</summary>
    private static class RuntimeHelpers
    {
        internal static MethodBody Emit(MethodSymbol method)
        {
            var instructions = new List<Instruction>();
            void Add(OpCode op, int operand = 0) => instructions.Add(new Instruction(op, operand, 0));

            switch (method.Intrinsic)
            {
                case IntrinsicKind.PrintInt:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Print, (int)ValueKindCode.Int);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.PrintFloat:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Print, (int)ValueKindCode.Float);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.PrintChar:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Print, (int)ValueKindCode.Char);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.PrintBool:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Print, (int)ValueKindCode.Bool);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.PrintString:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Print, (int)ValueKindCode.String);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.Assert:
                    Add(OpCode.LdArg, 0);
                    Add(OpCode.Assert);
                    Add(OpCode.Ret);
                    break;
                case IntrinsicKind.DivZero:
                    Add(OpCode.ThrowRuntime, (int)RuntimeExceptionKind.DivideByZero);
                    break;
                case IntrinsicKind.StackOverflow:
                    Add(OpCode.ThrowRuntime, (int)RuntimeExceptionKind.StackOverflow);
                    break;
                case IntrinsicKind.NullReference:
                    Add(OpCode.ThrowRuntime, (int)RuntimeExceptionKind.NullReference);
                    break;
                case IntrinsicKind.IndexOutOfRange:
                    Add(OpCode.ThrowRuntime, (int)RuntimeExceptionKind.IndexOutOfRange);
                    break;
                default:
                    Add(OpCode.Ret);
                    break;
            }

            return new MethodBody
            {
                Name = method.QualifiedName,
                ReturnType = method.ReturnType,
                Parameters = method.Parameters,
                IsStatic = true,
                Instructions = instructions,
                LocalSlotCount = method.Parameters.Sum(p => p.Type.SlotCount),
                MaxStack = 4,
                ExceptionClauses = Array.Empty<ExceptionClause>(),
            };
        }
    }
}
