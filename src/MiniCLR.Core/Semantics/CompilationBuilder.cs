using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>
/// 构建一次编译的类型环境。解析顺序：
///  1. 建立用户类型骨架（名字 → ClassInfo），并创建内建 object / string / exception；
///  2. 解析基类与接口，检查循环继承；
///  3. 声明字段（含自动属性后备字段）、属性、方法签名；
///  4. 合成构造函数、属性访问器、实例初始化方法、基类构造调用；
///  5. 分配实例槽位、静态槽位与虚方法槽位，合并继承来的字段；
///  6. 登记所有方法。
/// </summary>
internal sealed class CompilationBuilder
{
    private readonly DiagnosticBag _diagnostics;
    private readonly Compilation _compilation;
    private readonly Dictionary<string, ClassInfo> _userTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDeclaration> _genericTemplates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClassInfo> _genericInstances = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, TypeSymbol> EmptyBindings = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
    private readonly List<ClassInfo> _ordered = new();

    internal CompilationBuilder(DiagnosticBag diagnostics)
    {
        _diagnostics = diagnostics;
        _compilation = Compilation.CreateInternal(_ordered);
    }

    private void Error(string code, string message, SourceSpan span) =>
        _diagnostics.ReportError(code, message, span, CompilationStage.SemanticAnalysis);

    /// <summary>构建编译环境。</summary>
    internal Compilation Build(IReadOnlyList<TypeDeclaration> declarations, IReadOnlyList<Statement>? topLevelStatements = null)
    {
        CreateBuiltInTypes();
        RegisterGenericTemplates(declarations);
        CreateUserTypeShells(declarations);
        InstantiateGenericReferences(declarations, topLevelStatements);
        ResolveBaseTypes();
        _compilation.SetTypes(_userTypes);
        _compilation.AttachBuiltInMethods();
        if (!OrderClassesByInheritance() || !ResolveInterfaceInheritance())
        {
            return _compilation;
        }

        DeclareMembers();

        foreach (var info in _ordered)
        {
            if (info.IsUserDefined)
            {
                ConstructorSynthesizer.SynthesizeType(info);
            }
        }

        AllocateLayout();
        ValidateContracts();
        RegisterMethods();

        return _compilation;
    }

    private bool OrderClassesByInheritance()
    {
        var depths = new Dictionary<ClassInfo, int>(_ordered.Count);
        var active = new HashSet<ClassInfo>();
        var path = new List<ClassInfo>();
        foreach (var type in _ordered)
        {
            ClassInfo? current = type;
            var depth = -1;
            while (current is not null)
            {
                if (depths.TryGetValue(current, out var baseDepth))
                {
                    depth = baseDepth;
                    break;
                }

                if (!active.Add(current))
                {
                    var cycle = path.Skip(path.IndexOf(current)).Append(current).Select(t => t.Name);
                    Error(DiagnosticCodes.DuplicateDeclaration, "检测到循环继承：" + string.Join(" -> ", cycle) + "。", current.Span);
                    return false;
                }

                path.Add(current);
                current = current.BaseType;
            }

            for (var i = path.Count - 1; i >= 0; i--)
            {
                depths.Add(path[i], ++depth);
                active.Remove(path[i]);
            }

            path.Clear();
        }

        // 保留同一继承深度下的声明顺序。
        var sorted = _ordered.OrderBy(type => depths[type]).ToArray();

        _ordered.Clear();
        _ordered.AddRange(sorted);
        return true;
    }

    private bool ResolveInterfaceInheritance()
    {
        var completed = new HashSet<ClassInfo>();
        var active = new HashSet<ClassInfo>();
        var pending = new Stack<(ClassInfo Interface, int ParentIndex)>();
        foreach (var type in _ordered)
        {
            if (!type.IsInterface || completed.Contains(type))
            {
                continue;
            }

            active.Add(type);
            pending.Push((type, 0));
            while (pending.TryPop(out var entry))
            {
                var (iface, parentIndex) = entry;
                if (parentIndex == iface.Interfaces.Count)
                {
                    iface.AllInterfaces = CollectInterfaces(iface.Interfaces);
                    active.Remove(iface);
                    completed.Add(iface);
                    continue;
                }

                var parent = iface.Interfaces[parentIndex];
                pending.Push((iface, parentIndex + 1));
                if (completed.Contains(parent))
                {
                    continue;
                }

                if (!active.Add(parent))
                {
                    var cycle = pending.Reverse().Select(frame => frame.Interface)
                        .SkipWhile(current => !ReferenceEquals(current, parent)).Append(parent).Select(current => current.Name);
                    Error(DiagnosticCodes.DuplicateDeclaration, "检测到循环接口继承：" + string.Join(" -> ", cycle) + "。", iface.Span);
                    return false;
                }

                pending.Push((parent, 0));
            }
        }

        return true;
    }

