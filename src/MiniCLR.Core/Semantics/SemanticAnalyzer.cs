using System.Text;
using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>
/// 语义分析器：把解析树转换为绑定树（<see cref="BoundStatement"/> / <see cref="BoundExpression"/>）。
/// 职责：
///  - 名字解析（局部变量 → 参数 → 字段 → 静态字段 → 类型名）；
///  - 类型检查、隐式 / 显式转换、常量折叠；
///  - 方法解析与可见性检查；
///  - 把语言层面的操作（print、字符串插值、foreach、try / throw 等）展开为运行时方法调用。
/// </summary>
internal sealed class SemanticAnalyzer
{
    private readonly Compilation _compilation;
    private readonly DiagnosticBag _diagnostics;

    internal SemanticAnalyzer(Compilation compilation, DiagnosticBag diagnostics)
    {
        _compilation = compilation;
        _diagnostics = diagnostics;
    }

    /// <summary>绑定后的方法：方法体 + 栈帧布局 + 栈需求统计。</summary>
    internal sealed class BoundMethod
    {
        public required MethodSymbol Method { get; init; }

        public required BoundBlockStatement Body { get; init; }

        /// <summary>栈帧中局部区需要的槽位数（不含 this 与参数）。</summary>
        public required int LocalSlotCount { get; init; }

        /// <summary>局部区中槽位映射：槽位 → 变量名（调试器展示用）。</summary>
        public required IReadOnlyDictionary<int, string> SlotNames { get; init; }
    }

    /// <summary>绑定程序入口（顶层语句）。</summary>
    internal BoundMethod BindEntryPoint(ProgramNode program)
    {
        var span = program.Span;
        var entry = new MethodSymbol(_compilation.ObjectType, MethodSymbol.EntryPointName, TypeSymbol.Void, isStatic: true)
        {
            Body = null,
            IsUserCode = true,
            Span = span,
        };
        _compilation.EntryPoint = entry;

        var binder = new MethodBinder(this, entry);
        var statements = binder.BindStatements(program.TopLevelStatements);
        return binder.Finish(statements, span);
    }

        /// <summary>绑定所有类方法（含编译器合成的方法），以及程序入口。</summary>
    internal void BindAll(ProgramNode program)
    {
        var entry = BindEntryPoint(program);
        _compilation.BoundMethodBodies[entry.Method] = entry;

        foreach (var type in _compilation.OrderedTypes)
        {
            if (type.IsInterface)
            {
                continue;
            }

            foreach (var method in type.Methods.Values)
            {
                if (method.Body is null || _compilation.BoundMethodBodies.ContainsKey(method))
                {
                    continue;
                }

                var binder = new MethodBinder(this, method);
                var body = binder.BindStatements(method.Body.Statements);
                _compilation.BoundMethodBodies[method] = binder.Finish(body, method.Body.Span);

                // 非 void 方法必须保证有返回值。
                if (!method.ReturnType.IsVoid &&
                    !method.IsIntrinsic &&
                    !method.IsAccessor &&
                    !EndsWithReturn(body))
                {
                    Error(
                        DiagnosticCodes.MissingReturn,
                        "方法 '" + method.Name + "' 声明返回 " + method.ReturnType + "，但并非所有路径都返回了值。",
                        method.Body.Span);
                }

                if (method.IsConstructor && method.IsUserCode)
                {
                    ValidateConstructor(method);
                }
            }
        }

        ValidatePrivateMethodUsage(program);
    }

    /// <summary>构造函数的第一条语句必须是 base(...)（或隐式调用基类无参构造函数）。</summary>
    private void ValidateConstructor(MethodSymbol method)
    {
        if (!_compilation.BoundMethodBodies.TryGetValue(method, out var bound))
        {
            return;
        }

        var first = bound.Body.Statements.FirstOrDefault();
        var isBaseCall = first is BoundExpressionStatement { Expression: BoundCallExpression call } &&
                         (call.Method.IsBaseConstructor || call.Method.IsConstructor);

        if (!isBaseCall && method.DeclaringType.BaseType?.Constructor?.Parameters.Count > 0)
        {
            Error(
                DiagnosticCodes.ConstructorViolation,
                "构造函数的第一条语句必须调用基类构造函数 base(...)（基类构造函数需要参数）。",
                method.Span);
        }
    }

    /// <summary>检查程序入口中引用了哪些私有方法（用于「未使用私有方法」警告之外的统计）。</summary>
    /// <summary>
    /// 判断语句序列是否保证以 return / throw 结束（保守近似：if/else 两支都结束才算结束）。
    /// </summary>
    private static bool EndsWithReturn(BoundStatement statement) => statement switch
    {
        BoundReturnStatement or BoundThrowStatement => true,
        BoundBlockStatement block => block.Statements.Count > 0 && EndsWithReturn(block.Statements[^1]),
        BoundIfStatement { Else: { } otherwise } branch => EndsWithReturn(branch.Then) && EndsWithReturn(otherwise),
        BoundTryStatement attempt =>
            (attempt.FinallyBlock is { } cleanup && EndsWithReturn(cleanup)) ||
            (EndsWithReturn(attempt.TryBlock) && (attempt.CatchBlock is null || EndsWithReturn(attempt.CatchBlock))),
        BoundSwitchStatement switchStatement =>
            switchStatement.Sections.Any(s => s.IsDefault) &&
            switchStatement.Sections.All(s => s.Body.Statements.Count > 0 && EndsWithReturn(s.Body.Statements[^1])),
        _ => false,
    };

    private void ValidatePrivateMethodUsage(ProgramNode program)
    {
        _ = program;
    }

    internal void Error(string code, string message, SourceSpan span) =>
        _diagnostics.ReportError(code, message, span, CompilationStage.SemanticAnalysis);

    internal void Warning(string code, string message, SourceSpan span) =>
        _diagnostics.ReportWarning(code, message, span, CompilationStage.SemanticAnalysis);

    // ================================================================== 方法绑定 ==================================================================

    private sealed class MethodBinder
    {
        private readonly SemanticAnalyzer _analyzer;
        private readonly Compilation _compilation;
        private readonly MethodSymbol _method;
        private readonly List<Scope> _scopes = new();
        private readonly Dictionary<int, string> _slotNames = new();
        private int _nextSlot;
        private readonly Stack<int> _loopFinallyDepths = new();
        private readonly Stack<int> _breakFinallyDepths = new();
        private int _finallyDepth;

        public MethodBinder(SemanticAnalyzer analyzer, MethodSymbol method)
        {
            _analyzer = analyzer;
            _compilation = analyzer._compilation;
            _method = method;
            _scopes.Add(new Scope());

            if (!method.IsStatic)
            {
                // 实例方法的槽位 0 是 this。
                _nextSlot = 1;
                _slotNames[0] = "this";
            }

            foreach (var parameter in method.Parameters)
            {
                var local = new LocalVariableSymbol(parameter.Name, parameter.Type, _nextSlot, isReadOnly: false, isParameter: true, parameter.Span);
                _slotNames[_nextSlot] = parameter.Name;
                _nextSlot += parameter.Type.SlotCount;
                _scopes[0].Declare(local);
            }
        }

        private static int ArgumentSlotsOf(MethodSymbol method)
        {
            var slots = method.IsStatic ? 0 : 1;
            foreach (var parameter in method.Parameters)
            {
                slots += parameter.Type.SlotCount;
            }

            return slots;
        }
        public BoundMethod Finish(BoundBlockStatement body, SourceSpan span) => new()
        {
            Method = _method,
            Body = body,
            LocalSlotCount = _nextSlot - ArgumentSlotsOf(_method),
            SlotNames = _slotNames,
        };

        private void Error(string code, string message, SourceSpan span) =>
            _analyzer.Error(code, message, span);

        private void Warning(string code, string message, SourceSpan span) =>
            _analyzer.Warning(code, message, span);

        // ---------------------------------------------------------------- 语句 ----------------------------------------------------------------

        public BoundBlockStatement BindStatements(IReadOnlyList<Statement> statements)
        {
            var bound = new List<BoundStatement>();
            foreach (var statement in statements)
            {
                var item = BindStatement(statement);
                if (item != null)
                {
                    bound.Add(item);
                }
            }

            return new BoundBlockStatement
            {
                Statements = bound,
                Span = statements.Count > 0 ? statements[0].Span : _method.Span,
            };
        }

        private BoundBlockStatement BindBlock(BlockStatement block)
        {
            PushScope();
            var result = BindStatements(block.Statements);
            PopScope();
            return new BoundBlockStatement { Statements = result.Statements, Span = block.Span };
        }

        private BoundStatement? BindStatement(Statement statement)
        {
            switch (statement)
            {
                case BlockStatement block:
                    return BindBlock(block);

                case VariableDeclarationStatement declaration:
                    return BindVariableDeclaration(declaration);

                case ExpressionStatement expressionStatement:
                    {
                        var expression = BindExpression(expressionStatement.Expression);
                        if (expression is null)
                        {
                            return null;
                        }

                        return new BoundExpressionStatement { Expression = expression, Span = expressionStatement.Span };
                    }

                case IfStatement ifStatement:
                    {
                        var condition = BindCondition(ifStatement.Condition, "if");
                        var then = BindStatement(ifStatement.Then) ?? new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = ifStatement.Then.Span };
                        var otherwise = ifStatement.Else != null ? BindStatement(ifStatement.Else) : null;
                        return new BoundIfStatement { Condition = condition, Then = then, Else = otherwise, Span = ifStatement.Span };
                    }

                case SwitchStatement switchStatement:
                    return BindSwitch(switchStatement);

                case WhileStatement whileStatement:
                    {
                        var condition = BindCondition(whileStatement.Condition, "while");
                        _loopFinallyDepths.Push(_finallyDepth);
                        _breakFinallyDepths.Push(_finallyDepth);
                        var body = BindStatement(whileStatement.Body) ?? new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = whileStatement.Body.Span };
                        _loopFinallyDepths.Pop();
                        _breakFinallyDepths.Pop();
                        return new BoundWhileStatement { Condition = condition, Body = body, Span = whileStatement.Span };
                    }

                case ForStatement forStatement:
                    {
                        PushScope();
                        var initializer = forStatement.Initializer != null ? BindStatement(forStatement.Initializer) : null;
                        var condition = forStatement.Condition != null ? BindCondition(forStatement.Condition, "for") : null;
                        var increment = forStatement.Increment != null ? BindExpression(forStatement.Increment) : null;
                        _loopFinallyDepths.Push(_finallyDepth);
                        _breakFinallyDepths.Push(_finallyDepth);
                        var body = BindStatement(forStatement.Body) ?? new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = forStatement.Body.Span };
                        _loopFinallyDepths.Pop();
                        _breakFinallyDepths.Pop();
                        PopScope();
                        return new BoundForStatement
                        {
                            Initializer = initializer,
                            Condition = condition,
                            Increment = increment,
                            Body = body,
                            Span = forStatement.Span,
                        };
                    }

                case ForeachStatement foreachStatement:
                    return BindForeach(foreachStatement);

                case ReturnStatement returnStatement:
                    {
                        if (_finallyDepth > 0)
                        {
                            Error(DiagnosticCodes.ControlFlowViolation, "不能在 finally 块中 return。", returnStatement.Span);
                        }

                        var expected = _method.ReturnType;
                        if (expected.IsVoid)
                        {
                            if (returnStatement.Value != null)
                            {
                                Error(DiagnosticCodes.InvalidReturn, "void 方法不能返回值。", returnStatement.Span);
                                BindExpression(returnStatement.Value);
                            }

                            return new BoundReturnStatement { Span = returnStatement.Span };
                        }

                        if (returnStatement.Value is null)
                        {
                            Error(DiagnosticCodes.InvalidReturn, "方法必须返回 " + expected + " 类型的值。", returnStatement.Span);
                            return new BoundReturnStatement { Span = returnStatement.Span };
                        }

                        var value = BindExpression(returnStatement.Value);
                        var converted = value is null ? null : BindImplicitConversion(value, expected, returnStatement.Value.Span, "返回值");
                        return new BoundReturnStatement { Expression = converted, Span = returnStatement.Span };
                    }

