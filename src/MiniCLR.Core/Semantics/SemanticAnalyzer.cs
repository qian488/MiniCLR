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
internal sealed partial class SemanticAnalyzer
{
    private readonly Compilation _compilation;
    private readonly DiagnosticBag _diagnostics;
    private readonly CompilationBuilder _builder;
    private readonly Dictionary<(MethodSymbol Template, string Arguments), MethodSymbol> _genericInstances = new();
    private readonly Dictionary<(MethodSymbol Template, string Arguments), int> _closedVirtualSlots = new();
    private readonly HashSet<MethodSymbol> _bindingMethodBodies = new();
    private int _genericMethodBindingDepth;
    private int _nextGenericVirtualSlot;
    private int _nextLambdaId;
    private int _nextClosureId;

    internal SemanticAnalyzer(Compilation compilation, DiagnosticBag diagnostics, CompilationBuilder builder)
    {
        _compilation = compilation;
        _diagnostics = diagnostics;
        _builder = builder;
        _nextGenericVirtualSlot = compilation.OrderedTypes.Max(type => type.HeaderSlotCount);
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

        /// <summary>帧槽位中保存托管引用的槽位号（含 this、参数和局部变量）。</summary>
        public required IReadOnlyList<int> ReferenceSlots { get; init; }
        public IReadOnlyList<int> RefLocalSlots { get; init; } = Array.Empty<int>();

        public IReadOnlyList<LocalVariableSymbol> CapturedParameters { get; init; } = Array.Empty<LocalVariableSymbol>();
    }

    /// <summary>绑定程序入口（顶层语句）。</summary>
    internal BoundMethod BindEntryPoint(ProgramNode program)
    {
        var span = program.Span;
        var entryOwner = _compilation.FindType(ProgramTypeNames.TopLevelFunctions) ?? _compilation.ObjectType;
        var entry = new MethodSymbol(entryOwner, MethodSymbol.EntryPointName, TypeSymbol.Void, isStatic: true)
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

        foreach (var type in _compilation.OrderedTypes.ToArray())
        {
            if (type.IsInterface)
            {
                continue;
            }

            foreach (var method in type.Methods.Values)
            {
                if (method.Body is null || method.IsGenericDefinition || _compilation.BoundMethodBodies.ContainsKey(method))
                {
                    continue;
                }

                BindMethodBody(method);

            }
        }

        ValidateConstructorChains();
        ValidatePrivateMethodUsage(program);
    }

    private void BindMethodBody(MethodSymbol method)
    {
        if (method.Body is null || _compilation.BoundMethodBodies.ContainsKey(method) || !_bindingMethodBodies.Add(method)) return;
        var binder = new MethodBinder(this, method);
        var body = binder.BindMethodStatements(method.Body);
        _compilation.BoundMethodBodies[method] = binder.Finish(body, method.Body.Span);
        _bindingMethodBodies.Remove(method);
        if (!method.BodyReturnType.IsVoid && !method.IsIntrinsic && !method.IsAccessor && !EndsWithReturn(body))
        {
            Error(DiagnosticCodes.MissingReturn,
                "方法 '" + method.Name + "' 必须返回 " + method.BodyReturnType + " 类型的值，但并非所有路径都返回了值。",
                method.Body.Span);
        }

        if (method.IsConstructor && method.IsUserCode) ValidateConstructor(method);
    }

    private void BindGenericMethodBody(MethodSymbol method, SourceSpan span)
    {
        if (_compilation.BoundMethodBodies.ContainsKey(method) || _bindingMethodBodies.Contains(method))
        {
            return;
        }

        if (_genericMethodBindingDepth >= 128)
        {
            Error(DiagnosticCodes.InvalidConversion, "泛型方法 '" + method.Name + "' 的实例化深度超过上限。", span);
            return;
        }

        _genericMethodBindingDepth++;
        try
        {
            BindMethodBody(method);
        }
        finally
        {
            _genericMethodBindingDepth--;
        }
    }