    private static IReadOnlyList<ClassInfo> CollectInterfaces(
        IReadOnlyList<ClassInfo> direct, IReadOnlyList<ClassInfo>? inherited = null)
    {
        if (direct.Count == 0)
        {
            return inherited ?? Array.Empty<ClassInfo>();
        }

        var seen = new HashSet<ClassInfo>();
        var result = new List<ClassInfo>();
        void Add(ClassInfo iface)
        {
            if (seen.Add(iface))
            {
                result.Add(iface);
            }
        }

        foreach (var iface in direct)
        {
            Add(iface);
            foreach (var parent in iface.AllInterfaces)
            {
                Add(parent);
            }
        }

        if (inherited is not null)
        {
            foreach (var iface in inherited)
            {
                Add(iface);
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- 内建类型 ----------------------------------------------------------------

    private void CreateBuiltInTypes()
    {
        var objectType = NewType("object", ClassKind.Class, isBuiltIn: true);
        var stringType = NewType("string", ClassKind.String, isBuiltIn: true);
        var exceptionType = NewType("exception", ClassKind.Exception, isBuiltIn: true);

        objectType.BaseType = null;
        stringType.BaseType = objectType;
        exceptionType.BaseType = objectType;

        _compilation.SetBuiltInRoots(objectType, stringType, exceptionType);
        BuiltInLibrary.DeclareMethods(_compilation, stringType, exceptionType);
        BuiltInLibrary.DeclareGeneratedMethods(_compilation);
    }

    private ClassInfo NewType(string name, ClassKind kind, bool isBuiltIn)
    {
        var info = new ClassInfo(name, kind);
        _userTypes[name] = info;

        if (isBuiltIn)
        {
            _ordered.Insert(0, info);
        }
        else
        {
            _ordered.Add(info);
        }

        return info;
    }

    // ---------------------------------------------------------------- 用户类型骨架 ----------------------------------------------------------------

    private void CreateUserTypeShells(IReadOnlyList<TypeDeclaration> declarations)
    {
        foreach (var declaration in declarations)
        {
            if (declaration.TypeParameters.Count > 0)
            {
                // 泛型模板在 RegisterGenericTemplates 中登记，按需单态实例化。
                continue;
            }

            if (_userTypes.ContainsKey(declaration.Name) || _genericTemplates.ContainsKey(declaration.Name))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "类型 '" + declaration.Name + "' 重复定义。", declaration.Span);
                continue;
            }

            if (declaration.Name is "object" or "string" or "exception")
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "不能重新定义内建类型 '" + declaration.Name + "'。", declaration.Span);
                continue;
            }

            var info = new ClassInfo(declaration.Name, declaration.IsInterface ? ClassKind.Interface : ClassKind.Class)
            {
                Span = declaration.Span,
                Declaration = declaration,
            };
            _userTypes[declaration.Name] = info;
            _ordered.Add(info);
        }
    }

    private void ResolveBaseTypes()
    {
        for (var index = 0; index < _ordered.Count; index++)
        {
            var info = _ordered[index];
            var declaration = info.Declaration;
            if (declaration is null)
            {
                continue;
            }

            var resolvedInterfaces = new List<ClassInfo>();
            foreach (var typeRef in declaration.Interfaces)
            {
                var resolved = ResolveReferenceType(typeRef, "接口", info);
                if (resolved is null)
                {
                    continue;
                }

                if (!resolved.IsInterface)
                {
                    Error(DiagnosticCodes.UndefinedType, "'" + resolved.Name + "' 不是接口，不能用于实现。", typeRef.Span);
                    continue;
                }

                if (!resolvedInterfaces.Contains(resolved))
                {
                    resolvedInterfaces.Add(resolved);
                }
            }

            if (info.IsInterface)
            {
                info.BaseType = null;
                info.Interfaces = resolvedInterfaces;
                continue;
            }

            ClassInfo baseType;
            if (declaration.BaseClass is null)
            {
                baseType = _compilation.ObjectType;
            }
            else
            {
                baseType = ResolveReferenceType(declaration.BaseClass, "基类", info) ?? _compilation.ObjectType;
                if (baseType.IsInterface)
                {
                    Error(DiagnosticCodes.UndefinedType, "'" + baseType.Name + "' 是接口，不能作为基类。", declaration.BaseClass.Span);
                    baseType = _compilation.ObjectType;
                }
                else if (baseType.IsBuiltIn)
                {
                    Error(DiagnosticCodes.UndefinedType, "内建类型 '" + baseType.Name + "' 不能被继承。", declaration.BaseClass.Span);
                    baseType = _compilation.ObjectType;
                }
            }

            info.BaseType = baseType;
            info.Interfaces = resolvedInterfaces;
        }

    }

    private ClassInfo? ResolveReferenceType(TypeReference reference, string context, ClassInfo? owner = null)
    {
        if (reference.BuiltIn is not null)
        {
            Error(DiagnosticCodes.UndefinedType, "内建类型不能用作" + context + "。", reference.Span);
            return null;
        }

        if (reference.IsArray)
        {
            Error(DiagnosticCodes.UndefinedType, "数组类型不能用作" + context + "。", reference.Span);
            return null;
        }

        if (reference.Name is { } name)
        {
            var bindings = owner?.TypeBindings;
            if (reference.TypeArguments.Count > 0)
            {
                return EnsureGenericInstance(name, reference.TypeArguments, bindings ?? EmptyBindings, reference.Span);
            }

            if (_userTypes.TryGetValue(name, out var info))
            {
                return info;
            }

            if (_genericTemplates.ContainsKey(name))
            {
                Error(DiagnosticCodes.UndefinedType, "泛型类型 '" + name + "' 需要类型实参。", reference.Span);
                return null;
            }
        }

        Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + (reference.Name ?? "?") + "'。", reference.Span);
        return null;
    }

    // ---------------------------------------------------------------- 泛型模板与单态实例化 ----------------------------------------------------------------

    /// <summary>登记泛型类型模板（class Box&lt;T&gt; 等）；模板本身不参与布局，按使用处实例化。</summary>
    private void RegisterGenericTemplates(IReadOnlyList<TypeDeclaration> declarations)
    {
        var nonGenericNames = new HashSet<string>(
            declarations.Where(d => d.TypeParameters.Count == 0).Select(d => d.Name),
            StringComparer.Ordinal);

        foreach (var declaration in declarations)
        {
            if (declaration.TypeParameters.Count == 0)
            {
                continue;
            }

            if (declaration.Name is "object" or "string" or "exception")
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "不能重新定义内建类型 '" + declaration.Name + "'。", declaration.Span);
                continue;
            }

            if (_genericTemplates.ContainsKey(declaration.Name) || nonGenericNames.Contains(declaration.Name))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "类型 '" + declaration.Name + "' 重复定义。", declaration.Span);
                continue;
            }

            if (declaration.IsInterface)
            {
                Error(DiagnosticCodes.UndefinedType, "暂不支持泛型接口 '" + declaration.Name + "'。", declaration.Span);
                continue;
            }

            var seenParameters = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in declaration.TypeParameters)
            {
                if (!seenParameters.Add(parameter))
                {
                    Error(DiagnosticCodes.DuplicateParameter, "泛型类型 '" + declaration.Name + "' 中重复的类型参数 '" + parameter + "'。", declaration.Span);
                }
            }

            _genericTemplates[declaration.Name] = declaration;
        }
    }

    /// <summary>预扫描整个程序的类型引用，实例化所有被使用的泛型类型（含嵌套与自引用）。</summary>
    private void InstantiateGenericReferences(IReadOnlyList<TypeDeclaration> declarations, IReadOnlyList<Statement>? topLevelStatements)
    {
        foreach (var declaration in declarations)
        {
            if (declaration.TypeParameters.Count > 0)
            {
                continue; // 模板在实例化时按具体类型参数扫描
            }

            ScanDeclaration(declaration, EmptyBindings);
        }

        if (topLevelStatements is not null)
        {
            ScanStatements(topLevelStatements, EmptyBindings);
        }
    }

    /// <summary>取得（或创建）泛型类型的单态实例，例如 Box + [int] → Box&lt;int&gt;。</summary>
    private ClassInfo? EnsureGenericInstance(string templateName, IReadOnlyList<TypeReference> argumentReferences, IReadOnlyDictionary<string, TypeSymbol> bindings, SourceSpan span)
    {
        if (!_genericTemplates.TryGetValue(templateName, out var template))
        {
            Error(DiagnosticCodes.UndefinedType, "类型 '" + templateName + "' 不是泛型类型。", span);
            return null;
        }

        if (argumentReferences.Count != template.TypeParameters.Count)
        {
            Error(
                DiagnosticCodes.TypeMismatch,
                "泛型类型 '" + templateName + "' 需要 " + template.TypeParameters.Count + " 个类型参数，但提供了 " + argumentReferences.Count + " 个。",
                span);
            return null;
        }

        var arguments = new List<TypeSymbol>(argumentReferences.Count);
        foreach (var argumentReference in argumentReferences)
        {
            var argument = ResolveGenericArgument(argumentReference, bindings);
            if (argument is null)
            {
                return null;
            }

            arguments.Add(argument);
        }

        var name = templateName + "<" + string.Join(", ", arguments.Select(a => a.Name)) + ">";
        if (_genericInstances.TryGetValue(name, out var existing))
        {
            return existing;
        }

        var typeBindings = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        for (var i = 0; i < template.TypeParameters.Count; i++)
        {
            typeBindings[template.TypeParameters[i]] = arguments[i];
        }

        var info = new ClassInfo(name, ClassKind.Class)
        {
            Span = template.Span,
            Declaration = template,
            GenericTemplateName = template.Name,
            TypeBindings = typeBindings,
            BaseType = _compilation.ObjectType,
        };
        _genericInstances[name] = info;
        _userTypes[name] = info;
        _ordered.Add(info);

        // 在该实例化的类型参数绑定下扫描模板：触发嵌套泛型实例化与自引用实例化。
        ScanDeclaration(template, typeBindings);
        return info;
    }

    /// <summary>解析泛型实参（可使用外层类型参数绑定，也允许嵌套泛型实例化）。</summary>
    private TypeSymbol? ResolveGenericArgument(TypeReference reference, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        if (reference.BuiltIn is { } builtIn)
        {
            var primitive = builtIn switch
            {
                BuiltInType.Int => TypeSymbol.Int,
                BuiltInType.Float => TypeSymbol.Float,
                BuiltInType.Bool => TypeSymbol.Bool,
                BuiltInType.String => _compilation.StringType.Type,
                BuiltInType.Char => TypeSymbol.Char,
                _ => null,
            };

            if (primitive is null)
            {
                Error(DiagnosticCodes.UndefinedType, "类型实参不能是 void。", reference.Span);
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(primitive) : primitive;
        }

        if (reference.Name is null)
        {
            Error(DiagnosticCodes.UndefinedType, "无效的类型实参。", reference.Span);
            return null;
        }

        if (reference.TypeArguments.Count == 0 && bindings.TryGetValue(reference.Name, out var bound))
        {
            return reference.IsArray ? TypeSymbol.MakeArray(bound) : bound;
        }

        if (reference.TypeArguments.Count > 0)
        {
            var instance = EnsureGenericInstance(reference.Name, reference.TypeArguments, bindings, reference.Span);
            if (instance is null)
            {
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(instance.Type) : instance.Type;
        }

        if (_userTypes.TryGetValue(reference.Name, out var info))
        {
            return reference.IsArray ? TypeSymbol.MakeArray(info.Type) : info.Type;
        }

        if (_genericTemplates.ContainsKey(reference.Name))
        {
            Error(DiagnosticCodes.UndefinedType, "泛型类型 '" + reference.Name + "' 需要类型实参。", reference.Span);
            return null;
        }

        Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + reference.Name + "'。", reference.Span);
        return null;
    }

    private void ScanDeclaration(TypeDeclaration declaration, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        if (declaration.BaseClass is not null)
        {
            ScanTypeReference(declaration.BaseClass, bindings);
        }

        foreach (var iface in declaration.Interfaces)
        {
            ScanTypeReference(iface, bindings);
        }

        foreach (var member in declaration.Members)
        {
            switch (member)
            {
                case FieldDeclaration field:
                    ScanTypeReference(field.Type, bindings);
                    if (field.Initializer is not null)
                    {
                        ScanExpression(field.Initializer, bindings);
                    }

                    break;

                case PropertyDeclaration property:
                    ScanTypeReference(property.Type, bindings);
                    if (property.Initializer is not null)
                    {
                        ScanExpression(property.Initializer, bindings);
                    }

                    if (property.Getter is not null)
                    {
                        ScanStatement(property.Getter, bindings);
                    }

                    if (property.Setter is not null)
                    {
                        ScanStatement(property.Setter, bindings);
                    }

                    break;

                case MethodDeclaration method:
                    ScanTypeReference(method.ReturnType, bindings);
                    foreach (var parameter in method.Parameters)
                    {
                        ScanTypeReference(parameter.Type, bindings);
                    }

                    if (method.Body is not null)
                    {
                        ScanStatement(method.Body, bindings);
                    }

                    break;
            }
        }
    }

    private void ScanTypeReference(TypeReference reference, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        if (reference.BuiltIn is null && reference.Name is { } name && reference.TypeArguments.Count > 0 && _genericTemplates.ContainsKey(name))
        {
            EnsureGenericInstance(name, reference.TypeArguments, bindings, reference.Span);
            return;
        }

        foreach (var argument in reference.TypeArguments)
        {
            ScanTypeReference(argument, bindings);
        }
    }

    private void ScanStatements(IReadOnlyList<Statement> statements, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        foreach (var statement in statements)
        {
            ScanStatement(statement, bindings);
        }
    }

    private void ScanStatement(Statement statement, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        switch (statement)
        {
            case BlockStatement block:
                ScanStatements(block.Statements, bindings);
                break;
            case VariableDeclarationStatement declaration:
                ScanTypeReference(declaration.Type, bindings);
                if (declaration.Initializer is not null)
                {
                    ScanExpression(declaration.Initializer, bindings);
                }

                break;
            case ExpressionStatement expressionStatement:
                ScanExpression(expressionStatement.Expression, bindings);
                break;
            case IfStatement ifStatement:
                ScanExpression(ifStatement.Condition, bindings);
                ScanStatement(ifStatement.Then, bindings);
                if (ifStatement.Else is not null)
                {
                    ScanStatement(ifStatement.Else, bindings);
                }

                break;
            case WhileStatement whileStatement:
                ScanExpression(whileStatement.Condition, bindings);
                ScanStatement(whileStatement.Body, bindings);
                break;
            case ForStatement forStatement:
                if (forStatement.Initializer is not null)
                {
                    ScanStatement(forStatement.Initializer, bindings);
                }

                if (forStatement.Condition is not null)
                {
                    ScanExpression(forStatement.Condition, bindings);
                }

                if (forStatement.Increment is not null)
                {
                    ScanExpression(forStatement.Increment, bindings);
                }

                ScanStatement(forStatement.Body, bindings);
                break;
            case ForeachStatement foreachStatement:
                ScanTypeReference(foreachStatement.ElementType, bindings);
                ScanExpression(foreachStatement.Iterable, bindings);
                ScanStatement(foreachStatement.Body, bindings);
                break;
            case SwitchStatement switchStatement:
                ScanExpression(switchStatement.Value, bindings);
                foreach (var section in switchStatement.Sections)
                {
                    foreach (var label in section.Labels)
                    {
                        ScanExpression(label, bindings);
                    }

                    ScanStatements(section.Statements, bindings);
                }

                break;
            case ReturnStatement returnStatement:
                if (returnStatement.Value is not null)
                {
                    ScanExpression(returnStatement.Value, bindings);
                }

                break;
            case ThrowStatement throwStatement:
                ScanExpression(throwStatement.Value, bindings);
                break;
            case TryStatement tryStatement:
                ScanStatement(tryStatement.TryBlock, bindings);
                if (tryStatement.CatchBlock is not null)
                {
                    ScanStatement(tryStatement.CatchBlock, bindings);
                }

                if (tryStatement.FinallyBlock is not null)
                {
                    ScanStatement(tryStatement.FinallyBlock, bindings);
                }

                break;
        }
    }

    private void ScanExpression(Expression expression, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                ScanExpression(binary.Left, bindings);
                ScanExpression(binary.Right, bindings);
                break;
            case UnaryExpression unary:
                ScanExpression(unary.Operand, bindings);
                break;
            case PostfixExpression postfix:
                ScanExpression(postfix.Operand, bindings);
                break;
            case AssignmentExpression assignment:
                ScanExpression(assignment.Target, bindings);
                ScanExpression(assignment.Value, bindings);
                break;
            case MemberAccessExpression memberAccess:
                ScanExpression(memberAccess.Target, bindings);
                break;
            case CallExpression call:
                ScanExpression(call.Callee, bindings);
                foreach (var argument in call.Arguments)
                {
                    ScanExpression(argument, bindings);
                }

                break;
            case IndexExpression index:
                ScanExpression(index.Target, bindings);
                ScanExpression(index.Index, bindings);
                break;
            case NewExpression newExpression:
                ScanTypeReference(newExpression.Type, bindings);
                foreach (var argument in newExpression.Arguments)
                {
                    ScanExpression(argument, bindings);
                }

                if (newExpression.ArrayLength is not null)
                {
                    ScanExpression(newExpression.ArrayLength, bindings);
                }

                foreach (var initializer in newExpression.Initializers)
                {
                    ScanExpression(initializer.Value, bindings);
                }

                break;
            case CastExpression cast:
                ScanExpression(cast.Operand, bindings);
                ScanTypeReference(cast.TargetType, bindings);
                break;
            case IsExpression isExpression:
                ScanExpression(isExpression.Operand, bindings);
                ScanTypeReference(isExpression.TargetType, bindings);
                break;
            case ConditionalExpression conditional:
                ScanExpression(conditional.Condition, bindings);
                ScanExpression(conditional.WhenTrue, bindings);
                ScanExpression(conditional.WhenFalse, bindings);
                break;
        }
    }

    // ---------------------------------------------------------------- 成员声明 ----------------------------------------------------------------

    private void DeclareMembers()
    {
        for (var index = 0; index < _ordered.Count; index++)
        {
            var info = _ordered[index];
            if (info.Declaration is { } declaration)
            {
                DeclareTypeMembers(info, declaration);
            }
        }

        // 类：合并继承来的实例字段；计算可达接口。
        foreach (var info in _ordered.Where(t => !t.IsInterface))
        {
            var inheritedFields = info.BaseType?.InstanceFields ?? Array.Empty<FieldSymbol>();
            info.InstanceFields = inheritedFields.Concat(info.DeclaredInstanceFields).ToList();

            info.AllInterfaces = CollectInterfaces(info.Interfaces, info.BaseType?.AllInterfaces);
        }
    }

    private void DeclareTypeMembers(ClassInfo info, TypeDeclaration declaration)
    {
        var instanceFields = new List<FieldSymbol>();
        var staticFields = new List<FieldSymbol>();
        var properties = new List<PropertySymbol>();
        var methods = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);
        var interfaceMethods = new List<InterfaceMethodSymbol>();

        // 自动属性的后备字段先于普通字段处理：保证字段顺序与声明顺序一致。
        var autoPropertyFields = new Dictionary<string, FieldSymbol>(StringComparer.Ordinal);
        foreach (var property in declaration.Members.OfType<PropertyDeclaration>())
        {
            if (!property.IsAuto || info.IsInterface)
            {
                continue;
            }

            var propertyType = ResolveType(property.Type, info);
            if (propertyType is null)
            {
                continue;
            }

            var backing = new FieldSymbol(
                info,
                "<" + property.Name + ">k__BackingField",
                propertyType,
                isStatic: false,
                isConst: false,
                isAutoPropertyBacking: true,
                property.Visibility);
            autoPropertyFields[property.Name] = backing;
            instanceFields.Add(backing);
        }

        foreach (var member in declaration.Members)
        {
            switch (member)
            {
                case FieldDeclaration field:
                    DeclareField(info, field, instanceFields, staticFields);
                    break;

                case PropertyDeclaration propertyDecl:
                    DeclareProperty(info, propertyDecl, properties, instanceFields, staticFields, autoPropertyFields, interfaceMethods);
                    break;

                case MethodDeclaration methodDecl:
                    DeclareMethod(info, methodDecl, methods, instanceFields, staticFields, interfaceMethods);
                    break;
            }
        }

        var finalInstanceFields = instanceFields.ToList();

        info.Methods = methods;
        info.Properties = properties;
        info.StaticFields = staticFields;
        info.DeclaredInstanceFields = finalInstanceFields;
        info.InterfaceMethods = interfaceMethods;
    }

    private void DeclareField(ClassInfo info, FieldDeclaration field, List<FieldSymbol> instanceFields, List<FieldSymbol> staticFields)
    {
        var type = ResolveType(field.Type, info);
        if (type is null)
        {
            return;
        }

        if (type.IsVoid)
        {
            Error(DiagnosticCodes.TypeMismatch, "字段不能声明为 void 类型。", field.Span);
            return;
        }

        if (IsMemberNameTaken(info, field.Name, instanceFields, staticFields, interfaceMethods: null))
        {
            Error(DiagnosticCodes.DuplicateDeclaration, "'" + info.Name + "' 中重复定义了成员 '" + field.Name + "'。", field.Span);
            return;
        }

        var symbol = new FieldSymbol(info, field.Name, type, field.IsStatic, field.IsConst, isAutoPropertyBacking: false, field.Visibility)
        {
            Declaration = field,
        };
        (field.IsStatic ? staticFields : instanceFields).Add(symbol);
    }

    private void DeclareProperty(
        ClassInfo info,
        PropertyDeclaration declaration,
        List<PropertySymbol> properties,
        List<FieldSymbol> instanceFields,
        List<FieldSymbol> staticFields,
        Dictionary<string, FieldSymbol> autoPropertyFields,
        List<InterfaceMethodSymbol> interfaceMethodSink)
    {
        var type = ResolveType(declaration.Type, info);
        if (type is null)
        {
            return;
        }

        if (type.IsVoid)
        {
            Error(DiagnosticCodes.TypeMismatch, "属性不能声明为 void 类型。", declaration.Span);
            return;
        }

        if (IsMemberNameTaken(info, declaration.Name, instanceFields, staticFields, interfaceMethods: null))
        {
            Error(DiagnosticCodes.DuplicateDeclaration, "'" + info.Name + "' 中重复定义了成员 '" + declaration.Name + "'。", declaration.Span);
            return;
        }

        if (declaration.Initializer is not null && !declaration.IsAuto)
        {
            Error(DiagnosticCodes.InvalidInitializer, "只有自动属性（get; set;）可以带初始值。", declaration.Span);
        }

        if (info.IsInterface)
        {
            // 接口属性：只允许 get / set 声明（无实现），按接口方法处理。
            if (declaration.Getter is not null)
            {
                interfaceMethodSink.Add(new InterfaceMethodSymbol(info, "get_" + declaration.Name, type, Array.Empty<ParameterSymbol>()));
            }

            if (declaration.Setter is not null)
            {
                interfaceMethodSink.Add(new InterfaceMethodSymbol(info, "set_" + declaration.Name, TypeSymbol.Void, new[] { new ParameterSymbol("value", type, declaration.Span) }));
            }
        }

        var symbol = new PropertySymbol(info, declaration.Name, type, declaration.IsStatic, declaration.Visibility, declaration.Span)
        {
            Declaration = declaration,
            IsVirtual = declaration.IsVirtual,
            IsOverride = declaration.IsOverride,
            BackingField = autoPropertyFields.TryGetValue(declaration.Name, out var backing) ? backing : null,
        };
        properties.Add(symbol);
    }

    private void DeclareMethod(ClassInfo info, MethodDeclaration declaration, Dictionary<string, MethodSymbol> methods, List<FieldSymbol> instanceFields, List<FieldSymbol> staticFields, List<InterfaceMethodSymbol> interfaceMethodSink)
    {
        // 构造函数：名字与类型名相同（泛型实例化类型的模板名为 GenericTemplateName）。
        if (!info.IsInterface && (declaration.Name == info.Name || declaration.Name == info.GenericTemplateName))
        {
            if (methods.ContainsKey(MethodSymbol.ConstructorName))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "类型 '" + info.Name + "' 只能定义一个构造函数。", declaration.Span);
                return;
            }

            var ctorParameters = ResolveParameters(declaration, info);
            var ctor = new MethodSymbol(info, MethodSymbol.ConstructorName, TypeSymbol.Void, isStatic: false)
            {
                Parameters = ctorParameters,
                Body = declaration.Body,
                IsUserCode = true,
                Span = declaration.Span,
            };
            methods[MethodSymbol.ConstructorName] = ctor;
            info.Constructor = ctor;
            return;
        }

        var returnType = ResolveType(declaration.ReturnType, info);
        if (returnType is null)
        {
            return;
        }

        if (methods.ContainsKey(declaration.Name) ||
            IsMemberNameTaken(info, declaration.Name, instanceFields, staticFields, interfaceMethods: null))
        {
            Error(DiagnosticCodes.DuplicateDeclaration, "'" + info.Name + "' 中重复定义了成员 '" + declaration.Name + "'。", declaration.Span);
            return;
        }

        var parameters = ResolveParameters(declaration, info);

        if (info.IsInterface)
        {
            if (declaration.IsStatic)
            {
                Error(DiagnosticCodes.DuplicateModifier, "接口方法不能是静态的。", declaration.Span);
            }

            if (declaration.Body is not null)
            {
                Error(DiagnosticCodes.UnexpectedToken, "接口方法不能有方法体。", declaration.Span);
            }

            interfaceMethodSink.Add(new InterfaceMethodSymbol(info, declaration.Name, returnType, parameters));
            return;
        }

        if (declaration.Body is null)
        {
            Error(DiagnosticCodes.ExpectedToken, "类中的方法必须有方法体。", declaration.Span);
            return;
        }

        var symbol = new MethodSymbol(info, declaration.Name, returnType, declaration.IsStatic)
        {
            Parameters = parameters,
            Body = declaration.Body,
            IsUserCode = true,
            IsVirtual = declaration.IsVirtual,
            IsOverride = declaration.IsOverride,
            Span = declaration.Span,
        };
        methods[declaration.Name] = symbol;
        _compilation.AddMethod(info.Name + "." + declaration.Name + "/" + parameters.Count, symbol);
    }

    private IReadOnlyList<ParameterSymbol> ResolveParameters(MethodDeclaration declaration, ClassInfo? owner = null)
    {
        var parameters = new List<ParameterSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < declaration.Parameters.Count; index++)
        {
            var parameter = declaration.Parameters[index];
            var type = ResolveType(parameter.Type, owner);
            if (type is null)
            {
                continue;
            }

            if (type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, "参数不能声明为 void 类型。", parameter.Span);
                continue;
            }

            if (!seen.Add(parameter.Name))
            {
                Error(DiagnosticCodes.DuplicateParameter, "方法 '" + declaration.Name + "' 中重复了参数名 '" + parameter.Name + "'。", parameter.Span);
                continue;
            }

            var isParams = parameter.IsParams;
            if (isParams)
            {
                if (!type.IsArray)
                {
                    Error(DiagnosticCodes.TypeMismatch, "params 参数 '" + parameter.Name + "' 必须是数组类型。", parameter.Span);
                    isParams = false;
                }
                else if (index != declaration.Parameters.Count - 1)
                {
                    Error(DiagnosticCodes.DuplicateModifier, "params 参数 '" + parameter.Name + "' 必须是最后一个参数。", parameter.Span);
                    isParams = false;
                }
            }

            parameters.Add(new ParameterSymbol(parameter.Name, type, parameter.Span, isParams));
        }

        return parameters;
    }

    private static bool IsMemberNameTaken(ClassInfo info, string name, List<FieldSymbol> instanceFields, List<FieldSymbol> staticFields, List<InterfaceMethodSymbol>? interfaceMethods)
    {
        _ = info;
        if (instanceFields.Any(f => f.Name == name && !f.IsAutoPropertyBacking) || staticFields.Any(s => s.Name == name))
        {
            return true;
        }

        return interfaceMethods?.Any(m => m.Name == name) == true;
    }

    private TypeSymbol? ResolveType(TypeReference reference, ClassInfo? owner = null)
    {
        if (reference.BuiltIn is { } builtIn)
        {
            var type = builtIn switch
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

        var bindings = owner?.TypeBindings;
        if (bindings is not null && reference.TypeArguments.Count == 0 && bindings.TryGetValue(reference.Name, out var boundType))
        {
            // 泛型实例中的类型参数：直接替换为实际类型实参。
            return reference.IsArray ? TypeSymbol.MakeArray(boundType) : boundType;
        }

        if (reference.TypeArguments.Count > 0)
        {
            var instance = EnsureGenericInstance(reference.Name, reference.TypeArguments, bindings ?? EmptyBindings, reference.Span);
            if (instance is null)
            {
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(instance.Type) : instance.Type;
        }

        if (_genericTemplates.ContainsKey(reference.Name))
        {
            Error(DiagnosticCodes.UndefinedType, "泛型类型 '" + reference.Name + "' 需要类型实参。", reference.Span);
            return null;
        }

        if (!_userTypes.TryGetValue(reference.Name, out var info))
        {
            Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + reference.Name + "'。", reference.Span);
            return null;
        }

        return reference.IsArray ? TypeSymbol.MakeArray(info.Type) : info.Type;
    }

    // ---------------------------------------------------------------- 槽位分配与虚方法表 ----------------------------------------------------------------

    private void AllocateLayout()
    {
        var staticBase = 0;
        foreach (var info in _ordered)
        {
            if (info.IsInterface)
            {
                continue;
            }

            // 继承布局：派生类的字段槽位从基类实例槽位之后开始，
            // 这样基类字段在派生类实例中保持同一偏移（访问器与构造链才能正确读写）。
            var inheritedSlots = info.BaseType?.InstanceSlotCount ?? 0;
            var slot = inheritedSlots;
            foreach (var field in info.DeclaredInstanceFields)
            {
                field.Slot = slot;
                slot += field.Type.SlotCount;
            }

            info.InstanceSlotCount = slot;

            var staticSlot = 0;
            foreach (var field in info.StaticFields)
            {
                field.StaticSlot = staticSlot;
                staticSlot += field.Type.SlotCount;
            }

            info.StaticSlotBase = staticBase;
            info.StaticSlotCount = staticSlot;
            staticBase += staticSlot;
        }

        AllocateVirtualSlots();
    }

    /// <summary>
    /// 为接口方法分配槽位：每个接口方法在其声明的接口内拥有稳定槽位；
    /// 实现接口的类会把这些槽位与自身虚方法表对齐，从而支持通过接口类型进行虚分派。
    /// </summary>
    private void AllocateInterfaceSlots()
    {
        var offset = 0;
        foreach (var iface in _ordered.Where(t => t.IsInterface))
        {
            var slot = 0;
            foreach (var method in iface.InterfaceMethods)
            {
                method.VirtualSlot = slot++;
            }

            iface.InterfaceSlotCount = slot;
            iface.InterfaceSlotOffset = offset;
            offset += slot;
        }
    }

    private void AllocateVirtualSlots()
    {
        AllocateInterfaceSlots();

        // 所有接口方法的槽位总数：所有类（无论是否实现接口）的虚方法表都预留这段前缀，
        // 这样接口全局槽位在所有实现类中编号一致，调用点可直接 CallSlot。
        var interfacePrefix = _ordered.Where(t => t.IsInterface).Sum(t => t.InterfaceSlotCount);

        foreach (var info in _ordered.Where(t => !t.IsInterface))
        {
            var baseSlots = info.BaseType?.HeaderSlotCount ?? 0;

            // 先检查 override 是否合法，并确定槽位。
            foreach (var method in info.Methods.Values)
            {
                if (!method.IsOverride)
                {
                    continue;
                }

                MethodSymbol? baseMethod = null;
                for (var baseType = info.BaseType; baseType != null; baseType = baseType.BaseType)
                {
                    baseMethod = baseType.FindDeclaredMethod(method.Name);
                    if (baseMethod != null)
                    {
                        break;
                    }
                }

                if (baseMethod is null)
                {
                    Error(DiagnosticCodes.DuplicateModifier, "方法 '" + method.Name + "' 标记为 override，但基类中没有可重写的虚方法。", method.Span);
                    continue;
                }

                if (!baseMethod.IsVirtual && !baseMethod.IsOverride)
                {
                    Error(DiagnosticCodes.DuplicateModifier, "方法 '" + method.Name + "' 标记为 override，但基类方法不是 virtual。", method.Span);
                    continue;
                }

                if (method.IsStatic || !MatchesSignature(method, baseMethod.ReturnType, baseMethod.Parameters))
                {
                    Error(DiagnosticCodes.TypeMismatch, "重写方法 '" + method.Name + "' 的签名必须与基类方法一致。", method.Span);
                    continue;
                }

                method.VirtualSlot = baseMethod.VirtualSlot;
                method.IsVirtual = true;
            }

            var nextSlot = Math.Max(
                Math.Max(baseSlots, interfacePrefix),
                info.Methods.Values.Where(m => m.VirtualSlot >= 0).Select(m => m.VirtualSlot + 1).DefaultIfEmpty(0).Max());

            // 类的虚方法排在接口槽位与基类槽位之后。
            foreach (var method in info.Methods.Values)
            {
                if (!method.IsVirtual || method.VirtualSlot >= 0 || method.IsOverride)
                {
                    continue;
                }

                method.VirtualSlot = nextSlot++;
            }

            info.HeaderSlotCount = nextSlot;

            // 属性的虚槽位由其访问器的虚槽位决定。
            foreach (var property in info.Properties)
            {
                if (property.Getter is { VirtualSlot: >= 0 } getter)
                {
                    property.IsVirtual = true;
                }

                _ = property.Setter;
            }
        }
    }

    private void ValidateContracts()
    {
        foreach (var info in _ordered.Where(t => !t.IsInterface && t.IsUserDefined))
        {
            var inherited = info.BaseType?.InterfaceImplementations;
            if (info.Interfaces.Count == 0)
            {
                info.InterfaceImplementations = inherited;
                continue;
            }

            var implementations = inherited is null
                ? new Dictionary<int, MethodSymbol>()
                : new Dictionary<int, MethodSymbol>(inherited);
            foreach (var iface in inherited is null ? info.AllInterfaces : CollectInterfaces(info.Interfaces))
            {
                foreach (var contract in iface.InterfaceMethods)
                {
                    var implementation = info.FindMethodInHierarchy(contract.Name);
                    if (implementation is null)
                    {
                        Error(
                            DiagnosticCodes.MissingInterfaceImplementation,
                            "类 '" + info.Name + "' 必须实现接口 '" + iface.Name + "' 的方法 '" + contract.Name + "'。",
                            info.Span);
                        continue;
                    }

                    if (implementation.IsStatic)
                    {
                        Error(
                            DiagnosticCodes.MissingInterfaceImplementation,
                            "类 '" + info.Name + "' 以静态方法实现接口方法 '" + contract.Name + "'，但接口方法必须是实例方法。",
                            implementation.Span);
                        continue;
                    }

                    if (!MatchesSignature(implementation, contract.ReturnType, contract.Parameters))
                    {
                        Error(
                            DiagnosticCodes.MissingInterfaceImplementation,
                            "接口方法 '" + contract.Name + "' 的参数或返回类型不匹配。",
                            implementation.Span);
                        continue;
                    }

                    implementations[iface.InterfaceSlotOffset + contract.VirtualSlot] = implementation;
                }
            }

            info.InterfaceImplementations = implementations;
        }
    }

    private static bool MatchesSignature(MethodSymbol method, TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters)
    {
        if (!ReferenceEquals(method.ReturnType, returnType) || method.Parameters.Count != parameters.Count)
        {
            return false;
        }

        for (var i = 0; i < parameters.Count; i++)
        {
            if (!ReferenceEquals(method.Parameters[i].Type, parameters[i].Type))
            {
                return false;
            }
        }

        return true;
    }

    private void RegisterMethods()
    {
        foreach (var info in _ordered)
        {
            foreach (var method in info.Methods.Values)
            {
                _compilation.AddMethod(method.QualifiedName, method);
            }
        }
    }
}