                case BreakStatement breakStatement:
                    CheckControlTransfer(_breakFinallyDepths, "break", "循环或 switch", breakStatement.Span);
                    return new BoundBreakStatement { Span = breakStatement.Span };

                case ContinueStatement continueStatement:
                    CheckControlTransfer(_loopFinallyDepths, "continue", "循环", continueStatement.Span);
                    return new BoundContinueStatement { Span = continueStatement.Span };

                case ThrowStatement throwStatement:
                    {
                        var value = BindExpression(throwStatement.Value);
                        if (value is null)
                        {
                            return null;
                        }

                        if (value.Type.IsErrorType())
                        {
                            return new BoundThrowStatement { Expression = value, Span = throwStatement.Span };
                        }

                        var classInfo = value.Type.ClassInfo;
                        var isException = classInfo is not null && ClassHierarchy.IsDerivedFrom(classInfo, _compilation.ExceptionType);
                        if (!isException)
                        {
                            Error(DiagnosticCodes.TypeMismatch, "throw 的表达式必须是 exception 派生类型的对象，实际类型为 " + value.Type + "。", throwStatement.Span);
                        }

                        return new BoundThrowStatement { Expression = value, Span = throwStatement.Span };
                    }

                case TryStatement tryStatement:
                    return BindTry(tryStatement);

                case EmptyStatement:
                    return null;