    private (ClassInfo Type, MethodSymbol Constructor) CreateClosureType()
    {
        var root = _compilation.ObjectType;
        var type = new ClassInfo("$closure$" + _nextClosureId++, ClassKind.Class)
        {
            BaseType = root,
            HeaderSlotCount = root.HeaderSlotCount,
        };
        var ctor = new MethodSymbol(type, MethodSymbol.ConstructorName, TypeSymbol.Void, isStatic: false)
        {
            Body = new BlockStatement(),
        };
        type.Constructor = ctor;
        type.Methods = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal) { [ctor.SignatureKey] = ctor };
        _compilation.AddSyntheticType(type);
        BindMethodBody(ctor);
        return (type, ctor);
    }

    private static FieldSymbol AddClosureField(ClassInfo type, string name, TypeSymbol fieldType, bool isReadOnly = false)
    {
        var field = new FieldSymbol(type, name, fieldType, false, isReadOnly, false, MemberVisibility.Public)
        {
            Slot = type.InstanceSlotCount,
        };
        type.InstanceSlotCount += fieldType.SlotCount;
        type.DeclaredInstanceFields = type.InstanceFields = type.InstanceFields.Append(field).ToArray();
        return field;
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

        if (!isBaseCall && method.DeclaringType.BaseType is { } baseType && baseType.FindConstructors().Any() &&
            !baseType.FindConstructors().Any(constructor => constructor.Parameters.Count == 0 || constructor.ParamsParameter is not null && constructor.Parameters.Count == 1))
        {
            Error(
                DiagnosticCodes.ConstructorViolation,
                "构造函数的第一条语句必须调用基类构造函数 base(...)（基类构造函数需要参数）。",
                method.Span);
        }
    }

    private void ValidateConstructorChains()
    {
        var checkedConstructors = new HashSet<MethodSymbol>();
        var chain = new HashSet<MethodSymbol>();
        foreach (var method in _compilation.BoundMethodBodies.Keys.Where(method => method.IsConstructor))
        {
            var current = method;
            while (!checkedConstructors.Contains(current) && _compilation.BoundMethodBodies.TryGetValue(current, out var bound))
            {
                if (!chain.Add(current))
                {
                    Error(DiagnosticCodes.ConstructorViolation, "构造函数的 this(...) 调用构成循环。", current.Span);
                    break;
                }

                if (bound.Body.Statements.FirstOrDefault() is not BoundExpressionStatement { Expression: BoundCallExpression call } ||
                    !call.Method.IsConstructor || !ReferenceEquals(call.Method.DeclaringType, current.DeclaringType))
                {
                    break;
                }

                current = call.Method;
            }

            checkedConstructors.UnionWith(chain);
            chain.Clear();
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

    private sealed partial class MethodBinder
    {
        private readonly SemanticAnalyzer _analyzer;
        private readonly Compilation _compilation;
        private readonly MethodSymbol _method;
        private readonly List<Scope> _scopes = new();
        private readonly Dictionary<int, string> _slotNames = new();
        private readonly HashSet<int> _referenceSlots = new();
        private readonly List<int> _refLocalSlots = new();
        private readonly LocalVariableSymbol? _structReceiver;
        private readonly List<LocalVariableSymbol> _parameters = new();
        private readonly MethodBinder? _outer;
        private readonly ClassInfo? _closure;
        private readonly Dictionary<LocalVariableSymbol, FieldSymbol> _captureFields = new();
        private readonly List<(FieldSymbol Field, BoundExpression Value)> _closureInitializers = new();
        private FieldSymbol? _capturedThis;
        private int _nextSlot;
        private readonly Stack<int> _loopFinallyDepths = new();
        private readonly Stack<int> _breakFinallyDepths = new();
        private int _finallyDepth;

        private ClassInfo LexicalDeclaringType => _outer?.LexicalDeclaringType ?? _method.DeclaringType;
        private bool IsLexicallyStatic => _outer?.IsLexicallyStatic ?? _method.IsStatic;

        public MethodBinder(SemanticAnalyzer analyzer, MethodSymbol method, MethodBinder? outer = null)
        {
            _analyzer = analyzer;
            _compilation = analyzer._compilation;
            _method = method;
            _outer = outer;
            _closure = outer is null ? null : method.DeclaringType;
            _scopes.Add(new Scope());

            if (!method.IsStatic)
            {
                // 实例方法的槽位 0 是 this。
                _nextSlot = method.ReceiverSlotCount;
                _slotNames[0] = "this";
                if (method.HasManagedReceiver) _referenceSlots.Add(0);
                else _referenceSlots.UnionWith(method.DeclaringType.Type.ReferenceSlotOffsets);
                if (method.DeclaringType.IsStruct)
                {
                    _structReceiver = new LocalVariableSymbol("this", method.DeclaringType.Type, 0,
                        isReadOnly: false, isParameter: true, method.Span)
                    {
                        IsManagedReference = method.HasManagedReceiver,
                        ReferenceEscapeDepth = method.HasManagedReceiver ? 0 : 1,
                    };
                }
            }

            foreach (var parameter in method.Parameters)
            {
                var local = new LocalVariableSymbol(parameter.Name, parameter.Type, _nextSlot, isReadOnly: false, isParameter: true, parameter.Span)
                {
                    IsManagedReference = parameter.IsByReference,
                    IsOutParameter = parameter.PassingMode == ParameterPassingMode.Out,
                    ReferenceEscapeDepth = parameter.PassingMode == ParameterPassingMode.Out ? 1 : 0,
                };
                _slotNames[_nextSlot] = parameter.Name;
                if (parameter.IsByReference) _referenceSlots.Add(_nextSlot);
                else foreach (var offset in parameter.Type.ReferenceSlotOffsets)
                {
                    _referenceSlots.Add(_nextSlot + offset);
                }
                _nextSlot += parameter.SlotCount;
                _scopes[0].Declare(local);
                _parameters.Add(local);
            }
        }

        private static int ArgumentSlotsOf(MethodSymbol method)
        {
            var slots = method.ReceiverSlotCount;
            foreach (var parameter in method.Parameters)
            {
                slots += parameter.SlotCount;
            }

            return slots;
        }
        public BoundMethod Finish(BoundBlockStatement body, SourceSpan span)
        {
            if (_parameters.Any(parameter => parameter.IsOutParameter))
                new OutParameterFlow(_parameters.Where(parameter => parameter.IsOutParameter), Error).Validate(body, span);

            return new BoundMethod
            {
                Method = _method,
                Body = body,
                LocalSlotCount = _nextSlot - ArgumentSlotsOf(_method),
                SlotNames = _slotNames,
                ReferenceSlots = _referenceSlots.Order().ToArray(),
                RefLocalSlots = _refLocalSlots,
                CapturedParameters = _parameters.Where(parameter => parameter.Capture is not null).ToArray(),
            };
        }

        private void Error(string code, string message, SourceSpan span) =>
            _analyzer.Error(code, message, span);

        private void Warning(string code, string message, SourceSpan span) =>
            _analyzer.Warning(code, message, span);

        // ---------------------------------------------------------------- 语句 ----------------------------------------------------------------

        public BoundBlockStatement BindMethodStatements(BlockStatement body)
        {
            if (_structReceiver is null || !_method.IsConstructor)
            {
                return BindStatements(body.Statements);
            }

            // 字段声明位于构造函数形参作用域之外。
            var parameterScope = _scopes[0];
            _scopes[0] = new Scope();
            var statements = new List<BoundStatement>();
            try
            {
                foreach (var field in _method.DeclaringType.DeclaredInstanceFields)
                {
                    var initializer = field.IsAutoPropertyBacking
                        ? _method.DeclaringType.Properties.FirstOrDefault(property => ReferenceEquals(property.BackingField, field))?.Declaration?.Initializer
                        : field.Declaration?.Initializer;
                    if (initializer is null ||
                        BindExpressionWithTarget(initializer, field.Type) is not { } value)
                    {
                        continue;
                    }

                    var target = new BoundStructFieldExpression
                    {
                        Receiver = ThisExpression(initializer.Span), Field = field, Type = field.Type, Span = initializer.Span,
                    };
                    statements.Add(new BoundExpressionStatement
                    {
                        Expression = new BoundAssignmentExpression
                        {
                            Target = target,
                            Value = BindImplicitConversion(value, field.Type, initializer.Span, "结构体字段初始化"),
                            Type = field.Type,
                            Span = initializer.Span,
                        },
                        Span = initializer.Span,
                    });
                }
            }
            finally
            {
                _scopes[0] = parameterScope;
            }

            statements.AddRange(BindStatements(body.Statements).Statements);
            return new BoundBlockStatement { Statements = statements, Span = body.Span };
        }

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

                        var expected = _method.BodyReturnType;
                        if (_method.ReturnsByReference)
                        {
                            if (!returnStatement.IsReferenceReturn || returnStatement.Value is null)
                            {
                                Error(DiagnosticCodes.InvalidReturn, "ref 方法必须使用 return ref 返回可写位置。", returnStatement.Span);
                                return new BoundReturnStatement { Span = returnStatement.Span };
                            }

                            var location = BindExpression(returnStatement.Value);
                            if (location is not null) ValidateReferenceLocation(location, expected, maximumScopeDepth: 0, returnStatement.Value.Span);
                            return new BoundReturnStatement { Expression = location, IsReferenceReturn = true, Span = returnStatement.Span };
                        }

                        if (returnStatement.IsReferenceReturn)
                        {
                            Error(DiagnosticCodes.InvalidReturn, "只有 ref 方法能使用 return ref。", returnStatement.Span);
                        }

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

                        var value = BindExpressionWithTarget(returnStatement.Value, expected);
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
            if (declaration.IsReference || declaration.HasReferenceInitializer)
            {
                return BindReferenceVariable(declaration);
            }

            var inferType = IsImplicitLocalType(declaration.Type);
            var inferredInitializer = inferType && declaration.Initializer is { } initialValue ? BindExpression(initialValue) : null;
            var type = inferType ? inferredInitializer?.Type : ResolveType(declaration.Type);
            if (inferType && (type is null || type.IsNullType()))
            {
                Error(DiagnosticCodes.TypeMismatch, "var 必须有可以推断类型的初始值。", declaration.Span);
                return null;
            }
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
                var value = inferType ? inferredInitializer : BindExpressionWithTarget(declaration.Initializer, type);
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

        private BoundVariableDeclaration? BindReferenceVariable(VariableDeclarationStatement declaration)
        {
            if (!declaration.IsReference || !declaration.HasReferenceInitializer || declaration.IsConst || declaration.Initializer is null)
            {
                Error(DiagnosticCodes.InvalidInitializer, "ref 局部必须使用 ref 位置初始化，且不能声明为常量。", declaration.Span);
                return null;
            }

            if (CurrentScope.TryGet(declaration.Name, out _))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "当前作用域中已经定义了变量 '" + declaration.Name + "'。", declaration.Span);
                return null;
            }

            var initializer = BindExpression(declaration.Initializer);
            if (initializer is null) return null;
            var type = IsImplicitLocalType(declaration.Type) ? initializer.Type : ResolveType(declaration.Type);
            if (type is null || !ValidateReferenceLocation(initializer, type, _scopes.Count, declaration.Initializer.Span)) return null;
            var local = AllocateLocal(declaration.Name, type, isReadOnly: false, declaration.Span,
                referenceEscapeDepth: ReferenceEscapeDepth(initializer));
            return new BoundVariableDeclaration { Variable = local, Initializer = initializer, Span = declaration.Span };
        }

        private LocalVariableSymbol AllocateLocal(string name, TypeSymbol type, bool isReadOnly, SourceSpan span, int? referenceEscapeDepth = null)
        {
            var local = new LocalVariableSymbol(name, type, _nextSlot, isReadOnly, isParameter: false, span)
            {
                StorageScopeDepth = _scopes.Count,
                IsManagedReference = referenceEscapeDepth.HasValue,
                IsRefLocal = referenceEscapeDepth.HasValue,
                ReferenceEscapeDepth = referenceEscapeDepth ?? 0,
            };
            _slotNames[_nextSlot] = name;
            if (local.IsRefLocal)
            {
                _referenceSlots.Add(_nextSlot);
                _refLocalSlots.Add(_nextSlot);
            }
            else foreach (var offset in type.ReferenceSlotOffsets)
            {
                _referenceSlots.Add(_nextSlot + offset);
            }
            _nextSlot += local.IsRefLocal ? 2 : type.SlotCount;
            CurrentScope.Declare(local);
            return local;
        }

        private BoundStatement BindForeach(ForeachStatement statement)
        {
            var iterable = BindExpression(statement.Iterable);
            if (iterable is not null) iterable = UnwrapQueryGroup(iterable);
            var rawElementType = iterable is null ? null : QueryElementType(iterable) ?? iterable.Type.ElementType ??
                (iterable.Type.IsString ? TypeSymbol.Char : null);
            var pattern = rawElementType is null && iterable is not null ? FindEnumeratorPattern(iterable.Type) : null;
            rawElementType ??= pattern?.Current.ReturnType;
            var elementType = IsImplicitLocalType(statement.ElementType) ? rawElementType ?? TypeSymbol.Error : ResolveType(statement.ElementType);
            if (elementType is null)
            {
                return new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Span };
            }

            if (iterable is null)
            {
                return new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Span };
            }

            if (!iterable.Type.IsErrorType())
            {
                if (rawElementType is { } sourceElement)
                {
                    if (pattern is null && !elementType.IsAssignableFrom(sourceElement))
                    {
                        Error(
                            DiagnosticCodes.TypeMismatch,
                            "foreach 的元素类型 " + elementType + " 与序列元素类型 " + sourceElement + " 不兼容。",
                            statement.Span);
                    }
                }
                else
                {
                    Error(DiagnosticCodes.TypeMismatch, "foreach 需要数组、字符串、查询序列或提供 GetEnumerator、MoveNext 和 Current 的类型，实际类型为 " + iterable.Type + "。", statement.Span);
                }
            }

            PushScope();
            var variable = AllocateLocal(statement.Variable, elementType, isReadOnly: false, statement.Span);
            _loopFinallyDepths.Push(_finallyDepth);
            _breakFinallyDepths.Push(_finallyDepth);
            var body = BindStatement(statement.Body) ?? new BoundBlockStatement { Statements = Array.Empty<BoundStatement>(), Span = statement.Body.Span };
            _loopFinallyDepths.Pop();
            _breakFinallyDepths.Pop();
            PopScope();

            if (pattern is not null)
                return BindEnumeratorLoop(pattern, iterable, current => QueryBlock(statement.Span,
                    QueryDeclare(variable, BindImplicitConversion(current, elementType, statement.Span, "foreach 元素")), body));

            var indexVariable = QueryTemp(TypeSymbol.Int, statement.Span);
            var rawElement = rawElementType is not null && !ReferenceEquals(rawElementType, elementType)
                ? QueryTemp(rawElementType, statement.Span) : null;
            var convertedElement = rawElement is null ? null : BindImplicitConversion(QueryRead(rawElement), elementType, statement.Span, "foreach 元素");

            return new BoundForeachStatement
            {
                Variable = variable,
                IndexVariable = indexVariable,
                Iterable = iterable,
                Body = body,
                IsString = iterable.Type.IsString,
                QueryProducer = QueryProducer(iterable),
                RawElement = rawElement,
                ConvertedElement = convertedElement,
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
            if (!isString && !switchType.IsInt && !switchType.IsEnum && !switchType.IsChar && !switchType.IsBool && !switchType.IsErrorType())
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
                    else if (switchType.IsEnum)
                    {
                        if (!ReferenceEquals(label.Type, switchType) || constant is not int ordinal)
                        {
                            Error(DiagnosticCodes.TypeMismatch, "case 枚举成员必须属于 " + switchType + "。", labelAst.Span);
                            continue;
                        }
                        key = "e:" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

                case AwaitExpression awaited:
                    return BindAwait(awaited);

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
                    return BindConditional(ternary);

                case InterpolatedStringExpression interpolated:
                    return BindInterpolatedString(interpolated);

                case QueryExpression query:
                    return BindQuery(query);

                default:
                    Error(DiagnosticCodes.UnexpectedToken, "不支持的表达式。", expression.Span);
                    return null;
            }
        }

        private BoundExpression BindThis(ThisExpression expression)
        {
            if (IsLexicallyStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "静态方法中不能使用 this。", expression.Span);
                return ErrorExpression(_method.DeclaringType.Type, expression.Span);
            }

            return ThisExpression(expression.Span);
        }

        private static BoundExpression ErrorExpression(TypeSymbol type, SourceSpan span) =>
            new BoundLiteralExpression { Value = null, Type = type, Span = span };

        private BoundExpression? BindExpressionWithTarget(Expression expression, TypeSymbol target)
        {
            if (target.ClassInfo?.DelegateSignature is not { } signature)
                return BindExpression(expression);

            if (expression is LambdaExpression lambda)
                return BindLambda(lambda, target, signature);

            if (expression is IdentifierExpression identifier && HasLocalInScope(identifier.Name) == false && !IsMemberName(identifier.Name))
            {
                var candidates = LexicalDeclaringType.FindMethodsInHierarchy(identifier.Name)
                    .Where(method => method.IsStatic || !IsLexicallyStatic);
                if (candidates.Any())
                    return BindDelegateGroup(candidates, IsLexicallyStatic ? null : ThisExpression(identifier.Span), target, signature, expression.Span);
            }

            if (expression is MemberAccessExpression member)
            {
                if (ResolveTypeExpression(member.Target) is { } owner)
                {
                    var candidates = owner.FindMethodsInHierarchy(member.Member).Where(method => method.IsStatic);
                    if (candidates.Any()) return BindDelegateGroup(candidates, null, target, signature, expression.Span);
                }
                else
                {
                    var receiver = BindExpression(member.Target);
                    if (receiver is null) return null;
                    if (receiver.Type.ClassInfo is { } type)
                    {
                        var candidates = type.IsInterface
                            ? new[] { type }.Concat(type.AllInterfaces).SelectMany(iface => iface.InterfaceMethods)
                                .Where(contract => contract.Name == member.Member).Select(FindInterfaceMethodSymbol).DistinctBy(method => method.SignatureKey)
                            : type.FindMethodsInHierarchy(member.Member).Where(method => !method.IsStatic);
                        if (candidates.Any()) return BindDelegateGroup(candidates, receiver, target, signature, expression.Span);
                    }

                    return BindInstanceMemberRead(receiver, member.Member, member.Span, forAssignment: false);
                }
            }

            return BindExpression(expression);
        }

        private BoundExpression BindLambda(LambdaExpression lambda, TypeSymbol target, MethodSymbol signature)
        {
            TypeSymbol? asyncResult = null;
            if (lambda.IsAsync)
            {
                if (signature.ReturnsByReference || signature.ReturnType.ClassInfo is not { IsTask: true } task ||
                    signature.Parameters.Any(parameter => parameter.IsByReference))
                {
                    Error(DiagnosticCodes.InvalidConversion, "async lambda 需要返回 Task 或 Task<T> 且不含 ref/out 参数的委托。", lambda.Span);
                    return ErrorExpression(target, lambda.Span);
                }
                asyncResult = task.TaskResultType;
            }

            if (lambda.Parameters.Count != signature.Parameters.Count)
            {
                Error(DiagnosticCodes.WrongArgumentCount, "lambda 参数数量与委托签名不匹配。", lambda.Span);
                return ErrorExpression(target, lambda.Span);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var parameters = new List<ParameterSymbol>();
            for (var i = 0; i < lambda.Parameters.Count; i++)
            {
                var parameter = lambda.Parameters[i];
                var required = signature.Parameters[i].Type;
                if (!seen.Add(parameter.Name))
                    Error(DiagnosticCodes.DuplicateParameter, "重复的 lambda 参数 '" + parameter.Name + "'。", parameter.Span);
                if (parameter.Type is { } explicitType && !ReferenceEquals(ResolveType(explicitType), required))
                    Error(DiagnosticCodes.TypeMismatch, "lambda 参数类型与委托签名不匹配。", parameter.Span);
                if (parameter.PassingMode != signature.Parameters[i].PassingMode)
                    Error(DiagnosticCodes.TypeMismatch, "lambda 参数的 ref/out 修饰符与委托签名不匹配。", parameter.Span);
                parameters.Add(new ParameterSymbol(parameter.Name, required, parameter.Span, passingMode: parameter.PassingMode));
            }

            var body = lambda.BlockBody;
            if (body is null && lambda.ExpressionBody is { } expression)
            {
                Statement statement = (asyncResult ?? signature.ReturnType).IsVoid
                    ? new ExpressionStatement { Expression = expression, Span = expression.Span }
                    : new ReturnStatement { Value = expression, IsReferenceReturn = lambda.IsReferenceExpressionBody, Span = expression.Span };
                body = new BlockStatement { Statements = new[] { statement }, Span = lambda.Span };
            }

            var (closure, constructor) = _analyzer.CreateClosureType();
            var method = new MethodSymbol(closure, "$lambda$" + _analyzer._nextLambdaId++, signature.ReturnType, isStatic: false)
            {
                ReturnsByReference = signature.ReturnsByReference,
                AsyncResultType = asyncResult,
                Parameters = parameters,
                Body = body,
                Span = lambda.Span,
                GenericBindings = _method.GenericBindings,
            };
            var binder = new MethodBinder(_analyzer, method, this);
            var boundBody = binder.BindStatements(body?.Statements ?? Array.Empty<Statement>());
            _compilation.BoundMethodBodies[method] = binder.Finish(boundBody, lambda.Span);
            if (!method.BodyReturnType.IsVoid && !EndsWithReturn(boundBody))
                Error(DiagnosticCodes.MissingReturn, "lambda 必须返回 " + method.BodyReturnType.Name + " 类型的值。", lambda.Span);

            var receiver = new BoundNewObjectExpression
            {
                Class = closure,
                Constructor = constructor,
                Arguments = Array.Empty<BoundExpression>(),
                Initializers = binder._closureInitializers.Select(entry => new BoundAssignmentExpression
                {
                    Target = new BoundFieldReadExpression
                    {
                        Field = entry.Field,
                        Receiver = new BoundThisExpression { Type = closure.Type, Context = method, Span = lambda.Span },
                        Type = entry.Field.Type,
                        Span = lambda.Span,
                    },
                    Value = entry.Value,
                    Type = entry.Field.Type,
                    Span = lambda.Span,
                }).ToArray(),
                Type = closure.Type,
                Span = lambda.Span,
            };
            return new BoundNewDelegateExpression { Method = method, Receiver = receiver, Type = target, Span = lambda.Span };
        }

        private BoundExpression BindDelegateGroup(IEnumerable<MethodSymbol> candidates, BoundExpression? receiver,
            TypeSymbol target, MethodSymbol signature, SourceSpan span)
        {
            var matches = candidates.Where(method => !method.IsGenericDefinition && method.ReturnsByReference == signature.ReturnsByReference &&
                ReferenceEquals(method.ReturnType, signature.ReturnType) &&
                method.Parameters.Count == signature.Parameters.Count && method.Parameters.Zip(signature.Parameters)
                    .All(pair => ReferenceEquals(pair.First.Type, pair.Second.Type) && pair.First.PassingMode == pair.Second.PassingMode)).ToArray();
            if (matches.Length != 1)
            {
                Error(DiagnosticCodes.TypeMismatch, "方法组不能唯一匹配委托签名 '" + target.Name + "'。", span);
                return ErrorExpression(target, span);
            }

            var selected = matches[0];
            return new BoundNewDelegateExpression
            {
                Method = selected,
                Receiver = selected.IsStatic ? null : selected.HasManagedReceiver && receiver is not null
                    ? BoxStruct(receiver, _compilation.ObjectType.Type, span) : receiver,
                Type = target,
                Span = span,
            };
        }

        private BoundExpression? BindIdentifier(IdentifierExpression identifier)
        {
            // 1. 局部变量 / 参数
            var local = LookupVariable(identifier.Name);
            if (local != null)
            {
                return new BoundLocalReadExpression { Variable = local, Type = local.Type, Span = identifier.Span };
            }

            var captured = CaptureFromOuter(identifier.Name, identifier.Span);
            if (captured is { } capture)
            {
                return new BoundFieldReadExpression { Receiver = capture.Cell, Field = capture.Variable.Capture!.ValueField, Type = capture.Variable.Type, Span = identifier.Span };
            }

            // 2. 实例字段 / 属性（使用隐式 this）或静态字段 / 属性
            var member = ResolveImplicitMember(identifier.Name, identifier.Span);
            if (member != null)
            {
                return member;
            }

            // 3. 类型名：单独使用是非法的（需要 Type.Member 形式）。
            if (_compilation.FindType(identifier.Name, LexicalDeclaringType) is { } typeInfo)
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
            if (!IsLexicallyStatic)
            {
                var field = LexicalDeclaringType.FindField(name, isStatic: false);
                if (field != null)
                {
                    if (field.IsConst && field.Declaration?.Initializer is null)
                    {
                        Error(DiagnosticCodes.ConstMustBeConstant, "常量 '" + name + "' 没有初始值。", span);
                    }

                    CheckAccess(field.Visibility, field.DeclaringType, span, "字段 '" + name + "'");
                    var receiver = ThisExpression(span);
                    if (receiver.Type.IsStruct)
                    {
                        return new BoundStructFieldExpression { Receiver = receiver, Field = field, Type = field.Type, Span = span };
                    }

                    return new BoundFieldReadExpression
                    {
                        Receiver = receiver,
                        Field = field,
                        Type = field.Type,
                        Span = span,
                    };
                }

                var property = LexicalDeclaringType.FindProperty(name);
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

            var staticField = LexicalDeclaringType.FindField(name, isStatic: true);
            if (staticField != null)
            {
                CheckAccess(staticField.Visibility, staticField.DeclaringType, span, "字段 '" + name + "'");
                return new BoundStaticFieldReadExpression { Field = staticField, Type = staticField.Type, Span = span };
            }

            var staticProperty = LexicalDeclaringType.FindProperty(name);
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

        private BoundExpression ThisExpression(SourceSpan span)
        {
            if (_structReceiver is not null)
            {
                return new BoundLocalReadExpression { Variable = _structReceiver, Type = _structReceiver.Type, Span = span };
            }

            if (_outer is null) return ClosureReceiver(span);
            if (_capturedThis is null)
            {
                var source = _outer.ThisExpression(span);
                _capturedThis = AddClosureField(_closure!, "$this", source.Type, isReadOnly: true);
                _closureInitializers.Add((_capturedThis, source));
            }

            return new BoundFieldReadExpression { Receiver = ClosureReceiver(span), Field = _capturedThis, Type = _capturedThis.Type, Span = span };
        }

        private BoundExpression ClosureReceiver(SourceSpan span) =>
            new BoundThisExpression { Type = _method.DeclaringType.Type, Context = _method, Span = span };

        private bool HasLocalInScope(string name) => LookupVariable(name) is not null || _outer?.HasLocalInScope(name) == true;

        private (LocalVariableSymbol Variable, BoundExpression Cell)? CaptureFromOuter(string name, SourceSpan span)
        {
            if (_outer?.CaptureSource(name, span) is not { } source) return null;
            if (!_captureFields.TryGetValue(source.Variable, out var field))
            {
                field = AddClosureField(_closure!, "$capture$" + _captureFields.Count, source.Cell.Type);
                _captureFields.Add(source.Variable, field);
                _closureInitializers.Add((field, source.Cell));
            }

            var read = new BoundFieldReadExpression { Receiver = ClosureReceiver(span), Field = field, Type = field.Type, Span = span };
            return (source.Variable, read);
        }

        private (LocalVariableSymbol Variable, BoundExpression Cell)? CaptureSource(string name, SourceSpan span)
        {
            if (LookupVariable(name) is not { } variable) return CaptureFromOuter(name, span);
            if (variable.IsManagedReference)
            {
                Error(DiagnosticCodes.AccessViolation, "不能在闭包内捕获 ref/out 变量 '" + name + "'。", span);
                return null;
            }
            if (variable.Capture is null)
            {
                var (cell, ctor) = _analyzer.CreateClosureType();
                var field = AddClosureField(cell, "$value", variable.Type, variable.IsReadOnly);
                var slot = _nextSlot++;
                _referenceSlots.Add(slot);
                var storage = new LocalVariableSymbol("$cell$" + slot, cell.Type, slot, true, false, span);
                variable.Capture = new CapturedVariable(storage, field, ctor);
            }

            var value = new BoundLocalReadExpression { Variable = variable.Capture.Storage, Type = variable.Capture.Storage.Type, Span = span };
            return (variable, value);
        }

        private BoundExpression? BindAwait(AwaitExpression awaited)
        {
            var value = BindExpression(awaited.Operand);
            if (!_method.IsAsync && !_method.IsEntryPoint)
            {
                Error(DiagnosticCodes.InvalidConversion, "await 只能出现在 async 方法或顶层语句中。", awaited.Span);
            }

            if (value is null || value.Type.IsErrorType()) return value;
            if (value.Type.ClassInfo is not { IsTask: true } task)
            {
                Error(DiagnosticCodes.TypeMismatch, "await 需要 Task 或 Task<T>。", awaited.Operand.Span);
                return ErrorExpression(TypeSymbol.Error, awaited.Span);
            }

            return new BoundAwaitExpression { Operand = value, Type = task.TaskResultType, Span = awaited.Span };
        }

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
                    if (!operand.Type.IsInt && !operand.Type.IsEnum)
                    {
                        Error(DiagnosticCodes.InvalidOperandTypes, "'~' 需要 int 操作数，实际为 " + operand.Type + "。", unary.Span);
                    }

                    return new BoundUnaryExpression { Operator = UnaryKind.BitwiseNotInt, Operand = operand, Type = operand.Type.IsEnum ? operand.Type : TypeSymbol.Int, Span = unary.Span };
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

            if (!target.Type.IsNumeric && !target.Type.IsChar)
            {
                Error(DiagnosticCodes.InvalidOperandTypes, "'++'/'--' 只能用于数值类型，实际为 " + target.Type + "。", span);
                return target;
            }

            var type = target.Type;
            var kind = type.IsFloat
                ? (isIncrement ? BinaryKind.AddFloat : BinaryKind.SubtractFloat)
                : (isIncrement ? BinaryKind.AddInt : BinaryKind.SubtractInt);
            var operandType = type.IsFloat ? TypeSymbol.Float : TypeSymbol.Int;
            var binaryOperator = BoundBinaryOperator.Create(kind, type, operandType, type, operandType);
            var literal = new BoundLiteralExpression { Value = type.IsFloat ? (object)1.0 : 1, Type = operandType, Span = span };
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

        private BoundExpression BindConditional(ConditionalExpression expression)
        {
            var condition = BindExpression(expression.Condition);
            var whenTrue = BindExpression(expression.WhenTrue);
            var whenFalse = BindExpression(expression.WhenFalse);
            if (condition is null || whenTrue is null || whenFalse is null) return null!;

            if (!condition.Type.IsBool && !condition.Type.IsErrorType())
            {
                Error(DiagnosticCodes.InvalidOperandTypes, "三元条件必须是 bool，实际为 " + condition.Type + "。", expression.Condition.Span);
            }

            if (whenTrue.Type.IsVoid || whenFalse.Type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, "三元表达式的两个分支必须产生值。", expression.Span);
                return ErrorExpression(TypeSymbol.Error, expression.Span);
            }

            var resultType = whenTrue.Type;
            if (!resultType.IsAssignableFrom(whenFalse.Type))
            {
                if (whenFalse.Type.IsAssignableFrom(resultType))
                {
                    resultType = whenFalse.Type;
                }
                else
                {
                    Error(DiagnosticCodes.InvalidOperandTypes, "三元表达式的两个分支类型不兼容：" + whenTrue.Type + " 与 " + whenFalse.Type + "。", expression.Span);
                    resultType = TypeSymbol.Error;
                }
            }

            whenTrue = BindImplicitConversion(whenTrue, resultType, whenTrue.Span, "三元表达式真分支");
            whenFalse = BindImplicitConversion(whenFalse, resultType, whenFalse.Span, "三元表达式假分支");
            return new BoundConditionalExpression
            {
                Condition = condition,
                WhenTrue = whenTrue,
                WhenFalse = whenFalse,
                Type = resultType,
                Span = expression.Span,
            };
        }

        private BoundExpression BindInterpolatedString(InterpolatedStringExpression expression)
        {
            var template = new StringBuilder();
            var arguments = new List<BoundExpression>();
            foreach (var part in expression.Parts)
            {
                if (part is StringLiteralExpression text)
                {
                    template.Append('{').Append(arguments.Count).Append('}');
                    arguments.Add(new BoundStringLiteralExpression
                    {
                        Value = text.Value,
                        Type = _compilation.StringType.Type,
                        Span = text.Span,
                    });
                    continue;
                }

                var value = BindExpression(part);
                if (value is null) continue;
                template.Append('{').Append(arguments.Count).Append('}');
                arguments.Add(ToStringValue(value, part.Span));
            }

            return new BoundCallExpression
            {
                Method = _compilation.RuntimeStringFormat,
                Arguments = new BoundExpression[]
                    {
                        new BoundStringLiteralExpression { Value = template.ToString(), Type = _compilation.StringType.Type, Span = expression.Span },
                    }
                    .Concat(arguments)
                    .ToArray(),
                Type = _compilation.StringType.Type,
                Span = expression.Span,
            };
        }

        private BoundExpression BindBinary(BinaryExpression binary)
        {
            var left = BindExpression(binary.Left);
            var right = left?.Type.ClassInfo?.IsDelegate == true && binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract
                ? BindExpressionWithTarget(binary.Right, left.Type)
                : BindExpression(binary.Right);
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
            // 枚举允许与常量 0 比较。先完成归一化，再进入同枚举运算分支，
            // 确保由方法返回或转换产生的枚举值也能正确参与比较。
            if (left.Type.IsEnum && right.Type.IsInt && right is BoundLiteralExpression { Value: 0 })
            {
                right = BindImplicitConversion(right, left.Type, right.Span, "枚举比较");
            }
            else if (right.Type.IsEnum && left.Type.IsInt && left is BoundLiteralExpression { Value: 0 })
            {
                left = BindImplicitConversion(left, right.Type, left.Span, "枚举比较");
            }

            if (left.Type.IsEnum && ReferenceEquals(left.Type.ClassInfo, right.Type.ClassInfo))
            {
                var comparison = op switch
                {
                    BinaryOperator.Equal => BinaryKind.EqualInt,
                    BinaryOperator.NotEqual => BinaryKind.NotEqualInt,
                    BinaryOperator.Less => BinaryKind.LessInt,
                    BinaryOperator.LessEqual => BinaryKind.LessEqualInt,
                    BinaryOperator.Greater => BinaryKind.GreaterInt,
                    BinaryOperator.GreaterEqual => BinaryKind.GreaterEqualInt,
                    _ => (BinaryKind?)null,
                };
                if (comparison is { } kind) return Make(kind, left, right, TypeSymbol.Bool, span);

                if (op is BinaryOperator.BitwiseAnd or BinaryOperator.BitwiseOr or BinaryOperator.BitwiseXor)
                {
                    var operation = op switch
                    {
                        BinaryOperator.BitwiseAnd => BinaryKind.BitwiseAndInt,
                        BinaryOperator.BitwiseOr => BinaryKind.BitwiseOrInt,
                        _ => BinaryKind.BitwiseXorInt,
                    };
                    return Make(operation, left, right, left.Type, span);
                }
            }

            switch (op)
            {
                case BinaryOperator.Add or BinaryOperator.Subtract when left.Type.ClassInfo?.IsDelegate == true &&
                    (ReferenceEquals(left.Type, right.Type) || right.Type.IsNullType()):
                    return Make(op == BinaryOperator.Add ? BinaryKind.DelegateCombine : BinaryKind.DelegateRemove,
                        left, right, left.Type, span);

                case BinaryOperator.Add or BinaryOperator.Subtract when left.Type.IsNullType() && right.Type.ClassInfo?.IsDelegate == true:
                    return Make(op == BinaryOperator.Add ? BinaryKind.DelegateCombine : BinaryKind.DelegateRemove,
                        left, right, right.Type, span);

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

            if (expression.Type.IsStruct)
            {
                Error(DiagnosticCodes.InvalidConversion, "结构体必须选择字段才能转换为字符串。", span);
                return ErrorExpression(TypeSymbol.Error, span);
            }

            MethodSymbol? format;
            if (expression.Type.IsInt || expression.Type.IsEnum)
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
            var target = assignment.Operator == AssignmentOperator.Assign && assignment.Target is MemberAccessExpression member
                ? BindMemberAccess(member, forAssignment: true)
                : BindExpression(assignment.Target);
            var value = target is null ? BindExpression(assignment.Value) : BindExpressionWithTarget(assignment.Value, target.Type);
            if (target is null || value is null)
            {
                return null!;
            }

            if (assignment.IsReferenceAssignment)
            {
                if (assignment.Operator != AssignmentOperator.Assign || target is not BoundLocalReadExpression { Variable.IsRefLocal: true } alias)
                {
                    Error(DiagnosticCodes.InvalidAssignmentTarget, "只有 ref 局部可以使用 = ref 重绑定。", assignment.Span);
                    return target;
                }

                ValidateReferenceLocation(value, alias.Type, alias.Variable.ReferenceEscapeDepth, value.Span);
                return new BoundReferenceAssignmentExpression { Variable = alias.Variable, Target = value, Type = alias.Type, Span = assignment.Span };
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
            var operation = binaryOperator == BinaryOperator.Add && target.Type.IsString
                ? Make(BinaryKind.ConcatString, target, ToStringValue(value, assignment.Span), target.Type, assignment.Span)
                : BindBinaryOperator(binaryOperator, readTarget, value, assignment.Span);
            if (operation is not BoundBinaryExpression binaryExpression)
            {
                if (operation.Type.IsString)
                    Error(DiagnosticCodes.TypeMismatch, "字符串拼接的结果不能赋给 " + target.Type + "。", assignment.Span);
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

            if (target is BoundStructFieldExpression && target.Type.SlotCount != binaryExpression.Type.SlotCount)
            {
                Error(DiagnosticCodes.TypeMismatch, "复合赋值不能改变字段占用的槽位数。", assignment.Span);
            }

            if (target is BoundCallExpression { Method.AccessorFor: { } property } &&
                (property.Getter is null || target.Type.SlotCount != binaryExpression.Type.SlotCount))
            {
                Error(DiagnosticCodes.InvalidAssignmentTarget, "属性复合赋值需要 getter，并且不能改变槽位数。", assignment.Span);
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
                case BoundStructFieldExpression field:
                    if (!field.Receiver.HasWritableStorage)
                    {
                        Error(DiagnosticCodes.InvalidAssignmentTarget, "不能修改结构体临时值的字段。", span);
                        return false;
                    }
                    return IsAssignable(field.Receiver, span, context);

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

                case BoundCallExpression { Method.ReturnsByReference: true }:
                case BoundDelegateCallExpression { ReturnsByReference: true }:
                case BoundReferenceAssignmentExpression:
                    if (target.HasWritableStorage) return true;
                    Error(DiagnosticCodes.InvalidAssignmentTarget, "不能写入结构体临时值或只读值返回的位置。", span);
                    return false;

                case BoundCallExpression call when call.Method.IsAccessor && call.Method.AccessorFor is { Setter: not null }:
                    CheckAccess(call.Method.AccessorFor.Visibility, call.Method.AccessorFor.DeclaringType, span, "属性 '" + call.Method.AccessorFor.Name + "'");
                    if (call.Receiver is { Type.IsStruct: true, HasWritableStorage: false })
                    {
                        Error(DiagnosticCodes.InvalidAssignmentTarget, "不能修改结构体临时值或只读值的属性。", span);
                        return false;
                    }
                    return true;

                case BoundCallExpression call when call.Method.IsAccessor:
                    Error(DiagnosticCodes.ReadOnlyProperty, "属性 '" + (call.Method.AccessorFor?.Name ?? call.Method.Name) + "' 是只读的。", span);
                    return false;

                default:
                    Error(DiagnosticCodes.InvalidAssignmentTarget, context + "的目标不可赋值，必须是变量、字段、数组元素或属性。", span);
                    return false;
            }
        }

        private bool ValidateReferenceLocation(BoundExpression location, TypeSymbol expected, int maximumScopeDepth, SourceSpan span)
        {
            if (expected.IsVoid || !ReferenceEquals(location.Type, expected) || !location.HasWritableStorage)
            {
                Error(DiagnosticCodes.InvalidConversion, "ref 位置必须可写且类型与声明完全相同。", span);
                return false;
            }

            if (ReferenceEscapeDepth(location) > maximumScopeDepth)
            {
                Error(DiagnosticCodes.AccessViolation, "该位置的生命周期太短，不能通过 ref 转义。", span);
                return false;
            }

            return true;
        }

        private int ReferenceEscapeDepth(BoundExpression expression) => expression switch
        {
            BoundLocalReadExpression local => local.Variable.IsManagedReference
                ? local.Variable.ReferenceEscapeDepth : local.Variable.StorageScopeDepth,
            BoundStructFieldExpression field => ReferenceEscapeDepth(field.Receiver),
            BoundCallExpression call => Math.Max(call.Receiver is { Type.IsStruct: true } receiver ? ReferenceEscapeDepth(receiver) : 0,
                ReferenceArgumentEscapeDepth(call.Arguments)),
            BoundDelegateCallExpression call => ReferenceArgumentEscapeDepth(call.Arguments),
            BoundReferenceAssignmentExpression assignment => assignment.Variable.ReferenceEscapeDepth,
            BoundStaticFieldReadExpression or BoundFieldReadExpression or BoundArrayIndexExpression => 0,
            _ => _scopes.Count,
        };

        private int ReferenceArgumentEscapeDepth(IReadOnlyList<BoundExpression> arguments) => arguments
            .OfType<BoundReferenceArgumentExpression>()
            .Where(argument => argument.PassingMode == ParameterPassingMode.Ref)
            .Select(argument => ReferenceEscapeDepth(argument.Target)).DefaultIfEmpty(0).Max();

        // ---------------------------------------------------------------- 成员访问与调用 ----------------------------------------------------------------

        private ClassInfo? ResolveTypeExpression(Expression expression)
        {
            var names = new Stack<string>();
            while (expression is MemberAccessExpression member)
            {
                names.Push(member.Member);
                expression = member.Target;
            }

            if (expression is not IdentifierExpression identifier || HasLocalInScope(identifier.Name) || IsMemberName(identifier.Name))
            {
                return null;
            }

            names.Push(identifier.Name);
            return _compilation.FindType(string.Join(".", names), LexicalDeclaringType);
        }

        private BoundExpression BindMemberAccess(MemberAccessExpression access, bool forAssignment = false)
        {
            var span = access.Span;

            // Type.Member
            if (ResolveTypeExpression(access.Target) is { } typeInfo)
            {
                return BindStaticMemberAccess(typeInfo, access.Member, span, forAssignment);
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

            return BindInstanceMemberRead(instance, access.Member, span, forAssignment);
        }

        private bool IsMemberName(string name) => ResolveImplicitMember(name, SourceSpan.None) != null;

        private BoundExpression BindStaticMemberAccess(ClassInfo type, string member, SourceSpan span, bool forAssignment = false)
        {
            if (type.IsEnum && type.EnumValues.TryGetValue(member, out var enumValue))
            {
                return new BoundLiteralExpression { Value = enumValue, Type = type.Type, Span = span };
            }

            var field = type.FindField(member, isStatic: true);
            if (field != null)
            {
                CheckAccess(field.Visibility, field.DeclaringType, span, "字段 '" + member + "'");
                return new BoundStaticFieldReadExpression { Field = field, Type = field.Type, Span = span };
            }

            var property = type.FindProperty(member);
            if (property is { IsStatic: true } && (forAssignment ? property.Setter ?? property.Getter : property.Getter) is { } accessor)
            {
                CheckAccess(property.Visibility, property.DeclaringType, span, "属性 '" + member + "'");
                return new BoundCallExpression
                {
                    Method = accessor,
                    Receiver = null,
                    Arguments = Array.Empty<BoundExpression>(),
                    Type = property.Type,
                    Span = span,
                };
            }

            Error(DiagnosticCodes.UndefinedMember, "类型 '" + type.Name + "' 没有静态成员 '" + member + "'。", span);
            return ErrorExpression(type.Type, span);
        }

        private BoundExpression BindInstanceMemberRead(BoundExpression instance, string member, SourceSpan span, bool forAssignment = false)
        {
            if (!instance.Type.IsReferenceLike && !instance.Type.IsStruct)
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
                if (instance.Type.IsStruct)
                {
                    return new BoundStructFieldExpression { Receiver = instance, Field = field, Type = field.Type, Span = span };
                }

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

                var accessor = forAssignment ? property.Setter ?? property.Getter : property.Getter;
                if (accessor is null)
                {
                    Error(DiagnosticCodes.UndefinedMember, "属性 '" + member + "' 没有 get 访问器。", span);
                    return instance;
                }

                CheckAccess(property.Visibility, property.DeclaringType, span, "属性 '" + member + "'");
                return new BoundCallExpression
                {
                    Method = accessor,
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
            if (call.Callee is IdentifierExpression callable && LookupVariable(callable.Name) is { } local)
            {
                var value = new BoundLocalReadExpression { Variable = local, Type = local.Type, Span = callable.Span };
                return BindDelegateCall(value, call);
            }

            if (call.Callee is IdentifierExpression capturedName && CaptureFromOuter(capturedName.Name, capturedName.Span) is { } captured)
            {
                var value = new BoundFieldReadExpression { Receiver = captured.Cell, Field = captured.Variable.Capture!.ValueField, Type = captured.Variable.Type, Span = capturedName.Span };
                return BindDelegateCall(value, call);
            }

            if (call.Callee is IdentifierExpression memberName && ResolveImplicitMember(memberName.Name, memberName.Span) is { } memberValue)
                return BindDelegateCall(memberValue, call);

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

                if (_compilation.FindType(builtin.Name, LexicalDeclaringType) is { } typeInfo)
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

            if (call.Callee is ThisConstructorCallExpression)
            {
                var owner = _method.DeclaringType;
                if (!_method.IsConstructor || owner.IsStruct)
                {
                    Error(DiagnosticCodes.ConstructorViolation, "this(...) 初始化器只适用于类构造函数。", call.Span);
                    return ErrorExpression(TypeSymbol.Void, call.Span);
                }

                return BindOverloadedCall(owner.FindConstructors(), ThisExpression(call.Span), call.Arguments,
                    call.Span, call.Span, allowVirtualDispatch: false);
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
                return BindDelegateCall(callee, call);
            }

            return callee!;
        }

        private BoundExpression BindDelegateCall(BoundExpression value, CallExpression call)
        {
            if (value.Type.ClassInfo?.DelegateSignature is not { } signature)
            {
                Error(DiagnosticCodes.NotCallable, "表达式不可调用。", call.Callee.Span);
                return value;
            }

            if (call.TypeArguments.Count > 0)
                Error(DiagnosticCodes.TypeMismatch, "委托调用不能指定类型实参。", call.Span);
            var boundCall = (BoundCallExpression)BindResolvedCall(signature, null, call.Arguments, call.Callee.Span, call.Span);
            return new BoundDelegateCallExpression
            {
                ReturnsByReference = signature.ReturnsByReference,
                Delegate = value,
                Arguments = boundCall.Arguments,
                Type = signature.ReturnType,
                Span = call.Span,
            };
        }

        private BoundExpression BindDirectCall(IdentifierExpression identifier, CallExpression call)
        {
            var candidates = LexicalDeclaringType.FindMethodsInHierarchy(identifier.Name).ToArray();
            if (candidates.Length == 0)
            {
                Error(DiagnosticCodes.UndefinedFunction, "未定义的方法 '" + identifier.Name + "'。", identifier.Span);
                return null!;
            }

            if (IsLexicallyStatic || candidates.All(method => method.IsStatic))
            {
                var statics = candidates.Where(method => method.IsStatic).ToArray();
                if (statics.Length == 0)
                {
                    Error(DiagnosticCodes.AccessViolation, "静态方法中不能直接调用实例方法 '" + identifier.Name + "'，请先取得对象。", identifier.Span);
                    return null!;
                }

                return BindOverloadedCall(statics, receiver: null, call.Arguments, identifier.Span, call.Span, typeArguments: call.TypeArguments);
            }

            return BindOverloadedCall(candidates, ThisExpression(identifier.Span), call.Arguments, identifier.Span, call.Span, typeArguments: call.TypeArguments);
        }

        private BoundExpression BindBaseMethodCall(MemberAccessExpression baseAccess, CallExpression call)
        {
            if (IsLexicallyStatic)
            {
                Error(DiagnosticCodes.AccessViolation, "静态方法中不能使用 base。", call.Span);
                return null!;
            }

            var baseType = LexicalDeclaringType.BaseType;
            var baseMethods = baseType?.FindMethodsInHierarchy(baseAccess.Member).Where(method => !method.IsStatic).ToArray() ?? Array.Empty<MethodSymbol>();
            if (baseMethods.Length == 0)
            {
                Error(DiagnosticCodes.UndefinedMember, "基类中没有方法 '" + baseAccess.Member + "'。", call.Span);
                return null!;
            }

            // 基类调用是静态绑定：即便方法本身是虚方法，也调用基类的实现。
            return BindOverloadedCall(baseMethods, ThisExpression(call.Span), call.Arguments, call.Span, call.Span, allowVirtualDispatch: false, typeArguments: call.TypeArguments);
        }

        private BoundExpression BindBaseConstructorCall(CallExpression call)
        {
            // 允许位置：用户构造函数（.ctor）与编译器合成的基类构造转发方法（.super）。
            if (!_method.IsConstructor && _method.Name != MethodSymbol.BaseConstructorName)
            {
                Error(DiagnosticCodes.ConstructorViolation, "base(...) 只能用于构造函数中。", call.Span);
                return null!;
            }

            var baseType = _method.DeclaringType.BaseType;
            if (baseType is null)
            {
                Error(DiagnosticCodes.ConstructorViolation, "该类型没有可调用的基类构造函数。", call.Span);
                return ErrorExpression(TypeSymbol.Void, call.Span);
            }
            var baseConstructors = baseType.FindConstructors().ToArray();
            if (baseConstructors.Length == 0)
            {
                Error(DiagnosticCodes.ConstructorViolation, "基类没有可调用的构造函数。", call.Span);
                return null!;
            }

            return BindOverloadedCall(baseConstructors, ThisExpression(call.Span), call.Arguments, call.Span, call.Span, typeArguments: call.TypeArguments);
        }

        /// <summary>
        /// 接口契约方法对应的 <see cref="MethodSymbol"/>：编译器在接口类型的方法表里预先生成，
        /// 携带接口槽位，从而在调用点生成虚分派。
        /// </summary>
        private MethodSymbol FindInterfaceMethodSymbol(InterfaceMethodSymbol contract)
        {
            if (contract.GenericDefinition is { } genericDefinition)
            {
                return genericDefinition;
            }

            if (_interfaceMethodCache.TryGetValue(contract, out var cached))
            {
                return cached;
            }

            var iface = contract.DeclaringInterface;
            var symbol = new MethodSymbol(iface, contract.Name, contract.ReturnType, isStatic: false)
            {
                ReturnsByReference = contract.ReturnsByReference,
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
            if (ResolveTypeExpression(memberAccess.Target) is { } typeInfo)
            {
                if (typeInfo.IsTask && typeInfo.GenericTemplateName is null && memberAccess.Member == "Yield")
                {
                    if (call.Arguments.Count != 0 || call.TypeArguments.Count != 0)
                    {
                        Error(DiagnosticCodes.WrongArgumentCount, "Task.Yield() 不接受参数。", span);
                    }
                    return new BoundYieldTaskExpression { Type = typeInfo.Type, Span = span };
                }
                if (typeInfo.FindField(memberAccess.Member, isStatic: true)?.Type.ClassInfo?.IsDelegate == true ||
                    typeInfo.FindProperty(memberAccess.Member) is { IsStatic: true, Type.ClassInfo.IsDelegate: true })
                    return BindDelegateCall(BindStaticMemberAccess(typeInfo, memberAccess.Member, span), call);

                var staticMethods = typeInfo.FindMethodsInHierarchy(memberAccess.Member).Where(method => method.IsStatic).ToArray();
                if (staticMethods.Length == 0)
                {
                    Error(DiagnosticCodes.UndefinedMember, "类型 '" + typeInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                    return null!;
                }

                return BindOverloadedCall(staticMethods, receiver: null, call.Arguments, span, span, typeArguments: call.TypeArguments);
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

            if (classInfo.IsDelegate && memberAccess.Member == "Invoke") return BindDelegateCall(instance, call);
            if (classInfo.FindField(memberAccess.Member, isStatic: false)?.Type.ClassInfo?.IsDelegate == true ||
                classInfo.FindProperty(memberAccess.Member) is { IsStatic: false, Type.ClassInfo.IsDelegate: true })
                return BindDelegateCall(BindInstanceMemberRead(instance, memberAccess.Member, span), call);

            // 接口类型上的调用：在接口的契约方法表中查找，并按接口槽位虚分派。
            if (classInfo.IsInterface)
            {
                var contracts = new[] { classInfo }.Concat(classInfo.AllInterfaces)
                    .SelectMany(iface => iface.InterfaceMethods)
                    .Where(contract => contract.Name == memberAccess.Member)
                    .Select(FindInterfaceMethodSymbol)
                    .DistinctBy(contract => contract.SignatureKey)
                    .ToArray();
                if (contracts.Length == 0)
                {
                    Error(DiagnosticCodes.UndefinedMember, "接口 '" + classInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                    return instance;
                }

                return BindOverloadedCall(contracts, instance, call.Arguments, span, span, typeArguments: call.TypeArguments);
            }

            var methods = classInfo.FindMethodsInHierarchy(memberAccess.Member).Where(method => !method.IsStatic).ToArray();
            if (methods.Length == 0)
            {
                var property = classInfo.FindProperty(memberAccess.Member);
                Error(property is not null ? DiagnosticCodes.NotCallable : DiagnosticCodes.UndefinedMember,
                    property is not null ? "'" + memberAccess.Member + "' 是属性，不能作为方法调用。" : "类型 '" + classInfo.Name + "' 没有方法 '" + memberAccess.Member + "'。", span);
                return instance;
            }

            return BindOverloadedCall(methods, instance, call.Arguments, span, span, typeArguments: call.TypeArguments);
        }

        /// <summary>绑定实参并做隐式转换；返回调用节点。</summary>
        private BoundExpression BindResolvedCall(
            MethodSymbol method,
            BoundExpression? receiver,
            IReadOnlyList<Expression> argumentExpressions,
            SourceSpan nameSpan,
            SourceSpan span,
            bool allowVirtualDispatch = true,
            IReadOnlyList<BoundExpression?>? preBoundArguments = null)
        {
            var parameters = method.Parameters;
            var paramsParameter = method.ParamsParameter;
            var paramsIndex = paramsParameter is null ? -1 : parameters.Count - 1;

            // 先绑定全部实参表达式（保持从左到右的求值与诊断顺序）。
            var rawArguments = new List<BoundExpression?>(argumentExpressions.Count);
            foreach (var expression in argumentExpressions)
            {
                rawArguments.Add(preBoundArguments is null ? BindCallArgument(expression) : preBoundArguments[rawArguments.Count]);
            }

            // params 调用形式判定：
            //  - 实参个数与参数个数不同 → 展开为数组；
            //  - 实参个数相同但最后一个实参不是 params 数组类型 → 同样展开（例如 Foo(1) / Foo(1, 2)）。
            var isExpanded = paramsIndex >= 0 && argumentExpressions.Count != parameters.Count;
            if (paramsIndex >= 0 && argumentExpressions.Count == parameters.Count)
            {
                isExpanded = argumentExpressions[paramsIndex] is LambdaExpression || rawArguments[paramsIndex] is { } lastArgument &&
                    !lastArgument.Type.IsErrorType() && !parameters[paramsIndex].Type.IsAssignableFrom(lastArgument.Type);
            }

            for (var i = 0; i < argumentExpressions.Count; i++)
            {
                if (argumentExpressions[i] is not LambdaExpression lambda) continue;
                if (isExpanded && i >= paramsIndex)
                {
                    rawArguments[i] = BindExpressionWithTarget(lambda, parameters[paramsIndex].Type.ElementType!);
                }
                else if (i < parameters.Count)
                {
                    rawArguments[i] = BindExpressionWithTarget(lambda, parameters[i].Type);
                }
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

                    boundArguments.Add(BindParameterArgument(bound, parameters[i], argumentExpressions[i].Span));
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

                    if (bound is BoundReferenceArgumentExpression)
                        Error(DiagnosticCodes.TypeMismatch, "params 数组元素不能使用 ref 或 out。", argumentExpressions[i].Span);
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
                        bound = BindParameterArgument(bound, parameters[i], argumentExpressions[i].Span);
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

        private BoundExpression BindOverloadedCall(
            IEnumerable<MethodSymbol> candidates,
            BoundExpression? receiver,
            IReadOnlyList<Expression> argumentExpressions,
            SourceSpan nameSpan,
            SourceSpan span,
            bool allowVirtualDispatch = true,
            IReadOnlyList<TypeReference>? typeArguments = null)
        {
            var boundArguments = argumentExpressions.Select(BindCallArgument).ToArray();
            var explicitTypes = Array.Empty<TypeSymbol>();
            if (typeArguments is { Count: > 0 })
            {
                var genericCandidates = candidates.Where(method => method.IsGenericDefinition).ToArray();
                var matchingArity = genericCandidates.Where(method => method.GenericTypeParameters.Count == typeArguments.Count).ToArray();
                if (matchingArity.Length == 0)
                {
                    if (genericCandidates.Length == 0)
                        Error(DiagnosticCodes.UndefinedFunction, "无法实例化泛型方法。", span);
                    else
                        Error(DiagnosticCodes.TypeMismatch, "泛型方法 '" + genericCandidates[0].Name + "' 的类型参数数量不匹配。", span);
                    return null!;
                }

                candidates = matchingArity;
                explicitTypes = new TypeSymbol[typeArguments.Count];
                for (var i = 0; i < explicitTypes.Length; i++)
                {
                    var argument = typeArguments[i];
                    if (ResolveType(argument) is not { } type) return null!;
                    if (type.IsVoid)
                    {
                        Error(DiagnosticCodes.TypeMismatch, "泛型方法类型实参不能是 void。", argument.Span);
                        return null!;
                    }
                    explicitTypes[i] = type;
                }
            }

            var methods = new List<MethodSymbol>();
            string? genericFailure = null;
            foreach (var candidate in candidates)
            {
                if (!candidate.IsGenericDefinition)
                {
                    methods.Add(candidate);
                    continue;
                }

                if (InstantiateGenericMethod(candidate, explicitTypes, boundArguments, out var failure) is { } method)
                    methods.Add(method);
                else
                    genericFailure ??= failure;
            }

            if (methods.Count == 0)
            {
                if (genericFailure is not null)
                    Error(DiagnosticCodes.TypeMismatch, genericFailure, span);
                else
                    Error(DiagnosticCodes.UndefinedFunction, "无法实例化泛型方法。", span);
                return null!;
            }
            var viable = methods
                .Select(method => (Method: method, Cost: ConversionCost(method, argumentExpressions, boundArguments)))
                .Where(candidate => candidate.Cost >= 0)
                .OrderBy(candidate => candidate.Cost)
                .ToArray();

            if (viable.Length == 0)
            {
                Error(DiagnosticCodes.WrongArgumentCount,
                    "方法没有接受当前参数列表的重载。", span);
                return BindResolvedCall(methods[0], receiver, argumentExpressions, nameSpan, span, allowVirtualDispatch, boundArguments);
            }

            var bestCost = viable[0].Cost;
            var tied = viable.Where(candidate => candidate.Cost == bestCost).Select(candidate => candidate.Method).ToArray();
            var selected = tied.FirstOrDefault(method => tied.All(other => ReferenceEquals(method, other) || IsMoreSpecific(method, other, boundArguments.Length)));
            if (selected is null)
            {
                Error(DiagnosticCodes.InvalidOperandTypes, "方法调用在多个重载之间存在歧义。", span);
                selected = tied[0];
            }

            if (allowVirtualDispatch && selected.IsVirtual && selected.ClosedGenericDefinition is { } definition)
            {
                BindClosedVirtualSlot(selected, definition, span);
            }
            else if (selected.ClosedGenericDefinition is not null)
            {
                _analyzer.BindGenericMethodBody(selected, span);
            }

            return BindResolvedCall(selected, selected.IsStatic ? null : receiver, argumentExpressions, nameSpan, span, allowVirtualDispatch, boundArguments);
        }

        private static bool IsMoreSpecific(MethodSymbol candidate, MethodSymbol other, int argumentCount)
        {
            var moreSpecific = false;
            for (var i = 0; i < argumentCount; i++)
            {
                var left = candidate.Parameters[Math.Min(i, candidate.Parameters.Count - 1)].Type;
                var right = other.Parameters[Math.Min(i, other.Parameters.Count - 1)].Type;
                if (ReferenceEquals(left, right)) continue;
                if (!right.IsAssignableFrom(left)) return false;
                moreSpecific = true;
            }

            return moreSpecific || candidate.GenericBindings.Count == 0 && other.GenericBindings.Count > 0;
        }

        private BoundExpression? BindCallArgument(Expression expression)
        {
            if (expression is LambdaExpression) return null;
            if (expression is OutVariableExpression declaration)
            {
                var inferType = IsImplicitLocalType(declaration.Type);
                var type = inferType ? TypeSymbol.Error : ResolveType(declaration.Type) ?? TypeSymbol.Error;
                return new BoundOutVariableExpression { Name = declaration.Name, Type = type, InferType = inferType, Span = declaration.Span };
            }
            if (expression is not ReferenceArgumentExpression reference) return BindExpression(expression);
            if (BindExpression(reference.Target) is not { } target) return null;
            if (!target.HasWritableStorage)
                Error(DiagnosticCodes.InvalidAssignmentTarget, "ref 和 out 实参必须是可写的变量、字段或数组元素。", reference.Span);
            return new BoundReferenceArgumentExpression
            {
                Target = target, PassingMode = reference.PassingMode, Type = target.Type, Span = reference.Span,
            };
        }

        private BoundExpression BindParameterArgument(BoundExpression argument, ParameterSymbol parameter, SourceSpan span)
        {
            if (argument is BoundOutVariableExpression declaration)
            {
                if (parameter.PassingMode != ParameterPassingMode.Out ||
                    !declaration.InferType && !ReferenceEquals(parameter.Type, declaration.Type))
                    Error(DiagnosticCodes.TypeMismatch, "out 变量声明的类型必须与 out 形参相同。", declaration.Span);

                if (CurrentScope.TryGet(declaration.Name, out _))
                    Error(DiagnosticCodes.DuplicateDeclaration, "当前作用域中已经定义了变量 '" + declaration.Name + "'。", declaration.Span);
                var local = AllocateLocal(declaration.Name, declaration.InferType ? parameter.Type : declaration.Type,
                    isReadOnly: false, declaration.Span);
                return new BoundReferenceArgumentExpression
                {
                    Target = new BoundLocalReadExpression { Variable = local, Type = local.Type, Span = declaration.Span },
                    Type = local.Type, PassingMode = ParameterPassingMode.Out, Span = declaration.Span,
                };
            }

            if (parameter.IsByReference || argument is BoundReferenceArgumentExpression)
            {
                if (argument is not BoundReferenceArgumentExpression reference || reference.PassingMode != parameter.PassingMode ||
                    !ReferenceEquals(parameter.Type, argument.Type))
                {
                    Error(DiagnosticCodes.TypeMismatch, "参数 '" + parameter.Name + "' 的 ref/out 修饰符和类型必须精确匹配。", span);
                }
                return argument;
            }

            return BindImplicitConversion(argument, parameter.Type, span, "参数 '" + parameter.Name + "'");
        }

        private int ConversionCost(MethodSymbol method, IReadOnlyList<Expression> expressions, IReadOnlyList<BoundExpression?> arguments)
        {
            var parameters = method.Parameters;
            var paramsIndex = method.ParamsParameter is null ? -1 : parameters.Count - 1;
            if (paramsIndex < 0 && arguments.Count != parameters.Count || paramsIndex >= 0 && arguments.Count < paramsIndex)
            {
                return -1;
            }

            var isExpanded = paramsIndex >= 0 && (arguments.Count != parameters.Count ||
                expressions[paramsIndex] is LambdaExpression ||
                arguments[paramsIndex] is { } last && !parameters[paramsIndex].Type.IsAssignableFrom(last.Type));
            var cost = isExpanded ? 1 : 0;
            for (var i = 0; i < arguments.Count; i++)
            {
                var parameter = !isExpanded || i < paramsIndex ? parameters[i] : null;
                if (arguments[i] is BoundOutVariableExpression declaration)
                {
                    if (parameter?.PassingMode != ParameterPassingMode.Out ||
                        !declaration.InferType && !ReferenceEquals(parameter.Type, declaration.Type)) return -1;
                    continue;
                }
                if (arguments[i] is BoundReferenceArgumentExpression reference)
                {
                    if (parameter?.PassingMode != reference.PassingMode || !ReferenceEquals(parameter.Type, reference.Type)) return -1;
                    continue;
                }
                if (parameter?.IsByReference == true) return -1;

                if (expressions[i] is LambdaExpression lambda)
                {
                    var target = isExpanded && i >= paramsIndex ? parameters[paramsIndex].Type.ElementType : parameters[i].Type;
                    if (target?.ClassInfo?.DelegateSignature is not { } signature || signature.Parameters.Count != lambda.Parameters.Count ||
                        (lambda.IsAsync && (signature.ReturnType.ClassInfo?.IsTask != true || signature.Parameters.Any(parameter => parameter.IsByReference))))
                    {
                        return -1;
                    }

                    for (var j = 0; j < lambda.Parameters.Count; j++)
                    {
                        if (lambda.Parameters[j].PassingMode != signature.Parameters[j].PassingMode) return -1;
                        if (lambda.Parameters[j].Type is { } annotation && !ReferenceEquals(ResolveType(annotation), signature.Parameters[j].Type))
                        {
                            return -1;
                        }
                    }

                    if (paramsIndex >= 0 && i >= paramsIndex) cost++;
                    continue;
                }

                if (arguments[i] is not { } argument)
                {
                    continue;
                }

                if (paramsIndex >= 0 && i == paramsIndex && arguments.Count == parameters.Count &&
                    parameters[paramsIndex].Type.IsAssignableFrom(argument.Type))
                {
                    var directArrayCost = ConversionCost(argument.Type, parameters[paramsIndex].Type);
                    if (directArrayCost < 0) return -1;
                    cost += directArrayCost;
                    continue;
                }

                var parameterType = paramsIndex >= 0 && i >= paramsIndex
                    ? parameters[paramsIndex].Type.ElementType!
                    : parameters[i].Type;
                var conversion = ConversionCost(argument.Type, parameterType);
                if (conversion < 0)
                {
                    return -1;
                }

                cost += conversion + (paramsIndex >= 0 && i >= paramsIndex ? 1 : 0);
            }

            return cost;
        }

        private MethodSymbol? InstantiateGenericMethod(
            MethodSymbol template,
            IReadOnlyList<TypeSymbol> explicitArguments,
            IReadOnlyList<BoundExpression?> arguments,
            out string? failure)
        {
            var declaration = template.GenericDeclaration!;
            failure = null;
            Dictionary<string, TypeSymbol> bindings;
            if (explicitArguments.Count > 0)
            {
                bindings = BindGenericTypeArguments(template, explicitArguments);
            }
            else
            {
                bindings = new Dictionary<string, TypeSymbol>(template.GenericTypeParameters.Count, StringComparer.Ordinal);
                for (var index = 0; index < arguments.Count; index++)
                {
                    if (arguments[index] is not { } argument || argument.Type.IsErrorType()) continue;
                    var parameterIndex = Math.Min(index, template.Parameters.Count - 1);
                    if (parameterIndex < 0 || index >= template.Parameters.Count && template.ParamsParameter is null) break;
                    var formal = declaration.Parameters[parameterIndex].Type;
                    if (template.Parameters[parameterIndex].IsParams && (arguments.Count != template.Parameters.Count || !argument.Type.IsArray))
                    {
                        formal = formal with { IsArray = false };
                    }

                    InferGenericType(template, formal, argument.Type, bindings);
                }

                if (bindings.Count != template.GenericTypeParameters.Count)
                {
                    failure = "无法从实参推断泛型方法 '" + template.Name + "' 的类型参数。";
                    return null;
                }
            }

            var typeArguments = template.GenericTypeParameters.Select(parameter => bindings[parameter]).ToArray();
            var constraintSource = template.GenericConstraintSource;
            var constraintBindings = ReferenceEquals(constraintSource, template)
                ? bindings
                : BindGenericTypeArguments(constraintSource, typeArguments);
            foreach (var constraint in constraintSource.GenericConstraints)
            {
                if (!constraintBindings.TryGetValue(constraint.ParameterName, out var argument))
                {
                    Error(DiagnosticCodes.UndefinedType, "未知类型参数 '" + constraint.ParameterName + "'。", constraint.Span);
                    return null;
                }

                var requiredType = constraint.RequiredType is { } required ? ResolveType(required, constraintBindings, constraintSource.DeclaringType) : null;
                if (!CompilationBuilder.SatisfiesConstraint(argument, constraint.Kind, requiredType))
                {
                    failure = "类型 '" + argument.Name + "' 不满足泛型方法的约束。";
                    return null;
                }
            }

            return CloseGenericMethod(template, bindings);
        }

        private MethodSymbol? CloseGenericMethod(MethodSymbol template, IReadOnlyDictionary<string, TypeSymbol> bindings)
        {
            var declaration = template.GenericDeclaration!;
            var argumentNames = string.Join(",", template.GenericTypeParameters.Select(parameter => bindings[parameter].Name));
            var key = (template, argumentNames);
            if (_analyzer._genericInstances.TryGetValue(key, out var existing)) return existing;
            var returnType = ResolveType(declaration.ReturnType, bindings, template.DeclaringType);
            if (returnType is null) return null;
            var parameters = new ParameterSymbol[template.Parameters.Count];
            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = template.Parameters[i];
                var parameterType = ResolveType(declaration.Parameters[i].Type, bindings, template.DeclaringType);
                if (parameterType is null) return null;
                parameters[i] = new ParameterSymbol(parameter.Name, parameterType, parameter.Span, parameter.IsParams, parameter.PassingMode);
            }

            var instanceName = template.Name + "<" + argumentNames + ">";
            var instance = new MethodSymbol(template.DeclaringType, instanceName, returnType, template.IsStatic)
            {
                ReturnsByReference = template.ReturnsByReference,
                AsyncResultType = template.IsAsync ? returnType.ClassInfo!.TaskResultType : null,
                Parameters = parameters,
                Body = template.Body,
                IsUserCode = template.IsUserCode,
                IsVirtual = template.IsVirtual,
                IsOverride = template.IsOverride,
                VirtualSlot = template.VirtualSlot,
                Span = template.Span,
                GenericBindings = bindings,
                ClosedGenericDefinition = template,
            };

            _analyzer._genericInstances.Add(key, instance);
            _compilation.AddMethod(instance.QualifiedName + "/" + instance.SignatureKey, instance);
            return instance;
        }

        private static Dictionary<string, TypeSymbol> BindGenericTypeArguments(MethodSymbol template, IReadOnlyList<TypeSymbol> arguments)
        {
            var bindings = new Dictionary<string, TypeSymbol>(template.GenericTypeParameters.Count, StringComparer.Ordinal);
            for (var i = 0; i < template.GenericTypeParameters.Count; i++)
            {
                bindings.Add(template.GenericTypeParameters[i], arguments[i]);
            }

            return bindings;
        }

        private void BindClosedVirtualSlot(MethodSymbol selected, MethodSymbol definition, SourceSpan span)
        {
            var root = definition.VirtualDefinition;
            var arguments = definition.GenericTypeParameters.Select(parameter => selected.GenericBindings[parameter]).ToArray();
            var key = (root, string.Join(",", arguments.Select(type => type.Name)));
            if (_analyzer._closedVirtualSlots.TryGetValue(key, out var slot))
            {
                selected.VirtualSlot = slot;
                return;
            }

            if (_analyzer._genericMethodBindingDepth >= 128 || _analyzer._nextGenericVirtualSlot > ushort.MaxValue)
            {
                Error(DiagnosticCodes.InvalidConversion, "泛型虚方法 '" + selected.Name + "' 的实例化深度或虚槽数超过上限。", span);
                return;
            }

            // 同一泛型虚槽可由实现体递归调用。先登记槽，再绑定实现体。
            slot = _analyzer._nextGenericVirtualSlot++;
            _analyzer._closedVirtualSlots.Add(key, slot);
            selected.VirtualSlot = slot;
            var targets = new HashSet<MethodSymbol>();
            foreach (var receiver in _compilation.OrderedTypes)
            {
                if (receiver.IsInterface || FindGenericDispatchTarget(receiver, root) is not { } template)
                {
                    continue;
                }

                if (CloseGenericMethod(template, BindGenericTypeArguments(template, arguments)) is { } target)
                {
                    receiver.BindGenericVirtualSlot(slot, target);
                    targets.Add(target);
                }
            }

            foreach (var target in targets)
            {
                _analyzer.BindGenericMethodBody(target, span);
            }
        }

        private static MethodSymbol? FindGenericDispatchTarget(ClassInfo receiver, MethodSymbol root)
        {
            if (!root.DeclaringType.IsInterface)
            {
                return ClassHierarchy.IsDerivedFrom(receiver, root.DeclaringType) ? FindGenericClassOverride(receiver, root) : null;
            }

            if (receiver.GenericInterfaceImplementations is not { } implementations)
            {
                return null;
            }

            if (!implementations.TryGetValue(root, out var implementation))
            {
                // 泛型接口变异保留契约声明位置，优先使用接收者已准确实现的接口。
                foreach (var iface in receiver.AllInterfaces)
                {
                    if (iface.GenericTemplateName != root.DeclaringType.GenericTemplateName ||
                        !root.DeclaringType.Type.IsAssignableFrom(iface.Type))
                    {
                        continue;
                    }

                    var variant = iface.InterfaceMethods.Select(method => method.GenericDefinition).FirstOrDefault(candidate =>
                        candidate is not null && ReferenceEquals(candidate.GenericDeclaration, root.GenericDeclaration));
                    if (variant is not null && implementations.TryGetValue(variant, out implementation))
                    {
                        break;
                    }
                }
            }

            return implementation is { IsVirtual: true } ? FindGenericClassOverride(receiver, implementation.VirtualDefinition) : implementation;
        }

        private static MethodSymbol FindGenericClassOverride(ClassInfo receiver, MethodSymbol root)
        {
            for (ClassInfo? current = receiver; current is not null; current = current.BaseType)
            {
                foreach (var candidate in current.FindDeclaredMethods(root.Name))
                {
                    if (ReferenceEquals(candidate.VirtualDefinition, root)) return candidate;
                }
            }

            return root;
        }

        private void InferGenericType(MethodSymbol template, TypeReference parameter, TypeSymbol argument, Dictionary<string, TypeSymbol> bindings)
        {
            if (parameter.IsArray)
            {
                if (argument.ElementType is not { } element) return;
                parameter = parameter with { IsArray = false };
                argument = element;
            }

            if (parameter.Name is not { } name || argument.IsNullType() || argument.IsErrorType()) return;
            if (parameter.TypeArguments.Count == 0)
            {
                if (template.GenericTypeParameters.Contains(name) &&
                    (!bindings.TryGetValue(name, out var prior) || argument.IsAssignableFrom(prior)))
                {
                    bindings[name] = argument;
                }
                return;
            }

            var argumentInfo = argument.ClassInfo;
            var genericName = _analyzer._builder.FindGenericTemplate(name, template.DeclaringType.Declaration?.Namespace);
            if (argumentInfo is null || genericName is null) return;

            foreach (var owner in new[] { argumentInfo }.Concat(argumentInfo.AllInterfaces))
            {
                if (owner.GenericTemplateName != genericName || owner.Declaration is not { } declaration) continue;
                for (var i = 0; i < parameter.TypeArguments.Count; i++)
                {
                    InferGenericType(template, parameter.TypeArguments[i], owner.TypeBindings[declaration.TypeParameters[i]], bindings);
                }
                return;
            }
        }

        private static int ConversionCost(TypeSymbol source, TypeSymbol target)
        {
            if (ReferenceEquals(source, target)) return 0;
            if (target.IsEnum && source.IsInt) return 1;
            if (source.IsEnum && target.IsInt) return 1;
            if (source.IsInt && target.IsFloat) return 1;
            if (ReferenceEquals(source, TypeSymbol.Null) && target.IsReferenceLike) return 1;
            if (target.IsAssignableFrom(source)) return 2;
            return -1;
        }

        private static object? DefaultValueOf(TypeSymbol type)
        {
            if (type.IsInt || type.IsEnum) return 0;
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
                    if (single.Type.IsVoid)
                    {
                        Error(DiagnosticCodes.TypeMismatch, "print 的参数必须产生一个值。", call.Arguments[0].Span);
                        return ErrorExpression(TypeSymbol.Error, call.Span);
                    }
                    if (single.Type.IsStruct)
                    {
                        Error(DiagnosticCodes.InvalidConversion, "print 不支持直接输出结构体，请输出字段。", call.Span);
                        return ErrorExpression(TypeSymbol.Error, call.Span);
                    }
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

            if (type.IsStruct && type.ClassInfo is { } structType)
            {
                var structConstructors = structType.FindConstructors().ToArray();
                BoundCallExpression? constructorCall = null;
                if (structConstructors.Any(constructor => newExpression.Arguments.Count > 0
                    ? constructor.IsUserCode
                    : constructor.Parameters.Count == 0 || constructor.ParamsParameter is not null && constructor.Parameters.Count == 1))
                {
                    constructorCall = BindOverloadedCall(structConstructors, receiver: null, newExpression.Arguments,
                        newExpression.Span, newExpression.Span) as BoundCallExpression;
                    if (constructorCall is null)
                    {
                        return ErrorExpression(type, newExpression.Span);
                    }
                }

                if (constructorCall is null && newExpression.Arguments.Count > 0 && newExpression.Initializers.Count > 0)
                {
                    Error(DiagnosticCodes.InvalidInitializer, "结构体创建不能同时使用位置参数和字段初始化器。", newExpression.Span);
                    return ErrorExpression(type, newExpression.Span);
                }

                var structInitializers = new List<BoundStructInitializer>();
                var seenMembers = new HashSet<string>(StringComparer.Ordinal);
                if (constructorCall is null && newExpression.Arguments.Count > 0)
                {
                    var fields = structType.DeclaredInstanceFields.Where(field => !field.IsAutoPropertyBacking).ToArray();
                    if (newExpression.Arguments.Count != fields.Length)
                    {
                        Error(DiagnosticCodes.WrongArgumentCount,
                            "结构体位置构造需要 " + fields.Length + " 个字段值，实际为 " + newExpression.Arguments.Count + "。",
                            newExpression.Span);
                        return ErrorExpression(type, newExpression.Span);
                    }

                    for (var i = 0; i < fields.Length; i++)
                    {
                        CheckAccess(fields[i].Visibility, fields[i].DeclaringType, newExpression.Arguments[i].Span,
                            "字段 '" + fields[i].Name + "'");
                        var value = BindExpressionWithTarget(newExpression.Arguments[i], fields[i].Type);
                        if (value is not null)
                        {
                            structInitializers.Add(new BoundStructInitializer(fields[i], null, BindImplicitConversion(value, fields[i].Type,
                                newExpression.Arguments[i].Span, "结构体字段初始化")));
                        }
                    }

                    return new BoundNewStructExpression { Type = type, Initializers = structInitializers, Span = newExpression.Span };
                }

                foreach (var initializer in newExpression.Initializers)
                {
                    var field = structType.FindField(initializer.MemberName, isStatic: false);
                    var property = structType.FindProperty(initializer.MemberName);
                    var setter = property is { IsStatic: false } ? property.Setter : null;
                    if (field is null && setter is null || !seenMembers.Add(initializer.MemberName))
                    {
                        Error(DiagnosticCodes.InvalidInitializer, "无效或重复的结构体成员初始化器 '" + initializer.MemberName + "'。", initializer.Span);
                        continue;
                    }
                    CheckAccess(field?.Visibility ?? property!.Visibility, structType, initializer.Span, "成员 '" + initializer.MemberName + "'");
                    var memberType = field?.Type ?? property!.Type;
                    var value = BindExpressionWithTarget(initializer.Value, memberType);
                    if (value is not null)
                        structInitializers.Add(new BoundStructInitializer(field, setter,
                            BindImplicitConversion(value, memberType, initializer.Span, "结构体成员初始化")));
                }
                return new BoundNewStructExpression
                {
                    Type = type,
                    Constructor = constructorCall?.Method,
                    Arguments = constructorCall?.Arguments ?? Array.Empty<BoundExpression>(),
                    Initializers = structInitializers,
                    Span = newExpression.Span,
                };
            }

            if (newExpression.Arguments.Count == 0 && newExpression.Initializers.Count == 0 && type.IsNullablePrimitive &&
                newExpression.Type.Name is { } genericName && (_method.GenericBindings.ContainsKey(genericName) || LexicalDeclaringType.TypeBindings.ContainsKey(genericName)))
            {
                return new BoundLiteralExpression { Value = DefaultValueOf(type), Type = type, Span = newExpression.Span };
            }

            var classInfo = type.ClassInfo;
            if (classInfo is null || classInfo.IsInterface || classInfo.IsEnum || classInfo.IsTask)
            {
                Error(DiagnosticCodes.InvalidConversion, "不能实例化类型 " + type + "。", newExpression.Span);
                return null!;
            }

            if (classInfo.IsDelegate)
            {
                if (newExpression.Arguments.Count != 1 || newExpression.Initializers.Count != 0)
                {
                    Error(DiagnosticCodes.WrongArgumentCount, "委托构造需要一个方法组。", newExpression.Span);
                    return ErrorExpression(type, newExpression.Span);
                }

                return BindExpressionWithTarget(newExpression.Arguments[0], type) ?? ErrorExpression(type, newExpression.Span);
            }

            var constructors = classInfo.FindConstructors().ToArray();
            if (constructors.Length == 0)
            {
                Error(DiagnosticCodes.UndefinedFunction, "类型 '" + classInfo.Name + "' 没有构造函数。", newExpression.Span);
                return null!;
            }

            if (BindOverloadedCall(constructors, receiver: null, newExpression.Arguments, newExpression.Span, newExpression.Span) is not BoundCallExpression call)
            {
                return ErrorExpression(type, newExpression.Span);
            }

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

                if (field is null && property is not { IsStatic: false, Setter: not null })
                {
                    Error(DiagnosticCodes.InvalidInitializer, "对象初始化器需要可写的实例成员 '" + initializer.MemberName + "'。", initializer.Span);
                    continue;
                }
                if (field is { IsConst: true })
                {
                    Error(DiagnosticCodes.CannotAssignConstant, "不能给常量字段 '" + initializer.MemberName + "' 赋值。", initializer.Span);
                    continue;
                }

                var targetType = field?.Type ?? property!.Type;
                var value = BindExpressionWithTarget(initializer.Value, targetType);
                if (value is null)
                {
                    continue;
                }

                CheckAccess(field?.Visibility ?? property!.Visibility, field?.DeclaringType ?? property!.DeclaringType, initializer.Span, "成员 '" + initializer.MemberName + "'");
                var converted = BindImplicitConversion(value, targetType, initializer.Value.Span, "初始化器 '" + initializer.MemberName + "'");
                var target = field != null
                    ? (BoundExpression)new BoundFieldReadExpression { Receiver = new BoundThisExpression { Type = type, Context = _method, Span = initializer.Span }, Field = field, Type = field.Type, Span = initializer.Span }
                    : new BoundCallExpression
                    {
                        Method = property!.Setter!,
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
                Constructor = call.Method,
                Arguments = call.Arguments,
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

                if (operand.Type.IsStruct && target.IsAssignableFrom(operand.Type))
                {
                    return BoxStruct(operand, target, cast.Span);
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

            if (operand.Type.IsStruct)
            {
                operand = BoxStruct(operand, _compilation.ObjectType.Type, expression.Span);
            }

            if ((!target.IsReferenceLike && !target.IsStruct) || !operand.Type.IsReferenceLike)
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

            if (target.IsEnum && expression is BoundLiteralExpression { Value: 0, Type.IsInt: true })
            {
                return new BoundLiteralExpression { Value = 0, Type = target, Span = span };
            }

            if (target.IsAssignableFrom(expression.Type))
            {
                if (expression.Type.IsStruct && target.IsReferenceLike) return BoxStruct(expression, target, span);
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

            if ((target.IsEnum && (from.IsInt || from.IsEnum)) || (target.IsInt && from.IsEnum))
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.EnumConversion, Type = target, Span = span };
            }

            if (target.IsAssignableFrom(from))
            {
                if (from.IsStruct && target.IsReferenceLike) return BoxStruct(expression, target, span);
                if (from.IsInt && target.IsFloat)
                {
                    return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.IntToFloat, Type = target, Span = span };
                }

                if (target.ClassInfo is { IsInterface: true } ||
                    (target.ClassInfo?.IsDelegate == true && from.ClassInfo?.IsDelegate == true))
                {
                    return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.CastReference, Type = target, Span = span };
                }

                return expression;
            }

            if (target.IsStruct && from.IsReferenceLike && from.IsAssignableFrom(target))
            {
                return new BoundConversionExpression { Operand = expression, Kind = ConversionKind.UnboxValue, Type = target, Span = span };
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

        private static BoundConversionExpression BoxStruct(BoundExpression expression, TypeSymbol target, SourceSpan span) =>
            new() { Operand = expression, Kind = ConversionKind.BoxValue, Type = target, Span = span };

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

        private TypeSymbol? ResolveType(
            TypeReference reference,
            IReadOnlyDictionary<string, TypeSymbol>? methodBindings = null,
            ClassInfo? owner = null)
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
            var bindings = (owner ?? LexicalDeclaringType).TypeBindings;
            if (reference.TypeArguments.Count == 0 && (methodBindings ?? _method.GenericBindings).TryGetValue(reference.Name, out var methodType))
            {
                return reference.IsArray ? TypeSymbol.MakeArray(methodType) : methodType;
            }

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
                    var argument = ResolveType(argumentReference, methodBindings, owner);
                    if (argument is null)
                    {
                        return null;
                    }

                    argumentNames.Add(argument.Name);
                }

                var namespaceName = (owner ?? LexicalDeclaringType).Declaration?.Namespace;
                var templateName = _analyzer._builder.FindGenericTemplate(reference.Name, namespaceName);
                var mangledName = (templateName ?? reference.Name) + "<" + string.Join(", ", argumentNames) + ">";
                if (_compilation.FindType(mangledName) is not { } genericInfo)
                {
                    if (templateName is not null)
                    {
                        throw new SemanticPhase.GenericTypeRequired(new CompilationBuilder.GenericTypeRequest(templateName, argumentNames, reference.Span));
                    }

                    Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + mangledName + "'。", reference.Span);
                    return null;
                }

                return reference.IsArray ? TypeSymbol.MakeArray(genericInfo.Type) : genericInfo.Type;
            }

            if (_compilation.FindType(reference.Name, owner ?? LexicalDeclaringType) is not { } info)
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
                    if (!ClassHierarchy.IsDerivedFrom(LexicalDeclaringType, declaringType))
                    {
                        Error(DiagnosticCodes.AccessViolation, what + " 是受保护的（protected），只有 '" + declaringType.Name + "' 及其派生类可以访问。", span);
                    }

                    return;

                case MemberVisibility.Private:
                    if (!ReferenceEquals(LexicalDeclaringType, declaringType))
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