                default:
                    Error(DiagnosticCodes.UnexpectedToken, "不支持的语句。", statement.Span);
                    return null;
            }
        }

        private void CheckControlTransfer(Stack<int> scopes, string keyword, string context, SourceSpan span)
        {
            if (!scopes.TryPeek(out var targetFinallyDepth))
            {
                Error(DiagnosticCodes.ControlFlowViolation, keyword + " 只能出现在" + context + "中。", span);
            }
            else if (targetFinallyDepth < _finallyDepth)
            {
                Error(DiagnosticCodes.ControlFlowViolation, "不能使用 " + keyword + " 跳出 finally 块。", span);
            }
        }

        private BoundVariableDeclaration? BindVariableDeclaration(VariableDeclarationStatement declaration)
        {
            var type = ResolveType(declaration.Type);
            if (type is null)
            {
                return null;
            }

            if (type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, "变量不能声明为 void 类型。", declaration.Span);
                return null;
            }

            if (CurrentScope.TryGet(declaration.Name, out _))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "当前作用域中已经定义了变量 '" + declaration.Name + "'。", declaration.Span);
                return null;
            }

            BoundExpression? initializer = null;
            if (declaration.Initializer != null)
            {
                var value = BindExpression(declaration.Initializer);
                if (value is not null)
                {
                    initializer = BindImplicitConversion(value, type, declaration.Initializer.Span, "变量 '" + declaration.Name + "' 的初始值");
                }
            }
            else if (declaration.IsConst)
            {
                Error(DiagnosticCodes.ConstMustBeConstant, "常量 '" + declaration.Name + "' 必须有初始值。", declaration.Span);
            }

            if (declaration.IsConst && initializer is not null &&
                initializer is not (BoundLiteralExpression or BoundStringLiteralExpression or BoundNullExpression))
            {
                Error(DiagnosticCodes.ConstMustBeConstant, "常量 '" + declaration.Name + "' 的初始值必须是字面量常量。", declaration.Span);
            }

            var local = AllocateLocal(declaration.Name, type, isReadOnly: declaration.IsConst, declaration.Span);
            return new BoundVariableDeclaration { Variable = local, Initializer = initializer, Span = declaration.Span };
        }

        private LocalVariableSymbol AllocateLocal(string name, TypeSymbol type, bool isReadOnly, SourceSpan span)
        {
            var local = new LocalVariableSymbol(name, type, _nextSlot, isReadOnly, isParameter: false, span);
            _slotNames[_nextSlot] = name;
            _nextSlot += type.SlotCount;
            CurrentScope.Declare(local);
            return local;
        }

        private BoundStatement BindForeach(ForeachStatement statement)
        {
            var elementType = ResolveType(statement.ElementType);
            if (elementType is null)
            {
                return new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Span };
            }

            var iterable = BindExpression(statement.Iterable);
            if (iterable is null)
            {
                return new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Span };
            }

            var isString = false;
            if (!iterable.Type.IsErrorType())
            {
                if (iterable.Type.IsArray)
                {
                    var arrayElement = iterable.Type.ElementType!;
                    if (!elementType.IsAssignableFrom(arrayElement))
                    {
                        Error(
                            DiagnosticCodes.TypeMismatch,
                            "foreach 的元素类型 " + elementType + " 与数组元素类型 " + arrayElement + " 不兼容。",
                            statement.Span);
                    }
                }
                else if (iterable.Type.IsString)
                {
                    isString = true;
                    if (!elementType.IsChar)
                    {
                        Error(DiagnosticCodes.TypeMismatch, "遍历字符串时元素类型必须是 char。", statement.Span);
                    }
                }
                else
                {
                    Error(DiagnosticCodes.TypeMismatch, "foreach 只能遍历数组或字符串，实际类型为 " + iterable.Type + "。", statement.Span);
                }
            }

            // foreach 的隐藏下标变量 + 用户声明的迭代变量放在同一作用域。
            PushScope();
            var indexVariable = AllocateLocal("$i", TypeSymbol.Int, isReadOnly: false, statement.Span);
            var variable = AllocateLocal(statement.Variable, elementType, isReadOnly: false, statement.Span);
            _loopFinallyDepths.Push(_finallyDepth);
            _breakFinallyDepths.Push(_finallyDepth);
            var body = BindStatement(statement.Body) ?? new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Body.Span };
            _loopFinallyDepths.Pop();
            _breakFinallyDepths.Pop();
            PopScope();

            return new BoundForeachStatement
            {
                Variable = variable,
                IndexVariable = indexVariable,
                Iterable = iterable,
                Body = body,
                IsString = isString,
                Span = statement.Span,
            };
        }

        private BoundStatement BindSwitch(SwitchStatement statement)
        {
            var value = BindExpression(statement.Value);
            if (value is null)
            {
                return new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Span };
            }

            var switchType = value.Type;
            var isString = switchType.IsString;
            if (!isString && !switchType.IsInt && !switchType.IsChar && !switchType.IsBool && !switchType.IsErrorType())
            {
                Error(DiagnosticCodes.TypeMismatch, "switch 的表达式必须是 int、char、bool 或 string，实际为 " + switchType + "。", statement.Value.Span);
            }

            if (switchType.IsChar)
            {
                // char 与 int 在栈上都占 1 槽，统一按 int 比较。
                value = Convert(value, TypeSymbol.Int);
                switchType = TypeSymbol.Int;
            }

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var hasDefault = false;
            var sections = new List<BoundSwitchSection>();

            foreach (var sectionAst in statement.Sections)
            {
                if (sectionAst.IsDefault)
                {
                    if (hasDefault)
                    {
                        Error(DiagnosticCodes.ControlFlowViolation, "switch 语句只能有一个 default 分支。", sectionAst.Span);
                    }

                    hasDefault = true;
                }

                var labels = new List<BoundExpression>();
                foreach (var labelAst in sectionAst.Labels)
                {
                    var label = BindExpression(labelAst);
                    if (label is null)
                    {
                        continue;
                    }

                    if (switchType.IsErrorType())
                    {
                        labels.Add(label);
                        continue;
                    }

                    var constant = TryFoldSwitchConstant(label);
                    if (constant is null)
                    {
                        Error(DiagnosticCodes.ControlFlowViolation, "case 标签必须是编译期常量。", labelAst.Span);
                        continue;
                    }

                    string key;
                    if (isString)
                    {
                        if (!label.Type.IsString && !label.Type.IsErrorType())
                        {
                            Error(DiagnosticCodes.TypeMismatch, "case 标签类型 " + label.Type + " 与 switch 表达式类型 string 不匹配。", labelAst.Span);
                            continue;
                        }

                        if (constant is not string text)
                        {
                            Error(DiagnosticCodes.ControlFlowViolation, "case 标签必须是编译期常量。", labelAst.Span);
                            continue;
                        }

                        key = "s:" + text;
                    }
                    else if (switchType.IsBool)
                    {
                        if (!label.Type.IsBool && !label.Type.IsErrorType())
                        {
                            Error(DiagnosticCodes.TypeMismatch, "case 标签类型 " + label.Type + " 与 switch 表达式类型 bool 不匹配。", labelAst.Span);
                            continue;
                        }

                        key = "b:" + ((constant is bool flag && flag) ? "1" : "0");
                    }
                    else
                    {
                        int intValue;
                        if (constant is char character)
                        {
                            intValue = character;
                            label = Convert(label, TypeSymbol.Int);
                        }
                        else if (constant is int number)
                        {
                            intValue = number;
                        }
                        else
                        {
                            Error(DiagnosticCodes.TypeMismatch, "case 标签必须是整数（或 char）常量，实际类型为 " + label.Type + "。", labelAst.Span);
                            continue;
                        }

                        if (label.Type.IsChar)
                        {
                            label = Convert(label, TypeSymbol.Int);
                        }
                        else if (!label.Type.IsInt && !label.Type.IsErrorType())
                        {
                            Error(DiagnosticCodes.TypeMismatch, "case 标签类型 " + label.Type + " 与 switch 表达式类型 " + switchType + " 不匹配。", labelAst.Span);
                            continue;
                        }

                        key = "i:" + intValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (!seenKeys.Add(key))
                    {
                        Error(DiagnosticCodes.ControlFlowViolation, "switch 语句中存在重复的 case 标签值。", labelAst.Span);
                    }

                    labels.Add(label);
                }

                PushScope();
                _breakFinallyDepths.Push(_finallyDepth);
                var statements = BindStatements(sectionAst.Statements);
                _breakFinallyDepths.Pop();
                PopScope();
                var body = new BoundBlockStatement { Statements = statements.Statements, Span = sectionAst.Span };

                // C# 语义：非空分支不允许贯穿到下一个分支，必须以 break / return / throw / continue 结束。
                if (sectionAst.Statements.Count > 0 && !EndsWithSwitchTerminator(body))
                {
                    Error(
                        DiagnosticCodes.ControlFlowViolation,
                        "switch 分支必须以 break、return、throw 或 continue 结束（不允许贯穿到下一个 case）。",
                        sectionAst.Span);
                }

                sections.Add(new BoundSwitchSection
                {
                    Labels = labels,
                    IsDefault = sectionAst.IsDefault,
                    Body = body,
                    Span = sectionAst.Span,
                });
            }

            return new BoundSwitchStatement
            {
                Value = value,
                Sections = sections,
                Span = statement.Span,
            };
        }

        /// <summary>分支体是否以终止 switch 分支的跳转结束（break / continue / return / throw）。</summary>
        private static bool EndsWithSwitchTerminator(BoundStatement statement) => statement switch
        {
            BoundBreakStatement or BoundContinueStatement or BoundReturnStatement or BoundThrowStatement => true,
            BoundBlockStatement block => block.Statements.Count > 0 && EndsWithSwitchTerminator(block.Statements[^1]),
            BoundIfStatement { Else: { } otherwise } branch => EndsWithSwitchTerminator(branch.Then) && EndsWithSwitchTerminator(otherwise),
            BoundTryStatement attempt =>
                (attempt.FinallyBlock is { } cleanup && EndsWithReturn(cleanup)) ||
                (EndsWithSwitchTerminator(attempt.TryBlock) && (attempt.CatchBlock is null || EndsWithSwitchTerminator(attempt.CatchBlock))),
            _ => false,
        };

        /// <summary>尝试把 case 标签折叠为编译期常量。</summary>
        private static object? TryFoldSwitchConstant(BoundExpression expression) => expression switch
        {
            BoundLiteralExpression literal => literal.Value,
            BoundStringLiteralExpression text => text.Value,
            BoundConversionExpression { Kind: ConversionKind.CharToInt, Operand: BoundLiteralExpression { Value: char character } } => (int)character,
            BoundUnaryExpression { Operator: UnaryKind.NegateInt, Operand: BoundLiteralExpression { Value: int number } } => -number,
            BoundUnaryExpression { Operator: UnaryKind.BitwiseNotInt, Operand: BoundLiteralExpression { Value: int number } } => ~number,
            BoundUnaryExpression { Operator: UnaryKind.Identity, Operand: BoundLiteralExpression { Value: char character } } => (int)character,
            _ => null,
        };

        private BoundStatement BindTry(TryStatement statement)
        {
            var tryBlock = BindBlock(statement.TryBlock);

            LocalVariableSymbol? catchVariable = null;
            BoundBlockStatement? catchBlock = null;
            if (statement.CatchBlock is not null)
            {
                PushScope();
                if (statement.CatchVariable is not null)
                {
                    catchVariable = AllocateLocal(
                        statement.CatchVariable,
                        _compilation.ExceptionType.Type,
                        isReadOnly: false,
                        statement.CatchBlock.Span);
                }

                catchBlock = BindBlock(statement.CatchBlock);
                PopScope();
            }

            BoundBlockStatement? finallyBlock = null;
            if (statement.FinallyBlock is not null)
            {
                _finallyDepth++;
                finallyBlock = BindBlock(statement.FinallyBlock);
                _finallyDepth--;
            }

            return new BoundTryStatement
            {
                TryBlock = tryBlock,
                CatchVariable = catchVariable,
                CatchBlock = catchBlock,
                FinallyBlock = finallyBlock,
                Span = statement.Span,
            };
        }

        private BoundExpression BindCondition(Expression expression, string context)
        {
            var bound = BindExpression(expression);
            if (bound is null)
            {
                return falseLiteral(expression.Span);
            }

            if (!bound.Type.IsBool && !bound.Type.IsErrorType())
            {
                Error(DiagnosticCodes.TypeMismatch, context + " 的条件必须是 bool 类型，实际为 " + bound.Type + "。", expression.Span);
                return falseLiteral(expression.Span);
            }

            return bound;

            static BoundExpression falseLiteral(SourceSpan span) =>
                new BoundLiteralExpression { Value = false, Type = TypeSymbol.Bool, Span = span };
        }

        // ---------------------------------------------------------------- 表达式 ----------------------------------------------------------------

        private BoundExpression? BindExpression(Expression expression)
        {
            var bound = BindExpressionCore(expression);
            if (bound is null || bound.Type.IsErrorType())
            {
                return bound;
            }

            return ConstantFolder.Fold(bound, _compilation);
        }

        private BoundExpression? BindExpressionCore(Expression expression)
        {
            switch (expression)
            {
                case IntLiteralExpression literal:
                    return new BoundLiteralExpression { Value = literal.Value, Type = TypeSymbol.Int, Span = literal.Span };

                case FloatLiteralExpression literal:
                    return new BoundLiteralExpression { Value = literal.Value, Type = TypeSymbol.Float, Span = literal.Span };

                case StringLiteralExpression literal:
                    return new BoundStringLiteralExpression { Value = literal.Value, Type = _compilation.StringType.Type, Span = literal.Span };

                case CharLiteralExpression literal:
                    return new BoundLiteralExpression { Value = literal.Value, Type = TypeSymbol.Char, Span = literal.Span };

                case BoolLiteralExpression literal:
                    return new BoundLiteralExpression { Value = literal.Value, Type = TypeSymbol.Bool, Span = literal.Span };

                case NullLiteralExpression:
                    return new BoundNullExpression { Type = TypeSymbol.Null, Span = expression.Span };

                case IdentifierExpression identifier:
                    return BindIdentifier(identifier);

                case ThisExpression thisExpression:
                    return BindThis(thisExpression);

                case BaseExpression:
                    Error(DiagnosticCodes.AccessViolation, "base 只能用于 base.Method(...) 调用或 base(...) 构造调用。", expression.Span);
                    return null;

                case BaseConstructorCallExpression:
                    Error(DiagnosticCodes.ConstructorViolation, "base(...) 只能出现在构造函数中。", expression.Span);
                    return null;

                case BinaryExpression binary:
                    return BindBinary(binary);

                case UnaryExpression unary:
                    return BindUnary(unary);

                case PostfixExpression postfix:
                    return BindIncrementDecrement(postfix.Operand, postfix.IsIncrement, isPrefix: false, postfix.Span);

                case AssignmentExpression assignment:
                    return BindAssignment(assignment);

                case MemberAccessExpression memberAccess:
                    return BindMemberAccess(memberAccess);

                case CallExpression call:
                    return BindCall(call);

                case IndexExpression index:
                    return BindIndex(index);

                case NewExpression newExpression:
                    return BindNew(newExpression);

                case CastExpression cast:
                    return BindCast(cast);

                case IsExpression isExpression:
                    return BindIs(isExpression);

                case ConditionalExpression ternary:
                    Error(DiagnosticCodes.UnexpectedToken, "MiniCLR 不支持三元运算符，请改用 if/else。", ternary.Span);
                    BindExpression(ternary.Condition);
                    BindExpression(ternary.WhenTrue);
                    BindExpression(ternary.WhenFalse);
                    return null;

                default:
                    Error(DiagnosticCodes.UnexpectedToken, "不支持的表达式。", expression.Span);
                    return null;
            }
        }

        private BoundExpression BindThis(ThisExpression expression)
        {
            if (_method.IsStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "静态方法中不能使用 this。", expression.Span);
                return ErrorExpression(_method.DeclaringType.Type, expression.Span);
            }

            return new BoundThisExpression { Type = _method.DeclaringType.Type, Context = _method, Span = expression.Span };
        }

        private static BoundExpression ErrorExpression(TypeSymbol type, SourceSpan span) =>
            new BoundLiteralExpression { Value = null, Type = type, Span = span };

        private BoundExpression? BindIdentifier(IdentifierExpression identifier)
        {
            // 1. 局部变量 / 参数
            var local = LookupVariable(identifier.Name);
            if (local != null)
            {
                return new BoundLocalReadExpression { Variable = local, Type = local.Type, Span = identifier.Span };
            }

            // 2. 实例字段 / 属性（使用隐式 this）或静态字段 / 属性
            var member = ResolveImplicitMember(identifier.Name, identifier.Span);
            if (member != null)
            {
                return member;
            }

            // 3. 类型名：单独使用是非法的（需要 Type.Member 形式）。
            if (_compilation.FindType(identifier.Name) is { } typeInfo)
            {
                Error(DiagnosticCodes.UndefinedMember, "'" + identifier.Name + "' 是类型名，不能作为值使用（可用 Type.Member 访问静态成员）。", identifier.Span);
                return ErrorExpression(typeInfo.Type, identifier.Span);
            }

            Error(DiagnosticCodes.UndefinedVariable, "未定义的变量或字段 '" + identifier.Name + "'。", identifier.Span);
            return null;
        }

        /// <summary>解析简单名：实例方法内优先实例字段，其次属性；静态方法内只查静态字段 / 静态属性。</summary>
        private BoundExpression? ResolveImplicitMember(string name, SourceSpan span)
        {
            if (!_method.IsStatic)
            {
                var field = _method.DeclaringType.FindField(name, isStatic: false);
                if (field != null)
                {
                    if (field.IsConst && field.Declaration?.Initializer is null)
                    {
                        Error(DiagnosticCodes.ConstMustBeConstant, "常量 '" + name + "' 没有初始值。", span);
                    }

                    CheckAccess(field.Visibility, field.DeclaringType, span, "字段 '" + name + "'");
                    return new BoundFieldReadExpression
                    {
                        Receiver = ThisExpression(span),
                        Field = field,
                        Type = field.Type,
                        Span = span,
                    };
                }

                var property = _method.DeclaringType.FindProperty(name);
                if (property is { IsStatic: false, Getter: not null })
                {
                    CheckAccess(property.Visibility, property.DeclaringType, span, "属性 '" + name + "'");
                    return new BoundCallExpression
                    {
                        Method = property.Getter,
                        Receiver = ThisExpression(span),
                        Arguments = Array.Empty<BoundExpression>(),
                        IsVirtualCall = property.IsVirtual,
                        Type = property.Type,
                        Span = span,
                    };
                }
            }

            var staticField = _method.DeclaringType.FindField(name, isStatic: true);
            if (staticField != null)
            {
                CheckAccess(staticField.Visibility, staticField.DeclaringType, span, "字段 '" + name + "'");
                return new BoundStaticFieldReadExpression { Field = staticField, Type = staticField.Type, Span = span };
            }

            var staticProperty = _method.DeclaringType.FindProperty(name);
            if (staticProperty is { IsStatic: true, Getter: not null })
            {
                CheckAccess(staticProperty.Visibility, staticProperty.DeclaringType, span, "属性 '" + name + "'");
                return new BoundCallExpression
                {
                    Method = staticProperty.Getter,
                    Receiver = null,
                    Arguments = Array.Empty<BoundExpression>(),
                    IsVirtualCall = false,
                    Type = staticProperty.Type,
                    Span = span,
                };
            }

            return null;
        }

        private BoundExpression ThisExpression(SourceSpan span) =>
            new BoundThisExpression { Type = _method.DeclaringType.Type, Context = _method, Span = span };

        private BoundExpression BindUnary(UnaryExpression unary)
        {
            if (unary.Operator is UnaryOperator.PreIncrement or UnaryOperator.PreDecrement)
            {
                return BindIncrementDecrement(unary.Operand, unary.Operator == UnaryOperator.PreIncrement, isPrefix: true, unary.Span);
            }

            var operand = BindExpression(unary.Operand);
            if (operand is null)
            {
                return null!;
            }

            if (operand.Type.IsErrorType())
            {
                return operand;
            }

            if (operand.Type.IsChar)
            {
                operand = Convert(operand, TypeSymbol.Int);
            }

            switch (unary.Operator)
            {
                case UnaryOperator.Negate:
                    if (operand.Type.IsInt)
                    {
                        return new BoundUnaryExpression { Operator = UnaryKind.NegateInt, Operand = operand, Type = TypeSymbol.Int, Span = unary.Span };
                    }

                    if (operand.Type.IsFloat)
                    {
                        return new BoundUnaryExpression { Operator = UnaryKind.NegateFloat, Operand = operand, Type = TypeSymbol.Float, Span = unary.Span };
                    }

                    Error(DiagnosticCodes.InvalidOperandTypes, "一元负号需要数值操作数，实际为 " + operand.Type + "。", unary.Span);
                    return ErrorExpression(operand.Type, unary.Span);

                case UnaryOperator.Plus:
                    if (!operand.Type.IsNumeric)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "一元正号需要数值操作数，实际为 " + operand.Type + "。", unary.Span);
                    }

                    return new BoundUnaryExpression { Operator = UnaryKind.Identity, Operand = operand, Type = operand.Type, Span = unary.Span };

                case UnaryOperator.LogicalNot:
                    if (!operand.Type.IsBool)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "'!' 需要 bool 操作数，实际为 " + operand.Type + "。", unary.Span);
                    }

                    return new BoundUnaryExpression { Operator = UnaryKind.LogicalNot, Operand = operand, Type = TypeSymbol.Bool, Span = unary.Span };

                default:
                    if (!operand.Type.IsInt)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "'~' 需要 int 操作数，实际为 " + operand.Type + "。", unary.Span);
                    }

                    return new BoundUnaryExpression { Operator = UnaryKind.BitwiseNotInt, Operand = operand, Type = TypeSymbol.Int, Span = unary.Span };
            }
        }

        private BoundExpression BindIncrementDecrement(Expression targetExpression, bool isIncrement, bool isPrefix, SourceSpan span)
        {
            var target = BindExpression(targetExpression);
            if (target is null)
            {
                return null!;
            }

            if (!IsAssignable(target, targetExpression.Span, "++/--"))
            {
                return target;
            }

            if (target.Type.IsErrorType())
            {
                return target;
            }

            if (target.Type.IsChar)
            {
                var asInt = ConvertRead(target, TypeSymbol.Int);
                var one = new BoundLiteralExpression { Value = 1, Type = TypeSymbol.Int, Span = span };
                var op = BoundBinaryOperator.Create(isIncrement ? BinaryKind.AddInt : BinaryKind.SubtractInt, TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int);
                var updated = new BoundCompoundAssignmentExpression { Target = asInt, Operator = op, Value = one, Type = TypeSymbol.Int, Span = span };
                return new BoundConversionExpression { Operand = updated, Kind = ConversionKind.IntToChar, Type = TypeSymbol.Char, Span = span };
            }

            if (!target.Type.IsNumeric)
            {
                Error(DiagnosticCodes.InvalidOperandTypes, "'++'/'--' 只能用于数值类型，实际为 " + target.Type + "。", span);
                return target;
            }

            var type = target.Type;
            var kind = type.IsInt
                ? (isIncrement ? BinaryKind.AddInt : BinaryKind.SubtractInt)
                : (isIncrement ? BinaryKind.AddFloat : BinaryKind.SubtractFloat);
            var binaryOperator = BoundBinaryOperator.Create(kind, type, type, type, type);
            var literal = new BoundLiteralExpression { Value = type.IsInt ? (object)1 : 1.0, Type = type, Span = span };
            return new BoundIncrementExpression
            {
                Target = target,
                Operator = binaryOperator,
                Value = literal,
                IsPrefix = isPrefix,
                Type = type,
                Span = span,
            };
        }

        // ---------------------------------------------------------------- 二元运算 ----------------------------------------------------------------

        private BoundExpression BindBinary(BinaryExpression binary)
        {
            var left = BindExpression(binary.Left);
            var right = BindExpression(binary.Right);
            if (left is null || right is null)
            {
                return null!;
            }

            if (left.Type.IsErrorType() || right.Type.IsErrorType())
            {
                return ErrorExpression(binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual || binary.Operator is BinaryOperator.Less or BinaryOperator.LessEqual or BinaryOperator.Greater or BinaryOperator.GreaterEqual
                    ? TypeSymbol.Bool
                    : TypeSymbol.Int, binary.Span);
            }

            return BindBinaryOperator(binary.Operator, left, right, binary.Span);
        }

        private BoundExpression BindBinaryOperator(BinaryOperator op, BoundExpression left, BoundExpression right, SourceSpan span)
        {
            switch (op)
            {
                case BinaryOperator.LogicalAnd:
                case BinaryOperator.LogicalOr:
                    {
                        if (!left.Type.IsBool)
                        {
                            Error(DiagnosticCodes.InvalidOperandTypes, "逻辑运算符的左操作数必须是 bool，实际为 " + left.Type + "。", left.Span);
                        }

                        if (!right.Type.IsBool)
                        {
                            Error(DiagnosticCodes.InvalidOperandTypes, "逻辑运算符的右操作数必须是 bool，实际为 " + right.Type + "。", right.Span);
                        }

                        var kind = op == BinaryOperator.LogicalAnd ? BinaryKind.LogicalAnd : BinaryKind.LogicalOr;
                        return new BoundBinaryExpression
                        {
                            Operator = BoundBinaryOperator.Create(kind, TypeSymbol.Bool, TypeSymbol.Bool, TypeSymbol.Bool, TypeSymbol.Bool),
                            Left = left,
                            Right = right,
                            Type = TypeSymbol.Bool,
                            Span = span,
                        };
                    }

                case BinaryOperator.Coalesce:
                    {
                        if (!left.Type.IsReferenceLike && !left.Type.IsNullType())
                        {
                            Error(DiagnosticCodes.InvalidOperandTypes, "'??' 的左操作数必须是引用类型或数组，实际为 " + left.Type + "。", left.Span);
                            return ErrorExpression(right.Type, span);
                        }

                        var resultType = left.Type.IsNullType() ? right.Type : left.Type;
                        var convertedRight = BindImplicitConversion(right, resultType, right.Span, "'??' 的右操作数");
                        return new BoundBinaryExpression
                        {
                            Operator = BoundBinaryOperator.Create(BinaryKind.Coalesce, left.Type, convertedRight.Type, resultType, resultType),
                            Left = left,
                            Right = convertedRight,
                            Type = resultType,
                            Span = span,
                        };
                    }

                case BinaryOperator.Add when left.Type.IsString || right.Type.IsString:
                    return BindStringConcat(left, right, span);
            }

            if (left.Type.IsNullType() || right.Type.IsNullType())
            {
                if (op is BinaryOperator.Equal or BinaryOperator.NotEqual)
                {
                    // 与 null 比较是引用相等检查。
                    if (!left.Type.IsNullType() && !left.Type.IsReferenceLike)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes,
                            "类型 " + left.Type + " 是值类型，不能与 null 比较。",
                            span);
                        return ErrorExpression(TypeSymbol.Bool, span);
                    }

                    if (!right.Type.IsNullType() && !right.Type.IsReferenceLike)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes,
                            "类型 " + right.Type + " 是值类型，不能与 null 比较。",
                            span);
                        return ErrorExpression(TypeSymbol.Bool, span);
                    }

                    var nullKind = op == BinaryOperator.Equal ? BinaryKind.EqualReference : BinaryKind.NotEqualReference;
                    return new BoundBinaryExpression
                    {
                        Operator = BoundBinaryOperator.Create(nullKind, _compilation.ObjectType.Type, _compilation.ObjectType.Type, TypeSymbol.Bool, _compilation.ObjectType.Type),
                        Left = left,
                        Right = right,
                        Type = TypeSymbol.Bool,
                        Span = span,
                    };
                }

                Error(DiagnosticCodes.InvalidOperandTypes, "运算符 '" + OperatorText(op) + "' 的操作数不能是 null。", span);
                return ErrorExpression(TypeSymbol.Int, span);
            }

            // 引用类型上的 == / != 是引用相等。
            if (op is BinaryOperator.Equal or BinaryOperator.NotEqual && (left.Type.IsReferenceLike || right.Type.IsReferenceLike))
            {
                if (!left.Type.IsReferenceLike || !right.Type.IsReferenceLike)
                {
                    Error(DiagnosticCodes.InvalidOperandTypes,
                        "相等比较两侧必须是同一类别的类型，实际为 " + left.Type + " 与 " + right.Type + "。",
                        span);
                    return ErrorExpression(TypeSymbol.Bool, span);
                }

                var referenceKind = op == BinaryOperator.Equal ? BinaryKind.EqualReference : BinaryKind.NotEqualReference;
                return new BoundBinaryExpression
                {
                    Operator = BoundBinaryOperator.Create(referenceKind, _compilation.ObjectType.Type, _compilation.ObjectType.Type, TypeSymbol.Bool, _compilation.ObjectType.Type),
                    Left = left,
                    Right = right,
                    Type = TypeSymbol.Bool,
                    Span = span,
                };
            }

            // char 参与算术 / 比较时按 int 处理。
            if (left.Type.IsChar)
            {
                left = Convert(left, TypeSymbol.Int);
            }

            if (right.Type.IsChar)
            {
                right = Convert(right, TypeSymbol.Int);
            }

            // 数值提升：int 与 float 混合时提升为 float。
            if (left.Type.IsInt && right.Type.IsFloat)
            {
                left = Convert(left, TypeSymbol.Float);
            }
            else if (left.Type.IsFloat && right.Type.IsInt)
            {
                right = Convert(right, TypeSymbol.Float);
            }

            var isFloat = left.Type.IsFloat && right.Type.IsFloat;
            var isInt = left.Type.IsInt && right.Type.IsInt;
            var isBool = left.Type.IsBool && right.Type.IsBool;

            switch (op)
            {
                case BinaryOperator.Add:
                case BinaryOperator.Subtract:
                case BinaryOperator.Multiply:
                case BinaryOperator.Divide:
                case BinaryOperator.Modulo:
                case BinaryOperator.Power:
                    if (!isInt && !isFloat)
                    {
                        Error(
                            DiagnosticCodes.InvalidOperandTypes,
                            "运算符 '" + OperatorText(op) + "' 不支持 " + left.Type + " 与 " + right.Type + "（int 与 float 会自动提升；字符串拼接请至少一侧为 string）。",
                            span);
                        return ErrorExpression(TypeSymbol.Int, span);
                    }

                    if (op == BinaryOperator.Power)
                    {
                        // ** 只在 float 上定义：int ** int 提升为 float。
                        if (isInt)
                        {
                            left = Convert(left, TypeSymbol.Float);
                            right = Convert(right, TypeSymbol.Float);
                        }

                        return Make(BinaryKind.PowerFloat, left, right, TypeSymbol.Float, span);
                    }

                    // 编译期常量除以零：直接报错，避免生成必然抛异常的代码。
                    if (op is BinaryOperator.Divide or BinaryOperator.Modulo &&
                        right is BoundLiteralExpression { Value: 0 } &&
                        !isFloat)
                    {
                        Error(DiagnosticCodes.DivByZeroConstant, "运算符 '" + OperatorText(op) + "' 的右操作数是常量 0。", right.Span);
                        return ErrorExpression(TypeSymbol.Int, span);
                    }

                    var arithmetic = op switch
                    {
                        BinaryOperator.Add => isFloat ? BinaryKind.AddFloat : BinaryKind.AddInt,
                        BinaryOperator.Subtract => isFloat ? BinaryKind.SubtractFloat : BinaryKind.SubtractInt,
                        BinaryOperator.Multiply => isFloat ? BinaryKind.MultiplyFloat : BinaryKind.MultiplyInt,
                        BinaryOperator.Divide => isFloat ? BinaryKind.DivideFloat : BinaryKind.DivideInt,
                        _ => isFloat ? BinaryKind.ModuloFloat : BinaryKind.ModuloInt,
                    };
                    return Make(arithmetic, left, right, isFloat ? TypeSymbol.Float : TypeSymbol.Int, span);

                case BinaryOperator.Less:
                case BinaryOperator.LessEqual:
                case BinaryOperator.Greater:
                case BinaryOperator.GreaterEqual:
                    if (!isInt && !isFloat)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "比较运算符 '" + OperatorText(op) + "' 不支持 " + left.Type + " 与 " + right.Type + "。", span);
                        return ErrorExpression(TypeSymbol.Bool, span);
                    }

                    var comparison = op switch
                    {
                        BinaryOperator.Less => isFloat ? BinaryKind.LessFloat : BinaryKind.LessInt,
                        BinaryOperator.LessEqual => isFloat ? BinaryKind.LessEqualFloat : BinaryKind.LessEqualInt,
                        BinaryOperator.Greater => isFloat ? BinaryKind.GreaterFloat : BinaryKind.GreaterInt,
                        _ => isFloat ? BinaryKind.GreaterEqualFloat : BinaryKind.GreaterEqualInt,
                    };
                    return Make(comparison, left, right, TypeSymbol.Bool, span);

                case BinaryOperator.Equal:
                case BinaryOperator.NotEqual:
                    if (isBool)
                    {
                        var boolKind = op == BinaryOperator.Equal ? BinaryKind.EqualBool : BinaryKind.NotEqualBool;
                        return Make(boolKind, left, right, TypeSymbol.Bool, span);
                    }

                    if (!isInt && !isFloat)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "相等比较 '" + OperatorText(op) + "' 不支持 " + left.Type + " 与 " + right.Type + "。", span);
                        return ErrorExpression(TypeSymbol.Bool, span);
                    }

                    var equality = op == BinaryOperator.Equal
                        ? (isFloat ? BinaryKind.EqualFloat : BinaryKind.EqualInt)
                        : (isFloat ? BinaryKind.NotEqualFloat : BinaryKind.NotEqualInt);
                    return Make(equality, left, right, TypeSymbol.Bool, span);

                case BinaryOperator.BitwiseAnd:
                case BinaryOperator.BitwiseOr:
                case BinaryOperator.BitwiseXor:
                    if (!isInt)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "运算符 '" + OperatorText(op) + "' 需要 int 操作数，实际为 " + left.Type + " 与 " + right.Type + "。", span);
                        return ErrorExpression(TypeSymbol.Int, span);
                    }

                    var bitwise = op switch
                    {
                        BinaryOperator.BitwiseAnd => BinaryKind.BitwiseAndInt,
                        BinaryOperator.BitwiseOr => BinaryKind.BitwiseOrInt,
                        _ => BinaryKind.BitwiseXorInt,
                    };
                    return Make(bitwise, left, right, TypeSymbol.Int, span);

                case BinaryOperator.ShiftLeft:
                case BinaryOperator.ShiftRight:
                    if (!isInt)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "移位运算符需要 int 操作数，实际为 " + left.Type + " 与 " + right.Type + "。", span);
                        return ErrorExpression(TypeSymbol.Int, span);
                    }

                    return Make(op == BinaryOperator.ShiftLeft ? BinaryKind.ShiftLeftInt : BinaryKind.ShiftRightInt, left, right, TypeSymbol.Int, span);

                default:
                    Error(DiagnosticCodes.InvalidOperandTypes, "不支持的运算符。", span);
                    return ErrorExpression(TypeSymbol.Int, span);
            }
        }

        private static BoundExpression Make(BinaryKind kind, BoundExpression left, BoundExpression right, TypeSymbol resultType, SourceSpan span) =>
            new BoundBinaryExpression
            {
                Operator = BoundBinaryOperator.Create(kind, left.Type, right.Type, resultType, resultType),
                Left = left,
                Right = right,
                Type = resultType,
                Span = span,
            };

        private static string OperatorText(BinaryOperator op) => op switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            BinaryOperator.Power => "**",
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.Less => "<",
            BinaryOperator.LessEqual => "<=",
            BinaryOperator.Greater => ">",
            BinaryOperator.GreaterEqual => ">=",
            BinaryOperator.LogicalAnd => "&&",
            BinaryOperator.LogicalOr => "||",
            BinaryOperator.BitwiseAnd => "&",
            BinaryOperator.BitwiseOr => "|",
            BinaryOperator.BitwiseXor => "^",
            BinaryOperator.ShiftLeft => "<<",
            BinaryOperator.ShiftRight => ">>",
            BinaryOperator.Coalesce => "??",
            _ => "?",
        };

        /// <summary>
        /// 字符串拼接：任意一侧为 string 时，另一侧先转换为 string；
        /// 语言层面的 <c>a + b</c> 展开成对运行时方法 <c>$string_format("{0}{1}", a, b)</c> 的调用。
        /// </summary>
        private BoundExpression BindStringConcat(BoundExpression left, BoundExpression right, SourceSpan span)
        {
            var template = new BoundStringLiteralExpression { Value = "{0}{1}", Type = _compilation.StringType.Type, Span = span };
            return new BoundCallExpression
            {
                Method = _compilation.RuntimeStringFormat,
                Arguments = new BoundExpression[] { template, ToStringValue(left, span), ToStringValue(right, span) },
                Type = _compilation.StringType.Type,
                Span = span,
            };
        }

        /// <summary>把一个值转换为 string（字符串本身不变，其他标量调用 $format_*，引用类型调用 $format_ref）。</summary>
        private BoundExpression ToStringValue(BoundExpression expression, SourceSpan span)
        {
            if (expression.Type.IsString)
            {
                return expression;
            }

            if (expression.Type.IsErrorType())
            {
                return expression;
            }

            MethodSymbol? format;
            if (expression.Type.IsInt)
            {
                format = _compilation.FormatInt;
            }
            else if (expression.Type.IsFloat)
            {
                format = _compilation.FormatFloat;
            }
            else if (expression.Type.IsChar)
            {
                format = _compilation.FormatChar;
            }
            else if (expression.Type.IsBool)
            {
                format = _compilation.FormatBool;
            }
            else if (expression.Type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, "void 表达式不能转换为字符串。", span);
                return new BoundStringLiteralExpression { Value = string.Empty, Type = _compilation.StringType.Type, Span = span };
            }
            else
            {
                format = _compilation.FormatReference;
            }

            return new BoundCallExpression
            {
                Method = format,
                Arguments = new[] { expression },
                Type = _compilation.StringType.Type,
                Span = span,
            };
        }

        // ---------------------------------------------------------------- 赋值 ----------------------------------------------------------------

        private BoundExpression BindAssignment(AssignmentExpression assignment)
        {
            var target = BindExpression(assignment.Target);
            var value = BindExpression(assignment.Value);
            if (target is null || value is null)
            {
                return null!;
            }

            if (!IsAssignable(target, assignment.Target.Span, "赋值"))
            {
                return target;
            }

            if (assignment.Operator == AssignmentOperator.Assign)
            {
                var converted = BindImplicitConversion(value, target.Type, assignment.Value.Span, "赋值");
                return new BoundAssignmentExpression { Target = target, Value = converted, Type = target.Type, Span = assignment.Span };
            }

            // 复合赋值 a op= b 等价于 a = a op b，其中 a 只求值一次。
            var binaryOperator = assignment.Operator switch
            {
                AssignmentOperator.AddAssign => BinaryOperator.Add,
                AssignmentOperator.SubtractAssign => BinaryOperator.Subtract,
                AssignmentOperator.MultiplyAssign => BinaryOperator.Multiply,
                AssignmentOperator.DivideAssign => BinaryOperator.Divide,
                AssignmentOperator.ModuloAssign => BinaryOperator.Modulo,
                AssignmentOperator.AndAssign => BinaryOperator.BitwiseAnd,
                AssignmentOperator.OrAssign => BinaryOperator.BitwiseOr,
                _ => BinaryOperator.BitwiseXor,
            };

            var readTarget = ConvertRead(target, target.Type);
            var operation = BindBinaryOperator(binaryOperator, readTarget, value, assignment.Span);
            if (operation is not BoundBinaryExpression binaryExpression)
            {
                return operation;
            }

            // 结果类型可能与目标类型不同（例如 int += float 产生 float）：要求复合赋值两侧类型兼容。
            if (!target.Type.IsAssignableFrom(binaryExpression.Type) && !binaryExpression.Type.IsAssignableFrom(target.Type))
            {
                Error(
                    DiagnosticCodes.TypeMismatch,
                    "复合赋值的结果类型 " + binaryExpression.Type + " 与目标类型 " + target.Type + " 不兼容。",
                    assignment.Span);
            }

            return new BoundCompoundAssignmentExpression
            {
                Target = target,
                Operator = binaryExpression.Operator,
                Value = binaryExpression.Right,
                Type = binaryExpression.Type,
                Span = assignment.Span,
            };
        }

        private BoundUnaryExpression MakeUnary(UnaryKind kind, BoundExpression operand, TypeSymbol type, SourceSpan span) =>
            new() { Operator = kind, Operand = operand, Type = type, Span = span };

        private static BoundExpression ConvertRead(BoundExpression expression, TypeSymbol type) => expression;

        private bool IsAssignable(BoundExpression target, SourceSpan span, string context)
        {
            switch (target)
            {
                case BoundLocalReadExpression local:
                    if (local.Variable.IsReadOnly)
                    {
                        Error(DiagnosticCodes.CannotAssignConstant, "不能给只读变量 '" + local.Variable.Name + "' 赋值。", span);
                        return false;
                    }

                    return true;

                case BoundFieldReadExpression field:
                    if (field.Field.IsConst)
                    {
                        Error(DiagnosticCodes.CannotAssignConstant, "不能给常量字段 '" + field.Field.Name + "' 赋值。", span);
                        return false;
                    }

                    CheckAccess(field.Field.Visibility, field.Field.DeclaringType, span, "字段 '" + field.Field.Name + "'");
                    return true;

                case BoundStaticFieldReadExpression staticField:
                    if (staticField.Field.IsConst)
                    {
                        Error(DiagnosticCodes.CannotAssignConstant, "不能给常量字段 '" + staticField.Field.Name + "' 赋值。", span);
                        return false;
                    }

                    CheckAccess(staticField.Field.Visibility, staticField.Field.DeclaringType, span, "字段 '" + staticField.Field.Name + "'");
                    return true;

                case BoundArrayIndexExpression index:
                    if (index.IsStringIndex)
                    {
                        Error(DiagnosticCodes.InvalidAssignmentTarget, "字符串是不可变的，不能给字符赋值。", span);
                        return false;
                    }

                    return true;

                case BoundCallExpression call when call.Method.IsAccessor && call.Method.AccessorFor is { Setter: not null }:
                    CheckAccess(call.Method.AccessorFor.Visibility, call.Method.AccessorFor.DeclaringType, span, "属性 '" + call.Method.AccessorFor.Name + "'");
                    return true;

                case BoundCallExpression call when call.Method.IsAccessor:
                    Error(DiagnosticCodes.ReadOnlyProperty, "属性 '" + (call.Method.AccessorFor?.Name ?? call.Method.Name) + "' 是只读的。", span);
                    return false;

                default:
                    Error(DiagnosticCodes.InvalidAssignmentTarget, context + "的目标不可赋值，必须是变量、字段、数组元素或属性。", span);
                    return false;
            }
        }

        // ---------------------------------------------------------------- 成员访问与调用 ----------------------------------------------------------------

        private BoundExpression BindMemberAccess(MemberAccessExpression access)
        {
            var span = access.Span;

            // Type.Member
            if (access.Target is IdentifierExpression typeName && LookupVariable(typeName.Name) is null &&
                !IsMemberName(typeName.Name) && _compilation.FindType(typeName.Name) is { } typeInfo)
            {
                return BindStaticMemberAccess(typeInfo, access.Member, span);
            }

            var instance = BindExpression(access.Target);
            if (instance is null)
            {
                return null!;
            }

            if (instance.Type.IsErrorType())
            {
                return instance;
            }

            // 数组 / 字符串的 Length
            if (access.Member == "Length")
            {
                if (instance.Type.IsArray)
                {
                    return new BoundArrayLengthExpression { Array = instance, Type = TypeSymbol.Int, Span = span };
                }

                if (instance.Type.IsString)
                {
                    return new BoundCallExpression
                    {
                        Method = _compilation.StringType.FindMethodInHierarchy("Length")!,
                        Receiver = instance,
                        Arguments = Array.Empty<BoundExpression>(),
                        Type = TypeSymbol.Int,
                        Span = span,
                    };
                }
            }

            return BindInstanceMemberRead(instance, access.Member, span);
        }

        private bool IsMemberName(string name) => ResolveImplicitMember(name, SourceSpan.None) != null;

        private BoundExpression BindStaticMemberAccess(ClassInfo type, string member, SourceSpan span)
        {
            var field = type.FindField(member, isStatic: true);
            if (field != null)
            {
                CheckAccess(field.Visibility, field.DeclaringType, span, "字段 '" + member + "'");
                return new BoundStaticFieldReadExpression { Field = field, Type = field.Type, Span = span };
            }

            var property = type.FindProperty(member);
            if (property is { IsStatic: true, Getter: not null })
            {
                CheckAccess(property.Visibility, property.DeclaringType, span, "属性 '" + member + "'");
                return new BoundCallExpression
                {
                    Method = property.Getter,
                    Receiver = null,
                    Arguments = Array.Empty<BoundExpression>(),
                    Type = property.Type,
                    Span = span,
                };
            }

            Error(DiagnosticCodes.UndefinedMember, "类型 '" + type.Name + "' 没有静态成员 '" + member + "'。", span);
            return ErrorExpression(type.Type, span);
        }

        private BoundExpression BindInstanceMemberRead(BoundExpression instance, string member, SourceSpan span)
        {
            if (!instance.Type.IsReferenceLike)
            {
                Error(DiagnosticCodes.UndefinedMember, "类型 " + instance.Type + " 是值类型，不能访问成员 '" + member + "'。", span);
                return instance;
            }

            var classInfo = instance.Type.IsString ? _compilation.StringType : instance.Type.ClassInfo;
            if (classInfo is null)
            {
                Error(DiagnosticCodes.UndefinedMember, "类型 " + instance.Type + " 不支持成员访问。", span);
                return instance;
            }

            var field = classInfo.FindField(member, isStatic: false);
            if (field != null)
            {
                CheckAccess(field.Visibility, field.DeclaringType, span, "字段 '" + member + "'");
                return new BoundFieldReadExpression { Receiver = instance, Field = field, Type = field.Type, Span = span };
            }

            var property = classInfo.FindProperty(member);
            if (property is not null)
            {
                if (property.IsStatic)
                {
                    Error(DiagnosticCodes.UndefinedMember, "不能通过实例访问静态成员 '" + member + "'。", span);
                    return instance;
                }

                if (property.Getter is null)
                {
                    Error(DiagnosticCodes.UndefinedMember, "属性 '" + member + "' 没有 get 访问器。", span);
                    return instance;
                }

                CheckAccess(property.Visibility, property.DeclaringType, span, "属性 '" + member + "'");
                return new BoundCallExpression
                {
                    Method = property.Getter,
                    Receiver = instance,
                    Arguments = Array.Empty<BoundExpression>(),
                    IsVirtualCall = property.IsVirtual,
                    Type = property.Type,
                    Span = span,
                };
            }

            // 无参内建方法（如 exception.Message、string.Length）可以像属性一样省略括号访问。
            if (classInfo.FindMethodInHierarchy(member) is { } zeroArgMethod &&
                zeroArgMethod.Intrinsic != IntrinsicKind.None &&
                zeroArgMethod.Parameters.Count == 0 &&
                !zeroArgMethod.IsStatic)
            {
                return new BoundCallExpression
                {
                    Method = zeroArgMethod,
                    Receiver = instance,
                    Arguments = Array.Empty<BoundExpression>(),
                    IsVirtualCall = zeroArgMethod.IsVirtual,
                    Type = zeroArgMethod.ReturnType,
                    Span = span,
                };
            }

            if (classInfo.FindMethodInHierarchy(member) is not null)
            {
                Error(DiagnosticCodes.NotCallable, "方法 '" + member + "' 必须被调用（缺少括号）。", span);
                return ErrorExpression(classInfo.Type, span);
            }

            Error(DiagnosticCodes.UndefinedMember, "类型 '" + classInfo.Name + "' 没有成员 '" + member + "'。", span);
            return ErrorExpression(classInfo.Type, span);
        }

        private BoundExpression BindCall(CallExpression call)
        {
            // 1. 内建函数：print / println / printLine / assert
            if (call.Callee is IdentifierExpression builtin && LookupVariable(builtin.Name) is null && !IsMemberName(builtin.Name))
            {
                switch (builtin.Name)
                {
                    case "print":
                        return BindPrintCall(call, newline: false);
                    case "println":
                    case "printLine":
                        return BindPrintCall(call, newline: true);
                    case "assert":
                        return BindAssertCall(call);
                }

                if (_compilation.FindType(builtin.Name) is { } typeInfo)
                {
                    Error(DiagnosticCodes.NotCallable, "'" + builtin.Name + "' 是类型名，不能直接调用。", builtin.Span);
                    _ = typeInfo;
                    return null!;
                }
            }

            // 2. base(...) 构造调用
            if (call.Callee is BaseConstructorCallExpression)
            {
                return BindBaseConstructorCall(call);
            }

            // 3. base.Method(...)
            if (call.Callee is MemberAccessExpression { Target: BaseExpression } baseAccess)
            {
                return BindBaseMethodCall(baseAccess, call);
            }

            if (call.Callee is BaseExpression)
            {
                Error(DiagnosticCodes.AccessViolation, "base 之后必须跟方法名。", call.Span);
                return null!;
            }


            // 4. obj.Method(...) / Type.Method(...)
            if (call.Callee is MemberAccessExpression memberAccess)
            {
                return BindMemberCall(memberAccess, call);
            }

            // 5. 当前类型（或其基类）的方法直接调用
            if (call.Callee is IdentifierExpression identifier)
            {
                return BindDirectCall(identifier, call);
            }

            // 6. 变量或其它表达式作为被调用者
            var callee = BindExpression(call.Callee);
            if (callee is not null)
            {
                Error(DiagnosticCodes.NotCallable, "MiniCLR 不支持委托，表达式不可调用。", call.Callee.Span);
            }

            return callee!;
        }

        private BoundExpression BindDirectCall(IdentifierExpression identifier, CallExpression call)
        {
            var method = _method.DeclaringType.FindMethodInHierarchy(identifier.Name);
            if (method is null)
            {
                Error(DiagnosticCodes.UndefinedFunction, "未定义的方法 '" + identifier.Name + "'。", identifier.Span);
                return null!;
            }

            if (method.IsStatic)
            {
                return BindResolvedCall(method, receiver: null, call.Arguments, identifier.Span, call.Span);
            }

            if (_method.IsStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "静态方法中不能直接调用实例方法 '" + identifier.Name + "'，请先取得对象。", identifier.Span);
                return null!;
            }

            return BindResolvedCall(method, ThisExpression(identifier.Span), call.Arguments, identifier.Span, call.Span);
        }

        private BoundExpression BindBaseMethodCall(MemberAccessExpression baseAccess, CallExpression call)
        {
            if (_method.IsStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "静态方法中不能使用 base。", call.Span);
                return null!;
            }

            var baseType = _method.DeclaringType.BaseType;
            var baseMethod = baseType?.FindMethodInHierarchy(baseAccess.Member);
            if (baseMethod is null)
            {
                Error(DiagnosticCodes.UndefinedMember, "基类中没有方法 '" + baseAccess.Member + "'。", call.Span);
                return null!;
            }

            if (baseMethod.IsStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "base 不能用于调用静态方法。", call.Span);
                return null!;
            }

            // 基类调用是静态绑定：即便方法本身是虚方法，也调用基类的实现。
            return BindResolvedCall(baseMethod, ThisExpression(call.Span), call.Arguments, call.Span, call.Span, allowVirtualDispatch: false);
        }

        private BoundExpression BindBaseConstructorCall(CallExpression call)
        {
            // 允许位置：用户构造函数（.ctor）与编译器合成的基类构造转发方法（.super）。
            if (!_method.IsConstructor && _method.Name != MethodSymbol.BaseConstructorName)
            {
                Error(DiagnosticCodes.ConstructorViolation, "base(...) 只能用于构造函数中。", call.Span);
                return null!;
            }

            var baseType = _method.DeclaringType.BaseType!;
            var baseConstructor = BuiltInLibrary.FindBaseConstructor(baseType);
            if (baseConstructor is null)
            {
                Error(DiagnosticCodes.ConstructorViolation, "基类没有可调用的构造函数。", call.Span);
                return null!;
            }

            var bound = BindResolvedCall(baseConstructor, ThisExpression(call.Span), call.Arguments, call.Span, call.Span);
            return bound;
        }

        /// <summary>
        /// 接口契约方法对应的 <see cref="MethodSymbol"/>：编译器在接口类型的方法表里预先生成，
        /// 携带接口槽位，从而在调用点生成虚分派。
        /// </summary>
        private MethodSymbol FindInterfaceMethodSymbol(InterfaceMethodSymbol contract)
        {
            if (_interfaceMethodCache.TryGetValue(contract, out var cached))
            {
                return cached;
            }

            var iface = contract.DeclaringInterface;
            var symbol = new MethodSymbol(iface, contract.Name, contract.ReturnType, isStatic: false)
            {
                Parameters = contract.Parameters,
                IsVirtual = true,
                VirtualSlot = iface.InterfaceSlotOffset + contract.VirtualSlot,
                Span = iface.Span,
            };
            _interfaceMethodCache[contract] = symbol;
            return symbol;
        }

        private readonly Dictionary<InterfaceMethodSymbol, MethodSymbol> _interfaceMethodCache = new();

        private BoundExpression BindMemberCall(MemberAccessExpression memberAccess, CallExpression call)
        {
            var span = call.Span;

            // Type.Method(...)
            if (memberAccess.Target is IdentifierExpression typeName && LookupVariable(typeName.Name) is null &&
                !IsMemberName(typeName.Name) && _compilation.FindType(typeName.Name) is { } typeInfo)
            {
                var staticMethod = typeInfo.FindMethodInHierarchy(memberAccess.Member);
                if (staticMethod is null)
                {
                    Error(DiagnosticCodes.UndefinedMember, "类型 '" + typeInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                    return null!;
                }

                if (!staticMethod.IsStatic)
                {
                    Error(DiagnosticCodes.AccessViolation, "'" + typeInfo.Name + "." + memberAccess.Member + "' 是实例方法，必须通过对象调用。", span);
                    return null!;
                }

                return BindResolvedCall(staticMethod, receiver: null, call.Arguments, span, span);
            }

            var instance = BindExpression(memberAccess.Target);
            if (instance is null)
            {
                return null!;
            }

            if (instance.Type.IsErrorType())
            {
                return instance;
            }

            if (instance.Type.IsArray)
            {
                Error(DiagnosticCodes.UndefinedMember, "数组类型没有方法 '" + memberAccess.Member + "'（可使用 arr.Length 与 arr[i]）。", span);
                return instance;
            }

            var classInfo = instance.Type.IsString ? _compilation.StringType : instance.Type.ClassInfo;
            if (classInfo is null)
            {
                Error(DiagnosticCodes.UndefinedMember, "类型 " + instance.Type + " 没有方法 '" + memberAccess.Member + "'。", span);
                return instance;
            }

            // 接口类型上的调用：在接口的契约方法表中查找，并按接口槽位虚分派。
            if (classInfo.IsInterface)
            {
                var contract = classInfo.FindInterfaceMethod(memberAccess.Member, call.Arguments.Count);
                if (contract is null)
                {
                    Error(DiagnosticCodes.UndefinedMember, "接口 '" + classInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                    return instance;
                }

                var interfaceMethod = FindInterfaceMethodSymbol(contract);
                return BindResolvedCall(interfaceMethod, instance, call.Arguments, span, span);
            }

            var method = instance.Type.IsString
                ? _compilation.FindMethod(classInfo.Name + "." + memberAccess.Member + "/" + call.Arguments.Count)
                : classInfo.FindMethodInHierarchy(memberAccess.Member, call.Arguments.Count);
            if (method is null)
            {
                // params 方法：实参数量 >= 固定参数数时也可匹配。
                var paramsMethod = classInfo.FindMethodInHierarchy(memberAccess.Member);
                if (paramsMethod is { } pm && pm.Parameters.Count > 0 && pm.Parameters[^1].IsParams &&
                    call.Arguments.Count >= pm.Parameters.Count - 1)
                {
                    method = pm;
                }
            }

            if (method is null)
            {
                var anyMethod = classInfo.FindMethodInHierarchy(memberAccess.Member);
                if (anyMethod is null)
                {
                    var property = classInfo.FindProperty(memberAccess.Member);
                    if (property is not null)
                    {
                        Error(DiagnosticCodes.NotCallable, "'" + memberAccess.Member + "' 是属性，不能作为方法调用。", span);
                    }
                    else
                    {
                        Error(DiagnosticCodes.UndefinedMember, "类型 '" + classInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                    }
                }
                else
                {
                    Error(
                        DiagnosticCodes.WrongArgumentCount,
                        "方法 '" + memberAccess.Member + "' 没有接受 " + call.Arguments.Count + " 个参数的重载。",
                        span);
                }

                return instance;
            }

            if (method.IsStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "不能通过实例调用静态方法 '" + memberAccess.Member + "'。", span);
                return instance;
            }

            var resolvedCall = BindResolvedCall(method, instance, call.Arguments, span, span);
            return resolvedCall;
        }

        /// <summary>绑定实参并做隐式转换；返回调用节点。</summary>
        private BoundExpression BindResolvedCall(
            MethodSymbol method,
            BoundExpression? receiver,
            IReadOnlyList<Expression> argumentExpressions,
            SourceSpan nameSpan,
            SourceSpan span,
            bool allowVirtualDispatch = true)
        {
            var parameters = method.Parameters;
            var paramsParameter = method.ParamsParameter;
            var paramsIndex = paramsParameter is null ? -1 : parameters.Count - 1;

            // 先绑定全部实参表达式（保持从左到右的求值与诊断顺序）。
            var rawArguments = new List<BoundExpression?>(argumentExpressions.Count);
            foreach (var expression in argumentExpressions)
            {
                rawArguments.Add(BindExpression(expression));
            }

            // params 调用形式判定：
            //  - 实参个数与参数个数不同 → 展开为数组；
            //  - 实参个数相同但最后一个实参不是 params 数组类型 → 同样展开（例如 Foo(1) / Foo(1, 2)）。
            var isExpanded = paramsIndex >= 0 && argumentExpressions.Count != parameters.Count;
            if (paramsIndex >= 0 && argumentExpressions.Count == parameters.Count && rawArguments[paramsIndex] is { } lastArgument)
            {
                isExpanded = !lastArgument.Type.IsErrorType() && !parameters[paramsIndex].Type.IsAssignableFrom(lastArgument.Type);
            }

            if (paramsIndex < 0)
            {
                if (argumentExpressions.Count != parameters.Count)
                {
                    Error(
                        DiagnosticCodes.WrongArgumentCount,
                        "方法 '" + method.Name + "' 需要 " + parameters.Count + " 个参数，但提供了 " + argumentExpressions.Count + " 个。",
                        span);
                }
            }
            else if (argumentExpressions.Count < paramsIndex)
            {
                Error(
                    DiagnosticCodes.WrongArgumentCount,
                    "方法 '" + method.Name + "' 至少需要 " + paramsIndex + " 个参数，但提供了 " + argumentExpressions.Count + " 个。",
                    span);
            }

            var boundArguments = new List<BoundExpression>();
            if (paramsIndex >= 0 && isExpanded)
            {
                // 固定参数：做隐式转换。
                for (var i = 0; i < paramsIndex && i < rawArguments.Count; i++)
                {
                    if (rawArguments[i] is not { } bound)
                    {
                        continue;
                    }

                    boundArguments.Add(BindImplicitConversion(bound, parameters[i].Type, argumentExpressions[i].Span, "参数 '" + parameters[i].Name + "'"));
                }

                // 补齐缺失的固定参数（已报告参数个数错误，这里只保证树结构稳定）。
                while (boundArguments.Count < paramsIndex)
                {
                    var parameter = parameters[boundArguments.Count];
                    boundArguments.Add(new BoundLiteralExpression { Value = DefaultValueOf(parameter.Type), Type = parameter.Type, Span = span });
                }

                // 剩余实参逐个转换为元素类型，打包成数组。
                var arrayType = parameters[paramsIndex].Type;
                var elementType = arrayType.ElementType ?? _compilation.ObjectType.Type;
                var elements = new List<BoundExpression>();
                for (var i = paramsIndex; i < rawArguments.Count; i++)
                {
                    if (rawArguments[i] is not { } bound)
                    {
                        continue;
                    }

                    elements.Add(BindImplicitConversion(bound, elementType, argumentExpressions[i].Span, "params 参数 '" + parameters[paramsIndex].Name + "' 的元素"));
                }

                boundArguments.Add(new BoundParamsArrayExpression
                {
                    ElementType = elementType,
                    Elements = elements,
                    Type = arrayType,
                    Span = span,
                });
            }
            else
            {
                for (var i = 0; i < rawArguments.Count; i++)
                {
                    if (rawArguments[i] is not { } bound)
                    {
                        continue;
                    }

                    if (i < parameters.Count)
                    {
                        bound = BindImplicitConversion(bound, parameters[i].Type, argumentExpressions[i].Span, "参数 '" + parameters[i].Name + "'");
                    }

                    boundArguments.Add(bound);
                }

                // 补齐缺失 / 多余的参数（已报告错误，这里只保证树结构稳定）。
                while (boundArguments.Count < parameters.Count)
                {
                    var parameter = parameters[boundArguments.Count];
                    boundArguments.Add(new BoundLiteralExpression { Value = DefaultValueOf(parameter.Type), Type = parameter.Type, Span = span });
                }

                while (boundArguments.Count > parameters.Count)
                {
                    boundArguments.RemoveAt(boundArguments.Count - 1);
                }
            }

            CheckAccess(method.IsStatic ? MemberVisibility.Public : MemberVisibility.Default, method.DeclaringType, nameSpan, "方法 '" + method.Name + "'");

            return new BoundCallExpression
            {
                Method = method,
                Receiver = receiver,
                Arguments = boundArguments,
                IsVirtualCall = allowVirtualDispatch && method.IsVirtual && !method.IsStatic,
                Type = method.ReturnType,
                Span = span,
            };
        }

        private static object? DefaultValueOf(TypeSymbol type)
        {
            if (type.IsInt) return 0;
            if (type.IsFloat) return 0.0;
            if (type.IsBool) return false;
            if (type.IsChar) return '\0';
            return null;
        }

        private BoundExpression BindPrintCall(CallExpression call, bool newline)
        {
            if (call.Arguments.Count == 0)
            {
                if (!newline)
                {
                    Error(DiagnosticCodes.WrongArgumentCount, "print 需要至少一个参数。", call.Span);
                    return null!;
                }

                return new BoundPrintExpression { Value = null, Type = TypeSymbol.Void, Newline = true, Span = call.Span };
            }

            // 单参数 print(x)：直接按 x 的类型打印（int/float/bool/char/string），
            // 由 Print 指令自带的值种类决定输出格式，省去一次字符串转换。
            if (call.Arguments.Count == 1)
            {
                var single = BindExpression(call.Arguments[0]);
                if (single is not null)
                {
                    return new BoundPrintExpression { Value = single, Type = TypeSymbol.Void, Newline = newline, Span = call.Span };
                }

                // 绑定失败（已报告诊断）：不再重复绑定，避免重复诊断。
                return null!;
            }

            // 多参数 print(a, b, c) 等价于按顺序拼接后输出。
            var values = new List<BoundExpression>();
            foreach (var argumentExpr in call.Arguments)
            {
                var argument = BindExpression(argumentExpr);
                if (argument is null)
                {
                    continue;
                }

                values.Add(ToStringValue(argument, argumentExpr.Span));
            }

            BoundExpression value;
            if (values.Count == 1)
            {
                value = values[0];
            }
            else
            {
                var template = new StringBuilder();
                for (var i = 0; i < values.Count; i++)
                {
                    template.Append('{').Append(i).Append('}');
                }

                value = new BoundCallExpression
                {
                    Method = _compilation.RuntimeStringFormat,
                    Arguments = new BoundExpression[] { new BoundStringLiteralExpression { Value = template.ToString(), Type = _compilation.StringType.Type, Span = call.Span } }
                        .Concat(values)
                        .ToArray(),
                    Type = _compilation.StringType.Type,
                    Span = call.Span,
                };
            }

            return new BoundPrintExpression { Value = value, Type = TypeSymbol.Void, Newline = newline, Span = call.Span };
        }

        private BoundExpression BindAssertCall(CallExpression call)
        {
            if (call.Arguments.Count != 1)
            {
                Error(DiagnosticCodes.WrongArgumentCount, "assert 需要恰好 1 个参数。", call.Span);
                return null!;
            }

            var condition = BindExpression(call.Arguments[0]);
            if (condition is null)
            {
                return null!;
            }

            if (!condition.Type.IsBool && !condition.Type.IsErrorType())
            {
                Error(DiagnosticCodes.TypeMismatch, "assert 的参数必须是 bool 类型，实际为 " + condition.Type + "。", call.Span);
            }

            return new BoundCallExpression
            {
                Method = _compilation.RuntimeAssert,
                Arguments = new[] { condition },
                Type = TypeSymbol.Void,
                Span = call.Span,
            };
        }

        private BoundExpression BindIndex(IndexExpression index)
        {
            var target = BindExpression(index.Target);
            var operand = BindExpression(index.Index);
            if (target is null || operand is null)
            {
                return null!;
            }

            if (target.Type.IsErrorType())
            {
                return target;
            }

            if (operand.Type.IsChar)
            {
                operand = Convert(operand, TypeSymbol.Int);
            }

            if (!operand.Type.IsInt && !operand.Type.IsErrorType())
            {
                Error(DiagnosticCodes.TypeMismatch, "下标必须是 int 类型，实际为 " + operand.Type + "。", index.Index.Span);
            }

            if (target.Type.IsArray)
            {
                return new BoundArrayIndexExpression { Array = target, Index = operand, Type = target.Type.ElementType!, Span = index.Span };
            }

            if (target.Type.IsString)
            {
                return new BoundArrayIndexExpression { Array = target, Index = operand, Type = TypeSymbol.Char, IsStringIndex = true, Span = index.Span };
            }

            Error(DiagnosticCodes.NotIndexable, "类型 " + target.Type + " 不支持索引访问。", index.Span);
            return target;
        }

        private BoundExpression BindNew(NewExpression newExpression)
        {
            var type = ResolveType(newExpression.Type);
            if (type is null)
            {
                return null!;
            }

            if (newExpression.ArrayLength is not null)
            {
                if (!type.IsArray)
                {
                    Error(DiagnosticCodes.UnexpectedToken, "数组创建需要数组类型，例如 new int[10]。", newExpression.Span);
                    return null!;
                }

                var length = BindExpression(newExpression.ArrayLength);
                if (length is null)
                {
                    return null!;
                }

                if (!length.Type.IsInt && !length.Type.IsErrorType())
                {
                    Error(DiagnosticCodes.TypeMismatch, "数组长度必须是 int 类型，实际为 " + length.Type + "。", newExpression.ArrayLength.Span);
                }

                return new BoundNewArrayExpression { ElementType = type.ElementType!, Length = length, Type = type, Span = newExpression.Span };
            }

            if (type.IsArray)
            {
                Error(DiagnosticCodes.UnexpectedToken, "数组类型必须指定长度。", newExpression.Span);
                return null!;
            }

            var classInfo = type.ClassInfo;
            if (classInfo is null || classInfo.IsInterface)
            {
                Error(DiagnosticCodes.InvalidConversion, "不能实例化类型 " + type + "。", newExpression.Span);
                return null!;
            }

            var constructor = classInfo.Constructor;
            if (constructor is null)
            {
                Error(DiagnosticCodes.UndefinedFunction, "类型 '" + classInfo.Name + "' 没有构造函数。", newExpression.Span);
                return null!;
            }

            var call = BindResolvedCall(constructor, receiver: null, newExpression.Arguments, newExpression.Span, newExpression.Span);
            var boundArguments = ((BoundCallExpression)call).Arguments;

            // 对象初始化器 { a = 1 }：在构造函数之后按顺序执行赋值（代码生成时插入）。
            var initializers = new List<BoundAssignmentExpression>();
            foreach (var initializer in newExpression.Initializers)
            {
                var field = classInfo.FindField(initializer.MemberName, isStatic: false);
                var property = classInfo.FindProperty(initializer.MemberName);
                if (field is null && property is null)
                {
                    Error(DiagnosticCodes.UndefinedMember, "类型 '" + classInfo.Name + "' 没有成员 '" + initializer.MemberName + "'。", initializer.Span);
                    continue;
                }

                var value = BindExpression(initializer.Value);
                if (value is null)
                {
                    continue;
                }

                var targetType = field?.Type ?? property!.Type;
                CheckAccess(field?.Visibility ?? property!.Visibility, field?.DeclaringType ?? property!.DeclaringType, initializer.Span, "成员 '" + initializer.MemberName + "'");
                var converted = BindImplicitConversion(value, targetType, initializer.Value.Span, "初始化器 '" + initializer.MemberName + "'");
                var target = field != null
                    ? (BoundExpression)new BoundFieldReadExpression { Receiver = new BoundThisExpression { Type = type, Context = _method, Span = initializer.Span }, Field = field, Type = field.Type, Span = initializer.Span }
                    : new BoundCallExpression
                    {
                        Method = property!.Getter!,
                        Receiver = new BoundThisExpression { Type = type, Context = _method, Span = initializer.Span },
                        Arguments = Array.Empty<BoundExpression>(),
                        IsVirtualCall = property.IsVirtual,
                        Type = property.Type,
                        Span = initializer.Span,
                    };
                initializers.Add(new BoundAssignmentExpression { Target = target, Value = converted, Type = targetType, Span = initializer.Span });
            }

            return new BoundNewObjectExpression
            {
                Class = classInfo,
                Arguments = boundArguments,
                Initializers = initializers,
                Type = type,
                Span = newExpression.Span,
            };
        }

        private BoundExpression BindCast(CastExpression cast)
        {
            var operand = BindExpression(cast.Operand);
            var target = ResolveType(cast.TargetType);
            if (operand is null || target is null)
            {
                return null!;
            }

            if (operand.Type.IsErrorType() || target.IsErrorType())
            {
                return operand;
            }

            if (cast.IsAsCast)
            {
                if (!target.IsReferenceLike)
                {
                    Error(DiagnosticCodes.InvalidConversion, "'as' 只能用于引用类型或数组，目标类型为 " + target + "。", cast.Span);
                    return operand;
                }

                if (!operand.Type.IsReferenceLike)
                {
                    Error(DiagnosticCodes.InvalidConversion, "'as' 的操作数必须是引用类型或数组，实际为 " + operand.Type + "。", cast.Span);
                    return operand;
                }

                return new BoundConversionExpression
                {
                    Operand = operand,
                    Kind = target.IsArray || operand.Type.IsArray ? ConversionKind.CastArray : ConversionKind.AsReference,
                    Type = target,
                    Span = cast.Span,
                };
            }

            return BindExplicitConversion(operand, target, cast.Span);
        }

        private BoundExpression BindIs(IsExpression expression)
        {
            var operand = BindExpression(expression.Operand);
            var target = ResolveType(expression.TargetType);
            if (operand is null || target is null)
            {
                return null!;
            }

            if (operand.Type.IsErrorType() || target.IsErrorType())
            {
                return operand;
            }

            if (!target.IsReferenceLike || !operand.Type.IsReferenceLike)
            {
                Error(DiagnosticCodes.InvalidConversion, "'is' 运算符两侧都必须是引用类型或数组。", expression.Span);
                return new BoundLiteralExpression { Value = false, Type = TypeSymbol.Bool, Span = expression.Span };
            }

            return new BoundIsExpression { Operand = operand, TargetType = target, Type = TypeSymbol.Bool, Span = expression.Span };
        }

        // ---------------------------------------------------------------- 类型转换 ----------------------------------------------------------------

        /// <summary>隐式转换：同类型、int→float、子类→基类 / 接口、null→引用类型。</summary>
        private BoundExpression BindImplicitConversion(BoundExpression expression, TypeSymbol target, SourceSpan span, string context)
        {
            if (expression.Type.IsErrorType() || target.IsErrorType())
            {
                return expression;
            }

            if (ReferenceEquals(expression.Type, target))
            {
                return expression;
            }

            if (target.IsAssignableFrom(expression.Type))
            {
                return expression.Type.IsInt && target.IsFloat
                    ? new BoundConversionExpression { Operand = expression, Kind = ConversionKind.IntToFloat, Type = target, Span = span }
                    : expression;
            }

            if (expression.Type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, context + "：void 表达式没有值。", span);
                return expression;
            }

            if (target.IsString)
            {
                if (expression.Type.IsErrorType())
                {
                    return expression;
                }

                Error(DiagnosticCodes.TypeMismatch, context + "：不能把 " + expression.Type + " 隐式转换为 string（字符串拼接请使用 +，显式转换请用 (string)）。", span);
                return expression;
            }

            Error(DiagnosticCodes.TypeMismatch, context + "：不能把 " + expression.Type + " 隐式转换为 " + target + "。", span);
            return expression;
        }

        /// <summary>显式转换：(int)x、(float)x、(char)x、(string)x、(T)x。</summary>
        private BoundExpression BindExplicitConversion(BoundExpression expression, TypeSymbol target, SourceSpan span)
        {
            var from = expression.Type;
            if (ReferenceEquals(from, target))
            {
                return expression;
            }

            if (target.IsAssignableFrom(from))
            {
                return from.IsInt && target.IsFloat
                    ? new BoundConversionExpression { Operand = expression, Kind = ConversionKind.IntToFloat, Type = target, Span = span }
                    : expression;
            }

            if (target.IsFloat && from.IsInt)
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.IntToFloat, Type = target, Span = span };
            }

            if (target.IsFloat && from.IsChar)
            {
                return new BoundConversionExpression
                {
                    Operand = new BoundConversionExpression { Operand = expression, Kind = ConversionKind.CharToInt, Type = TypeSymbol.Int, Span = span },
                    Kind = ConversionKind.IntToFloat,
                    Type = target,
                    Span = span,
                };
            }

            if (target.IsInt && from.IsFloat)
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.FloatToInt, Type = target, Span = span };
            }

            if (target.IsInt && from.IsChar)
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.CharToInt, Type = target, Span = span };
            }

            if (target.IsChar && from.IsInt)
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.IntToChar, Type = target, Span = span };
            }

            if (target.IsChar && from.IsFloat)
            {
                return new BoundConversionExpression
                {
                    Operand = new BoundConversionExpression { Operand = expression, Kind = ConversionKind.FloatToInt, Type = TypeSymbol.Int, Span = span },
                    Kind = ConversionKind.IntToChar,
                    Type = target,
                    Span = span,
                };
            }

            if (target.IsString)
            {
                return ToStringValue(expression, span);
            }

            if (target.IsBool || from.IsBool)
            {
                Error(DiagnosticCodes.InvalidConversion, "不能在 bool 与 " + from + " 之间转换。", span);
                return expression;
            }

            if (target.IsReferenceLike && from.IsReferenceLike)
            {
                if (!from.IsAssignableFrom(target))
                {
                    Error(DiagnosticCodes.InvalidConversion, "类型 " + from + " 与 " + target + " 之间没有继承关系，无法转换。", span);
                }

                return new BoundConversionExpression
                {
                    Operand = expression,
                    Kind = target.IsArray || from.IsArray ? ConversionKind.CastArray : ConversionKind.CastReference,
                    Type = target,
                    Span = span,
                };
            }

            Error(DiagnosticCodes.InvalidConversion, "不能把 " + from + " 转换为 " + target + "。", span);
            return expression;
        }

        private static BoundExpression Convert(BoundExpression expression, TypeSymbol target) =>
            new BoundConversionExpression
            {
                Operand = expression,
                Kind = expression.Type.IsChar && target.IsInt ? ConversionKind.CharToInt
                    : expression.Type.IsInt && target.IsFloat ? ConversionKind.IntToFloat
                    : ConversionKind.CastReference,
                Type = target,
                Span = expression.Span,
            };

        /// <summary>在表达式中嵌入一个隐式类型转换节点（用于 char → int 等已有确定转换的场景）。</summary>
        private static BoundExpression ImplicitConvert(BoundExpression expression, TypeSymbol target) => Convert(expression, target);

        // ---------------------------------------------------------------- 辅助 ----------------------------------------------------------------

        private TypeSymbol? ResolveType(TypeReference reference)
        {
            if (reference.BuiltIn is { } builtIn)
            {
                TypeSymbol? type = builtIn switch
                {
                    BuiltInType.Int => TypeSymbol.Int,
                    BuiltInType.Float => TypeSymbol.Float,
                    BuiltInType.Bool => TypeSymbol.Bool,
                    BuiltInType.String => _compilation.StringType.Type,
                    BuiltInType.Char => TypeSymbol.Char,
                    BuiltInType.Void => TypeSymbol.Void,
                    _ => null,
                };

                if (type is null)
                {
                    Error(DiagnosticCodes.UndefinedType, "无效的内建类型。", reference.Span);
                    return null;
                }

                return reference.IsArray ? TypeSymbol.MakeArray(type) : type;
            }

            if (reference.Name is null)
            {
                Error(DiagnosticCodes.UndefinedType, "无效的类型名。", reference.Span);
                return null;
            }

            // 1. 泛型类型实例中的类型参数（T 等）：替换为当前类的类型实参。
            var bindings = _method.DeclaringType.TypeBindings;
            if (reference.TypeArguments.Count == 0 && bindings.TryGetValue(reference.Name, out var boundType))
            {
                return reference.IsArray ? TypeSymbol.MakeArray(boundType) : boundType;
            }

            // 2. 泛型实例化：Box<int> → 编译期已单态化登记的类型 "Box<int>"。
            if (reference.TypeArguments.Count > 0)
            {
                var argumentNames = new List<string>(reference.TypeArguments.Count);
                foreach (var argumentReference in reference.TypeArguments)
                {
                    var argument = ResolveType(argumentReference);
                    if (argument is null)
                    {
                        return null;
                    }

                    argumentNames.Add(argument.Name);
                }

                var mangledName = reference.Name + "<" + string.Join(", ", argumentNames) + ">";
                if (!_compilation.Types.TryGetValue(mangledName, out var genericInfo))
                {
                    Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + mangledName + "'。", reference.Span);
                    return null;
                }

                return reference.IsArray ? TypeSymbol.MakeArray(genericInfo.Type) : genericInfo.Type;
            }

            if (!_compilation.Types.TryGetValue(reference.Name, out var info))
            {
                Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + reference.Name + "'。", reference.Span);
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(info.Type) : info.Type;
        }

        private void CheckAccess(MemberVisibility visibility, ClassInfo declaringType, SourceSpan span, string what)
        {
            switch (visibility)
            {
                case MemberVisibility.Public:
                    return;

                case MemberVisibility.Protected:
                    if (!ClassHierarchy.IsDerivedFrom(_method.DeclaringType, declaringType))
                    {
                        Error(DiagnosticCodes.AccessViolation, what + " 是受保护的（protected），只有 '" + declaringType.Name + "' 及其派生类可以访问。", span);
                    }

                    return;

                case MemberVisibility.Private:
                    if (!ReferenceEquals(_method.DeclaringType, declaringType))
                    {
                        Error(DiagnosticCodes.AccessViolation, what + " 是私有的，只能在 '" + declaringType.Name + "' 内部访问。", span);
                    }

                    return;

                default:
                    // 未写修饰符的成员默认公开（MiniCLR 的简化规则：成员必须显式写 private 才受限）。
                    return;
            }
        }

        private LocalVariableSymbol? LookupVariable(string name)
        {
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                if (_scopes[i].TryGet(name, out var local))
                {
                    return local;
                }
            }

            return null;
        }

        private Scope CurrentScope => _scopes[^1];

        private void PushScope() => _scopes.Add(new Scope());

        private void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

        private sealed class Scope
        {
            private readonly Dictionary<string, LocalVariableSymbol> _variables = new(StringComparer.Ordinal);

            public void Declare(LocalVariableSymbol variable) => _variables[variable.Name] = variable;

            public bool TryGet(string name, out LocalVariableSymbol variable) => _variables.TryGetValue(name, out variable!);
        }
    }
}

/// <summary>类型判定的便捷扩展（集中放置，避免各处重复写引用比较）。</summary>
public static class TypeSymbolExtensions
{
    /// <summary>是否为 null 字面量的类型。</summary>
    public static bool IsNullType(this TypeSymbol type) => ReferenceEquals(type, TypeSymbol.Null);

    /// <summary>是否为错误恢复类型。</summary>
    public static bool IsErrorType(this TypeSymbol type) => ReferenceEquals(type, TypeSymbol.Error);
}
