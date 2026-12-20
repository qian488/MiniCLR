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
    private int _genericExpansionDepth;
    private static readonly TypeDeclaration TaskTemplate = new()
    {
        Name = "Task",
        IsTask = true,
        TypeParameters = new[] { "T" },
    };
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
    internal Compilation Build(IReadOnlyList<TypeDeclaration> declarations, IReadOnlyList<Statement>? topLevelStatements = null,
        IReadOnlyList<string>? imports = null, IReadOnlyList<GenericTypeRequest>? requestedInstances = null)
    {
        _compilation.Imports = imports ?? Array.Empty<string>();
        CreateBuiltInTypes();
        RegisterGenericTemplates(declarations.Concat(QueryLibrary.Types).Append(TaskTemplate).ToArray());
        CreateUserTypeShells(declarations);
        InstantiateGenericReferences(declarations, topLevelStatements);
        var readTask = EnsureGenericInstance(TaskTemplate.Name, TaskTemplate, [_compilation.StringType.Type], SourceSpan.None)!;
        BuiltInLibrary.DeclareAsyncMethods(_userTypes[TaskTemplate.Name], readTask, _userTypes["CancellationToken"]);
        if (requestedInstances is not null)
        {
            foreach (var request in requestedInstances)
            {
                var template = _genericTemplates[request.TemplateName];
                if (request.ArgumentNames.Count != template.TypeParameters.Count)
                {
                    Error(DiagnosticCodes.TypeMismatch, "泛型类型 '" + request.TemplateName + "' 的类型实参数量不匹配。", request.Span);
                    continue;
                }

                var arguments = request.ArgumentNames.Select(FindClosedType).ToArray();
                if (arguments.Any(argument => argument is null))
                {
                    Error(DiagnosticCodes.UndefinedType, "无法解析泛型方法使用的已闭合类型。", request.Span);
                    continue;
                }

                EnsureGenericInstance(request.TemplateName, template, arguments.Cast<TypeSymbol>().ToArray(), request.Span);
            }
        }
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
            if (info.IsUserDefined && !info.IsEnum && !info.IsDelegate && !info.IsTask)
            {
                ConstructorSynthesizer.SynthesizeType(info);
            }
        }

        AllocateLayout();
        ValidateContracts();
        ValidateGenericTypeConstraints();
        RegisterMethods();

        return _compilation;
    }

    internal string? FindGenericTemplate(string name, string? namespaceName)
    {
        var qualified = Compilation.QualifyTypeName(name, namespaceName, _genericTemplates.ContainsKey, _compilation.Imports);
        return _genericTemplates.ContainsKey(qualified) ? qualified : null;
    }

    private TypeSymbol? FindClosedType(string name)
    {
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            return FindClosedType(name[..^2]) is { } element ? TypeSymbol.MakeArray(element) : null;
        }

        return name switch
        {
            "int" => TypeSymbol.Int,
            "float" => TypeSymbol.Float,
            "bool" => TypeSymbol.Bool,
            "char" => TypeSymbol.Char,
            _ => _userTypes.TryGetValue(name, out var info) ? info.Type : null,
        };
    }

    internal sealed record GenericTypeRequest(string TemplateName, IReadOnlyList<string> ArgumentNames, SourceSpan Span);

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
        var taskType = NewType("Task", ClassKind.Task, isBuiltIn: true);
        var cancellationTokenType = NewType("CancellationToken", ClassKind.CancellationToken, isBuiltIn: true);

        objectType.BaseType = null;
        stringType.BaseType = objectType;
        exceptionType.BaseType = objectType;
        taskType.BaseType = objectType;
        cancellationTokenType.BaseType = objectType;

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

            var info = new ClassInfo(declaration.Name, GetClassKind(declaration))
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

            if (info.IsTask)
            {
                info.BaseType = _userTypes[TaskTemplate.Name];
                continue;
            }

            if (info.IsEnum) continue;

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

            if (info.IsInterface || info.IsStruct)
            {
                if (info.IsStruct && declaration.BaseClass is not null)
                    Error(DiagnosticCodes.InvalidConversion, "结构体不能继承基类。", declaration.BaseClass.Span);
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
                else if (baseType.IsBuiltIn || baseType.IsEnum || baseType.IsDelegate || baseType.IsStruct)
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
            name = Compilation.QualifyTypeName(name, owner?.Declaration?.Namespace,
                candidate => _userTypes.ContainsKey(candidate) || _genericTemplates.ContainsKey(candidate), _compilation.Imports);
            if (reference.TypeArguments.Count > 0)
            {
                return EnsureGenericInstance(name, reference.TypeArguments, bindings ?? EmptyBindings, owner?.Declaration?.Namespace, reference.Span);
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

            var seenParameters = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in declaration.TypeParameters)
            {
                if (!seenParameters.Add(parameter))
                {
                    Error(DiagnosticCodes.DuplicateParameter, "泛型类型 '" + declaration.Name + "' 中重复的类型参数 '" + parameter + "'。", declaration.Span);
                }
            }

            foreach (var constraint in declaration.TypeConstraints)
            {
                if (!seenParameters.Contains(constraint.ParameterName))
                {
                    Error(DiagnosticCodes.UndefinedType, "未知类型参数 '" + constraint.ParameterName + "'。", constraint.Span);
                }
            }

            _genericTemplates[declaration.Name] = declaration;
        }

        foreach (var template in _genericTemplates.Values)
        {
            ValidateTypeVariance(template);
        }
    }

    private void ValidateTypeVariance(TypeDeclaration declaration)
    {
        if (declaration.TypeParameterVariances.Count == 0)
        {
            return;
        }

        var variances = new Dictionary<string, TypeParameterVariance>(StringComparer.Ordinal);
        foreach (var (name, variance) in declaration.TypeParameters.Zip(declaration.TypeParameterVariances))
        {
            variances.TryAdd(name, variance);
        }

        if (declaration.DelegateSignature is { } signature)
        {
            ValidateMethod(signature);
        }

        foreach (var parent in declaration.Interfaces)
        {
            Validate(parent, TypeParameterVariance.Covariant);
        }

        foreach (var member in declaration.Members)
        {
            if (member is MethodDeclaration method) ValidateMethod(method);
            else if (member is PropertyDeclaration property)
            {
                if (property.Getter is not null) Validate(property.Type, TypeParameterVariance.Covariant);
                if (property.Setter is not null) Validate(property.Type, TypeParameterVariance.Contravariant);
            }
        }

        void ValidateMethod(MethodDeclaration method)
        {
            Validate(method.ReturnType, method.ReturnsByReference ? TypeParameterVariance.Invariant : TypeParameterVariance.Covariant,
                method.TypeParameters);
            foreach (var parameter in method.Parameters)
            {
                var position = parameter.PassingMode == ParameterPassingMode.Value
                    ? TypeParameterVariance.Contravariant
                    : TypeParameterVariance.Invariant;
                Validate(parameter.Type, position, method.TypeParameters);
            }

            foreach (var constraint in method.TypeConstraints)
            {
                if (constraint.RequiredType is { } required)
                    Validate(required, TypeParameterVariance.Contravariant, method.TypeParameters);
            }
        }

        void Validate(TypeReference reference, TypeParameterVariance position, IReadOnlyList<string>? methodTypeParameters = null)
        {
            if (reference.Name is not { } name) return;
            if (reference.IsArray) position = TypeParameterVariance.Invariant;
            if (reference.TypeArguments.Count == 0 && methodTypeParameters?.Contains(name) != true && variances.TryGetValue(name, out var variance))
            {
                if (variance != TypeParameterVariance.Invariant && variance != position)
                {
                    Error(DiagnosticCodes.InvalidConversion, "类型参数 '" + name + "' 的变异方向与当前位置不兼容。", reference.Span);
                }
                return;
            }

            if (reference.TypeArguments.Count == 0) return;
            var templateName = Compilation.QualifyTypeName(name, declaration.Namespace, _genericTemplates.ContainsKey, _compilation.Imports);
            var nestedVariances = _genericTemplates.GetValueOrDefault(templateName)?.TypeParameterVariances;
            for (var i = 0; i < reference.TypeArguments.Count; i++)
            {
                var nestedVariance = nestedVariances is not null && i < nestedVariances.Count
                    ? nestedVariances[i]
                    : TypeParameterVariance.Invariant;
                Validate(reference.TypeArguments[i], (TypeParameterVariance)((int)position * (int)nestedVariance), methodTypeParameters);
            }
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
            ScanStatements(topLevelStatements, EmptyBindings, namespaceName: null);
        }
    }

    /// <summary>取得（或创建）泛型类型的单态实例，例如 Box + [int] → Box&lt;int&gt;。</summary>
    private ClassInfo? EnsureGenericInstance(string templateName, IReadOnlyList<TypeReference> argumentReferences,
        IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName, SourceSpan span)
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
            var argument = ResolveGenericArgument(argumentReference, bindings, namespaceName);
            if (argument is null)
            {
                return null;
            }

            arguments.Add(argument);
        }

        return EnsureGenericInstance(templateName, template, arguments, span);
    }

    private ClassInfo? EnsureGenericInstance(string templateName, TypeDeclaration template, IReadOnlyList<TypeSymbol> arguments, SourceSpan span)
    {
        var name = templateName + "<" + string.Join(", ", arguments.Select(a => a.Name)) + ">";
        if (_genericInstances.TryGetValue(name, out var existing))
        {
            return existing;
        }

        if (_genericExpansionDepth >= 128)
        {
            Error(DiagnosticCodes.InvalidConversion, "泛型类型 '" + templateName + "' 的实例化深度超过上限。", span);
            return null;
        }

        var typeBindings = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        for (var i = 0; i < template.TypeParameters.Count; i++)
        {
            typeBindings[template.TypeParameters[i]] = arguments[i];
        }

        var info = new ClassInfo(name, GetClassKind(template))
        {
            Span = template.Span,
            Declaration = template,
            GenericTemplateName = template.Name,
            TypeBindings = typeBindings,
            BaseType = template.IsInterface || template.IsStruct ? null : _compilation.ObjectType,
        };
        _genericInstances[name] = info;
        _userTypes[name] = info;
        _ordered.Add(info);

        // 在该实例化的类型参数绑定下扫描模板：触发嵌套泛型实例化与自引用实例化。
        _genericExpansionDepth++;
        try
        {
            ScanDeclaration(template, typeBindings);
        }
        finally
        {
            _genericExpansionDepth--;
        }
        return info;
    }

    private static ClassKind GetClassKind(TypeDeclaration declaration) => declaration switch
    {
        { IsTask: true } => ClassKind.Task,
        { IsStruct: true } => ClassKind.Struct,
        { IsDelegate: true } => ClassKind.Delegate,
        { IsEnum: true } => ClassKind.Enum,
        { IsInterface: true } => ClassKind.Interface,
        _ => ClassKind.Class,
    };

    /// <summary>解析泛型实参（可使用外层类型参数绑定，也允许嵌套泛型实例化）。</summary>
    private TypeSymbol? ResolveGenericArgument(TypeReference reference, IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName)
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

        var name = Compilation.QualifyTypeName(reference.Name, namespaceName,
            candidate => _userTypes.ContainsKey(candidate) || _genericTemplates.ContainsKey(candidate), _compilation.Imports);
        if (reference.TypeArguments.Count > 0)
        {
            var instance = EnsureGenericInstance(name, reference.TypeArguments, bindings, namespaceName, reference.Span);
            if (instance is null)
            {
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(instance.Type) : instance.Type;
        }

        if (_userTypes.TryGetValue(name, out var info))
        {
            return reference.IsArray ? TypeSymbol.MakeArray(info.Type) : info.Type;
        }

        if (_genericTemplates.ContainsKey(name))
        {
            Error(DiagnosticCodes.UndefinedType, "泛型类型 '" + reference.Name + "' 需要类型实参。", reference.Span);
            return null;
        }

        Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + reference.Name + "'。", reference.Span);
        return null;
    }

    private void ScanDeclaration(TypeDeclaration declaration, IReadOnlyDictionary<string, TypeSymbol> bindings)
    {
        var namespaceName = declaration.Namespace;
        if (declaration.BaseClass is not null)
        {
            ScanTypeReference(declaration.BaseClass, bindings, namespaceName);
        }

        foreach (var iface in declaration.Interfaces)
        {
            ScanTypeReference(iface, bindings, namespaceName);
        }

        foreach (var constraint in declaration.TypeConstraints)
        {
            if (constraint.RequiredType is { } required)
            {
                ScanTypeReference(required, bindings, namespaceName);
            }
        }

        if (declaration.DelegateSignature is { } signature)
        {
            ScanTypeReference(signature.ReturnType, bindings, namespaceName);
            foreach (var parameter in signature.Parameters)
            {
                ScanTypeReference(parameter.Type, bindings, namespaceName);
            }
        }

        foreach (var member in declaration.Members)
        {
            switch (member)
            {
                case FieldDeclaration field:
                    ScanTypeReference(field.Type, bindings, namespaceName);
                    if (field.Initializer is not null)
                    {
                        ScanExpression(field.Initializer, bindings, namespaceName);
                    }

                    break;

                case PropertyDeclaration property:
                    ScanTypeReference(property.Type, bindings, namespaceName);
                    if (property.Initializer is not null)
                    {
                        ScanExpression(property.Initializer, bindings, namespaceName);
                    }

                    if (property.Getter is not null)
                    {
                        ScanStatement(property.Getter, bindings, namespaceName);
                    }

                    if (property.Setter is not null)
                    {
                        ScanStatement(property.Setter, bindings, namespaceName);
                    }

                    break;

                case MethodDeclaration method:
                    if (!ContainsMethodTypeParameter(method.ReturnType, method.TypeParameters))
                    {
                        ScanTypeReference(method.ReturnType, bindings, namespaceName);
                    }
                    foreach (var parameter in method.Parameters)
                    {
                        if (!ContainsMethodTypeParameter(parameter.Type, method.TypeParameters))
                        {
                            ScanTypeReference(parameter.Type, bindings, namespaceName);
                        }
                    }

                    if (method.Body is not null && method.TypeParameters.Count == 0)
                    {
                        ScanStatement(method.Body, bindings, namespaceName);
                    }

                    break;
            }
        }
    }

    private static bool ContainsMethodTypeParameter(TypeReference type, IEnumerable<string> parameters) =>
        type.TypeArguments.Count == 0
            ? type.Name is not null && parameters.Contains(type.Name, StringComparer.Ordinal)
            : type.TypeArguments.Any(argument => ContainsMethodTypeParameter(argument, parameters));

    private void ScanTypeReference(TypeReference reference, IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName)
    {
        if (reference.BuiltIn is null && reference.Name is { } name && reference.TypeArguments.Count > 0)
        {
            var templateName = Compilation.QualifyTypeName(name, namespaceName, _genericTemplates.ContainsKey, _compilation.Imports);
            if (_genericTemplates.ContainsKey(templateName))
            {
                EnsureGenericInstance(templateName, reference.TypeArguments, bindings, namespaceName, reference.Span);
                return;
            }
        }

        foreach (var argument in reference.TypeArguments)
        {
            ScanTypeReference(argument, bindings, namespaceName);
        }
    }

    private void ScanStatements(IReadOnlyList<Statement> statements, IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName)
    {
        foreach (var statement in statements)
        {
            ScanStatement(statement, bindings, namespaceName);
        }
    }

    private void ScanStatement(Statement statement, IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName)
    {
        switch (statement)
        {
            case BlockStatement block:
                ScanStatements(block.Statements, bindings, namespaceName);
                break;
            case VariableDeclarationStatement declaration:
                ScanTypeReference(declaration.Type, bindings, namespaceName);
                if (declaration.Initializer is not null)
                {
                    ScanExpression(declaration.Initializer, bindings, namespaceName);
                }

                break;
            case ExpressionStatement expressionStatement:
                ScanExpression(expressionStatement.Expression, bindings, namespaceName);
                break;
            case IfStatement ifStatement:
                ScanExpression(ifStatement.Condition, bindings, namespaceName);
                ScanStatement(ifStatement.Then, bindings, namespaceName);
                if (ifStatement.Else is not null)
                {
                    ScanStatement(ifStatement.Else, bindings, namespaceName);
                }

                break;
            case WhileStatement whileStatement:
                ScanExpression(whileStatement.Condition, bindings, namespaceName);
                ScanStatement(whileStatement.Body, bindings, namespaceName);
                break;
            case ForStatement forStatement:
                if (forStatement.Initializer is not null)
                {
                    ScanStatement(forStatement.Initializer, bindings, namespaceName);
                }

                if (forStatement.Condition is not null)
                {
                    ScanExpression(forStatement.Condition, bindings, namespaceName);
                }

                if (forStatement.Increment is not null)
                {
                    ScanExpression(forStatement.Increment, bindings, namespaceName);
                }

                ScanStatement(forStatement.Body, bindings, namespaceName);
                break;
            case ForeachStatement foreachStatement:
                ScanTypeReference(foreachStatement.ElementType, bindings, namespaceName);
                ScanExpression(foreachStatement.Iterable, bindings, namespaceName);
                ScanStatement(foreachStatement.Body, bindings, namespaceName);
                break;
            case SwitchStatement switchStatement:
                ScanExpression(switchStatement.Value, bindings, namespaceName);
                foreach (var section in switchStatement.Sections)
                {
                    foreach (var label in section.Labels)
                    {
                        ScanExpression(label, bindings, namespaceName);
                    }

                    ScanStatements(section.Statements, bindings, namespaceName);
                }

                break;
            case ReturnStatement returnStatement:
                if (returnStatement.Value is not null)
                {
                    ScanExpression(returnStatement.Value, bindings, namespaceName);
                }

                break;
            case ThrowStatement throwStatement:
                ScanExpression(throwStatement.Value, bindings, namespaceName);
                break;
            case TryStatement tryStatement:
                ScanStatement(tryStatement.TryBlock, bindings, namespaceName);
                if (tryStatement.CatchBlock is not null)
                {
                    ScanStatement(tryStatement.CatchBlock, bindings, namespaceName);
                }

                if (tryStatement.FinallyBlock is not null)
                {
                    ScanStatement(tryStatement.FinallyBlock, bindings, namespaceName);
                }

                break;
        }
    }

    private void ScanExpression(Expression expression, IReadOnlyDictionary<string, TypeSymbol> bindings, string? namespaceName)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                ScanExpression(binary.Left, bindings, namespaceName);
                ScanExpression(binary.Right, bindings, namespaceName);
                break;
            case UnaryExpression unary:
                ScanExpression(unary.Operand, bindings, namespaceName);
                break;
            case AwaitExpression awaited:
                ScanExpression(awaited.Operand, bindings, namespaceName);
                break;
            case PostfixExpression postfix:
                ScanExpression(postfix.Operand, bindings, namespaceName);
                break;
            case AssignmentExpression assignment:
                ScanExpression(assignment.Target, bindings, namespaceName);
                ScanExpression(assignment.Value, bindings, namespaceName);
                break;
            case MemberAccessExpression memberAccess:
                ScanExpression(memberAccess.Target, bindings, namespaceName);
                break;
            case CallExpression call:
                ScanExpression(call.Callee, bindings, namespaceName);
                foreach (var typeArgument in call.TypeArguments)
                {
                    ScanTypeReference(typeArgument, bindings, namespaceName);
                }
                foreach (var argument in call.Arguments)
                {
                    ScanExpression(argument, bindings, namespaceName);
                }

                break;
            case IndexExpression index:
                ScanExpression(index.Target, bindings, namespaceName);
                ScanExpression(index.Index, bindings, namespaceName);
                break;
            case NewExpression newExpression:
                ScanTypeReference(newExpression.Type, bindings, namespaceName);
                foreach (var argument in newExpression.Arguments)
                {
                    ScanExpression(argument, bindings, namespaceName);
                }

                if (newExpression.ArrayLength is not null)
                {
                    ScanExpression(newExpression.ArrayLength, bindings, namespaceName);
                }

                foreach (var initializer in newExpression.Initializers)
                {
                    ScanExpression(initializer.Value, bindings, namespaceName);
                }

                break;
            case CastExpression cast:
                ScanExpression(cast.Operand, bindings, namespaceName);
                ScanTypeReference(cast.TargetType, bindings, namespaceName);
                break;
            case IsExpression isExpression:
                ScanExpression(isExpression.Operand, bindings, namespaceName);
                ScanTypeReference(isExpression.TargetType, bindings, namespaceName);
                break;
            case ConditionalExpression conditional:
                ScanExpression(conditional.Condition, bindings, namespaceName);
                ScanExpression(conditional.WhenTrue, bindings, namespaceName);
                ScanExpression(conditional.WhenFalse, bindings, namespaceName);
                break;
            case InterpolatedStringExpression interpolated:
                foreach (var part in interpolated.Parts) ScanExpression(part, bindings, namespaceName);
                break;
            case LambdaExpression lambda:
                foreach (var parameter in lambda.Parameters)
                {
                    if (parameter.Type is { } type) ScanTypeReference(type, bindings, namespaceName);
                }
                if (lambda.ExpressionBody is { } expressionBody) ScanExpression(expressionBody, bindings, namespaceName);
                if (lambda.BlockBody is { } blockBody) ScanStatement(blockBody, bindings, namespaceName);
                break;
            case ReferenceArgumentExpression argument:
                ScanExpression(argument.Target, bindings, namespaceName);
                break;
            case OutVariableExpression variable:
                ScanTypeReference(variable.Type, bindings, namespaceName);
                break;
            case QueryExpression query:
                ScanQuerySource(query.From.Type, query.From.Source);
                for (var body = query.Body; body is not null; body = body.Continuation)
                {
                    foreach (var clause in body.Clauses)
                    {
                        switch (clause)
                        {
                            case QueryFrom from: ScanQuerySource(from.Type, from.Source); break;
                            case QueryLet let: ScanExpression(let.Value, bindings, namespaceName); break;
                            case QueryWhere where: ScanExpression(where.Predicate, bindings, namespaceName); break;
                            case QueryJoin join:
                                ScanQuerySource(join.Type, join.Source);
                                ScanExpression(join.LeftKey, bindings, namespaceName);
                                ScanExpression(join.RightKey, bindings, namespaceName);
                                break;
                            case QueryOrderBy orderBy:
                                foreach (var key in orderBy.Orderings) ScanExpression(key.Key, bindings, namespaceName);
                                break;
                        }
                    }
                    ScanExpression(body.Selector, bindings, namespaceName);
                    if (body.GroupKey is { } groupKey) ScanExpression(groupKey, bindings, namespaceName);
                }
                break;
        }

        void ScanQuerySource(TypeReference? type, Expression source)
        {
            if (type is not null) ScanTypeReference(type, bindings, namespaceName);
            ScanExpression(source, bindings, namespaceName);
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
                if (info.IsDelegate && declaration.DelegateSignature is { } delegateSignature)
                {
                    var returnType = ResolveType(delegateSignature.ReturnType, info);
                    if (returnType is not null)
                    {
                        info.DelegateSignature = new MethodSymbol(info, "Invoke", returnType, isStatic: false)
                        {
                            ReturnsByReference = delegateSignature.ReturnsByReference,
                            Parameters = ResolveParameters(delegateSignature, info),
                            Span = delegateSignature.Span,
                        };
                        if (delegateSignature.ReturnsByReference && returnType.IsVoid)
                            Error(DiagnosticCodes.InvalidReturn, "ref 委托不能返回 void。", delegateSignature.Span);
                    }
                }
                else if (info.IsEnum) DeclareEnumMembers(info, declaration);
                else if (info.IsStruct) DeclareStructMembers(info, declaration);
                else DeclareTypeMembers(info, declaration);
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

    private void DeclareEnumMembers(ClassInfo info, TypeDeclaration declaration)
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        long next = 0;
        foreach (var member in declaration.EnumMembers)
        {
            if (values.ContainsKey(member.Name))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "枚举成员 '" + member.Name + "' 重复定义。", member.Span);
                continue;
            }

            try
            {
                var value = member.Value is null ? checked((int)next) : EvaluateEnumValue(member.Value, values, info.Name);
                values.Add(member.Name, value);
                next = (long)value + 1;
            }
            catch (Exception ex) when (ex is ArithmeticException or InvalidOperationException)
            {
                Error(DiagnosticCodes.InvalidInitializer, "枚举成员必须是 int 范围内的常量表达式。", member.Span);
            }
        }

        info.EnumValues = values;
    }

    private void DeclareStructMembers(ClassInfo info, TypeDeclaration declaration)
    {
        var fields = new List<FieldSymbol>();
        var staticFields = new List<FieldSymbol>();
        var properties = new List<PropertySymbol>();
        var methods = new Dictionary<string, MethodSymbol>(StringComparer.Ordinal);
        var autoPropertyFields = new Dictionary<string, FieldSymbol>(StringComparer.Ordinal);
        var interfaceMethods = new List<InterfaceMethodSymbol>();
        var memberNames = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var member in declaration.Members)
        {
            if (member is MethodDeclaration constructor && (constructor.Name == info.Name ||
                constructor.Name == info.GenericTemplateName || info.Name.EndsWith("." + constructor.Name, StringComparison.Ordinal)))
            {
                if (constructor.IsStatic || constructor.IsVirtual || constructor.IsOverride || constructor.TypeParameters.Count > 0)
                {
                    Error(DiagnosticCodes.ConstructorViolation, "结构体构造函数不能是静态、虚、重写或泛型方法。", constructor.Span);
                    continue;
                }

                DeclareMethod(info, constructor, methods, fields, staticFields, interfaceMethods);
                continue;
            }

            var isMethod = member is MethodDeclaration;
            if (!memberNames.TryAdd(member.Name, isMethod) && (!isMethod || !memberNames[member.Name]))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "结构体 '" + info.Name + "' 中重复定义了成员 '" + member.Name + "'。", member.Span);
                continue;
            }

            switch (member)
            {
                case FieldDeclaration { IsConst: false } field:
                    DeclareField(info, field, fields, staticFields);
                    break;
                case MethodDeclaration { IsVirtual: false, IsOverride: false } method:
                    DeclareMethod(info, method, methods, fields, staticFields, interfaceMethods);
                    break;
                case PropertyDeclaration { IsVirtual: false, IsOverride: false } property:
                    if (property.IsAuto && !property.IsStatic && ResolveType(property.Type, info) is { IsVoid: false } type)
                    {
                        var backing = new FieldSymbol(info, "<" + property.Name + ">k__BackingField", type, isStatic: false,
                            isConst: false, isAutoPropertyBacking: true, MemberVisibility.Private);
                        fields.Add(backing);
                        autoPropertyFields[property.Name] = backing;
                    }
                    DeclareProperty(info, property, properties, fields, staticFields, autoPropertyFields, interfaceMethods);
                    break;
                default:
                    Error(DiagnosticCodes.InvalidInitializer, "结构体成员不能是常量、虚方法或重写。", member.Span);
                    break;
            }
        }

        if (info.Constructor is null && (fields.Any(field => field.Declaration?.Initializer is not null) ||
            properties.Any(property => !property.IsStatic && property.Declaration?.Initializer is not null)))
        {
            var initializer = new MethodSymbol(info, MethodSymbol.ConstructorName, TypeSymbol.Void, isStatic: false)
            {
                Body = new BlockStatement { Span = declaration.Span },
                Span = declaration.Span,
            };
            methods.Add(initializer.SignatureKey, initializer);
            info.Constructor = initializer;
        }

        info.DeclaredInstanceFields = fields;
        info.InstanceFields = fields;
        info.StaticFields = staticFields;
        info.Properties = properties;
        info.Methods = methods;
    }

    private static int EvaluateEnumValue(Expression expression, IReadOnlyDictionary<string, int> values, string enumName)
    {
        checked
        {
            switch (expression)
            {
                case IntLiteralExpression literal: return literal.Value;
                case CharLiteralExpression literal: return literal.Value;
                case IdentifierExpression identifier when values.TryGetValue(identifier.Name, out var value): return value;
                case MemberAccessExpression { Target: IdentifierExpression type } member when
                    (type.Name == enumName || enumName.EndsWith("." + type.Name, StringComparison.Ordinal)) && values.TryGetValue(member.Member, out var value):
                    return value;
                case UnaryExpression unary:
                    var operand = EvaluateEnumValue(unary.Operand, values, enumName);
                    return unary.Operator switch
                    {
                        UnaryOperator.Plus => operand,
                        UnaryOperator.Negate => -operand,
                        UnaryOperator.BitwiseNot => ~operand,
                        _ => throw new InvalidOperationException(),
                    };
                case BinaryExpression binary:
                    var left = EvaluateEnumValue(binary.Left, values, enumName);
                    var right = EvaluateEnumValue(binary.Right, values, enumName);
                    return binary.Operator switch
                    {
                        BinaryOperator.Add => left + right,
                        BinaryOperator.Subtract => left - right,
                        BinaryOperator.Multiply => left * right,
                        BinaryOperator.Divide => left / right,
                        BinaryOperator.Modulo => left % right,
                        BinaryOperator.BitwiseAnd => left & right,
                        BinaryOperator.BitwiseOr => left | right,
                        BinaryOperator.BitwiseXor => left ^ right,
                        BinaryOperator.ShiftLeft => left << right,
                        BinaryOperator.ShiftRight => left >> right,
                        _ => throw new InvalidOperationException(),
                    };
                default: throw new InvalidOperationException();
            }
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
            if (!property.IsAuto || property.IsStatic || info.IsInterface)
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

        if (properties.Any(property => property.Name == declaration.Name) ||
            IsMemberNameTaken(info, declaration.Name, instanceFields, staticFields, interfaceMethods: null))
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

        autoPropertyFields.TryGetValue(declaration.Name, out var backing);
        if (declaration.IsAuto && declaration.IsStatic && !info.IsInterface)
        {
            backing = new FieldSymbol(info, "<" + declaration.Name + ">k__BackingField", type,
                isStatic: true, isConst: false, isAutoPropertyBacking: true, MemberVisibility.Private);
            staticFields.Add(backing);
        }

        var symbol = new PropertySymbol(info, declaration.Name, type, declaration.IsStatic, declaration.Visibility, declaration.Span)
        {
            Declaration = declaration,
            IsVirtual = declaration.IsVirtual,
            IsOverride = declaration.IsOverride,
            BackingField = backing,
        };
        properties.Add(symbol);
    }

    private void DeclareMethod(ClassInfo info, MethodDeclaration declaration, Dictionary<string, MethodSymbol> methods, List<FieldSymbol> instanceFields, List<FieldSymbol> staticFields, List<InterfaceMethodSymbol> interfaceMethodSink)
    {
        // 构造函数：名字与类型名相同（泛型实例化类型的模板名为 GenericTemplateName）。
        var declaringName = info.GenericTemplateName ?? info.Name;
        if (!info.IsInterface && (declaration.Name == declaringName ||
            declaringName.EndsWith("." + declaration.Name, StringComparison.Ordinal)))
        {
            if (declaration.IsAsync || declaration.ReturnsByReference)
            {
                Error(DiagnosticCodes.InvalidConversion, "构造函数不能使用 async 或 ref 返回。", declaration.Span);
                return;
            }
            var ctorParameters = ResolveParameters(declaration, info);
            var ctorKey = MethodSymbol.ConstructorName + "/" + string.Join(",", ctorParameters.Select(parameter => parameter.SignatureName));
            if (methods.ContainsKey(ctorKey))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "类型 '" + info.Name + "' 中存在重复的构造函数签名。", declaration.Span);
                return;
            }

            var ctor = new MethodSymbol(info, MethodSymbol.ConstructorName, TypeSymbol.Void, isStatic: false)
            {
                Parameters = ctorParameters,
                Body = declaration.Body,
                IsUserCode = true,
                Span = declaration.Span,
            };
            methods[ctorKey] = ctor;
            info.Constructor ??= ctor;
            return;
        }

        var genericBindings = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        foreach (var parameter in declaration.TypeParameters)
        {
            if (!genericBindings.TryAdd(parameter, TypeSymbol.ReferenceType(parameter)))
            {
                Error(DiagnosticCodes.DuplicateParameter, "重复的泛型方法类型参数 '" + parameter + "'。", declaration.Span);
            }
        }

        foreach (var constraint in declaration.TypeConstraints)
        {
            if (!genericBindings.ContainsKey(constraint.ParameterName))
            {
                Error(DiagnosticCodes.UndefinedType, "未知类型参数 '" + constraint.ParameterName + "'。", constraint.Span);
            }
        }

        if (declaration.TypeParameters.Count > 0 && declaration.IsStatic && (declaration.IsVirtual || declaration.IsOverride))
        {
            Error(DiagnosticCodes.DuplicateModifier, "静态泛型方法不能声明为 virtual 或 override。", declaration.Span);
            return;
        }
        var returnType = ResolveType(declaration.ReturnType, info, genericBindings);
        if (returnType is null)
        {
            return;
        }

        if (declaration.ReturnsByReference && (returnType.IsVoid || declaration.IsAsync))
        {
            Error(DiagnosticCodes.InvalidReturn, "ref 返回需要非 void 的同步方法。", declaration.Span);
            return;
        }

        var parameters = ResolveParameters(declaration, info, genericBindings);
        var isGeneric = declaration.TypeParameters.Count > 0;
        if (declaration.IsAsync)
        {
            var openTask = isGeneric && returnType.ClassInfo is null &&
                declaration.ReturnType is { IsArray: false, Name: { } templateName, TypeArguments.Count: 1 } &&
                FindGenericTemplate(templateName, info.Declaration?.Namespace) == TaskTemplate.Name;
            if (!(returnType.ClassInfo?.IsTask == true || openTask) || info.IsInterface || (info.IsStruct && !declaration.IsStatic) ||
                parameters.Any(parameter => parameter.PassingMode != ParameterPassingMode.Value))
            {
                Error(DiagnosticCodes.InvalidConversion, "async 方法必须返回 Task 或 Task<T>，且不能是接口方法、结构体实例方法或包含 ref/out 参数。", declaration.Span);
                return;
            }
        }
        var symbol = new MethodSymbol(info, declaration.Name, returnType, declaration.IsStatic)
        {
            ReturnsByReference = declaration.ReturnsByReference,
            AsyncResultType = declaration.IsAsync ? returnType.ClassInfo?.TaskResultType ?? TypeSymbol.Void : null,
            Intrinsic = ReferenceEquals(info.Declaration, QueryLibrary.LookupTemplate) ? declaration.Name switch
            {
                "KeyHash" => IntrinsicKind.QueryKeyHash,
                "KeysEqual" => IntrinsicKind.QueryKeysEqual,
                _ => IntrinsicKind.None,
            } : IntrinsicKind.None,
            Parameters = parameters,
            Body = declaration.Body,
            IsUserCode = true,
            IsVirtual = info.IsInterface || declaration.IsVirtual,
            IsOverride = declaration.IsOverride,
            Span = declaration.Span,
            GenericTypeParameters = declaration.TypeParameters,
            GenericBindings = genericBindings,
            GenericConstraints = declaration.TypeConstraints,
            GenericDeclaration = isGeneric ? declaration : null,
            GenericSignatureKey = isGeneric ? GenericMethodSignature(declaration, info) : null,
            GenericReturnSignature = isGeneric ? GenericSignatureType(declaration.ReturnType, declaration, info) : null,
            GenericConstraintSignatures = isGeneric ? GenericConstraintKeys(declaration, info) : Array.Empty<string>(),
        };

        if (methods.ContainsKey(symbol.SignatureKey) ||
            IsMemberNameTaken(info, declaration.Name, instanceFields, staticFields, interfaceMethods: null))
        {
            Error(DiagnosticCodes.DuplicateDeclaration, "'" + info.Name + "' 中重复定义了成员 '" + declaration.Name + "'。", declaration.Span);
            return;
        }

        if (info.IsInterface)
        {
            if (interfaceMethodSink.Any(contract => contract.Name == declaration.Name &&
                (isGeneric ? contract.GenericDefinition?.SignatureKey == symbol.SignatureKey :
                    contract.GenericDefinition is null && contract.Parameters.Select(parameter => parameter.SignatureName)
                        .SequenceEqual(parameters.Select(parameter => parameter.SignatureName)))))
            {
                Error(DiagnosticCodes.DuplicateDeclaration, "接口 '" + info.Name + "' 中存在重复的方法签名。", declaration.Span);
                return;
            }

            if (declaration.IsStatic)
            {
                Error(DiagnosticCodes.DuplicateModifier, "接口方法不能是静态的。", declaration.Span);
            }

            if (declaration.Body is not null)
            {
                Error(DiagnosticCodes.UnexpectedToken, "接口方法不能有方法体。", declaration.Span);
            }

            interfaceMethodSink.Add(new InterfaceMethodSymbol(info, declaration.Name, returnType, parameters)
            {
                ReturnsByReference = declaration.ReturnsByReference,
                GenericDefinition = isGeneric ? symbol : null,
            });
            return;
        }

        if (declaration.Body is null)
        {
            Error(DiagnosticCodes.ExpectedToken, "类中的方法必须有方法体。", declaration.Span);
            return;
        }

        methods[symbol.SignatureKey] = symbol;
        _compilation.AddMethod(info.Name + "." + declaration.Name + "/" + parameters.Count, symbol);
    }

    private string GenericMethodSignature(MethodDeclaration method, ClassInfo owner) =>
        method.Name + "`" + method.TypeParameters.Count + "/" +
        string.Join(",", method.Parameters.Select(parameter => (parameter.PassingMode == ParameterPassingMode.Value ? string.Empty : "&") +
            GenericSignatureType(parameter.Type, method, owner)));

    private string[] GenericConstraintKeys(MethodDeclaration method, ClassInfo owner) =>
        method.TypeConstraints.Select(constraint => TypeParameterPosition(method, constraint.ParameterName) + ":" + constraint.Kind + ":" +
            (constraint.RequiredType is { } required ? GenericSignatureType(required, method, owner) : string.Empty))
            .Order(StringComparer.Ordinal).ToArray();

    private string GenericSignatureType(TypeReference reference, MethodDeclaration method, ClassInfo owner)
    {
        var name = reference.Name ?? reference.DisplayName.TrimEnd('[', ']');
        if (reference.TypeArguments.Count == 0)
        {
            var position = TypeParameterPosition(method, name);
            if (position >= 0)
                name = "!" + position;
            else if (owner.TypeBindings.TryGetValue(name, out var binding))
                name = binding.Name;
            else if (reference.Name is not null)
                name = Compilation.QualifyTypeName(name, owner.Declaration?.Namespace, _userTypes.ContainsKey, _compilation.Imports);
        }
        else
        {
            name = (FindGenericTemplate(name, owner.Declaration?.Namespace) ?? name) + "<" +
                string.Join(", ", reference.TypeArguments.Select(argument => GenericSignatureType(argument, method, owner))) + ">";
        }

        return reference.IsArray ? name + "[]" : name;
    }

    private static int TypeParameterPosition(MethodDeclaration method, string name)
    {
        for (var i = 0; i < method.TypeParameters.Count; i++)
        {
            if (method.TypeParameters[i] == name) return i;
        }

        return -1;
    }

    private IReadOnlyList<ParameterSymbol> ResolveParameters(
        MethodDeclaration declaration,
        ClassInfo? owner = null,
        IReadOnlyDictionary<string, TypeSymbol>? additionalBindings = null)
    {
        var parameters = new List<ParameterSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < declaration.Parameters.Count; index++)
        {
            var parameter = declaration.Parameters[index];
            var type = ResolveType(parameter.Type, owner, additionalBindings);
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

            if (isParams && parameter.PassingMode != ParameterPassingMode.Value)
            {
                Error(DiagnosticCodes.DuplicateModifier, "params 参数不能使用 ref 或 out。", parameter.Span);
            }
            parameters.Add(new ParameterSymbol(parameter.Name, type, parameter.Span, isParams, parameter.PassingMode));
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

    private TypeSymbol? ResolveType(
        TypeReference reference,
        ClassInfo? owner = null,
        IReadOnlyDictionary<string, TypeSymbol>? additionalBindings = null)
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

        if (additionalBindings is not null && reference.TypeArguments.Count == 0 && additionalBindings.TryGetValue(reference.Name, out var methodType))
        {
            return reference.IsArray ? TypeSymbol.MakeArray(methodType) : methodType;
        }

        if (additionalBindings is not null && reference.TypeArguments.Count > 0 &&
            ContainsMethodTypeParameter(reference, additionalBindings.Keys))
        {
            var templateName = FindGenericTemplate(reference.Name, owner?.Declaration?.Namespace);
            if (templateName is null)
            {
                Error(DiagnosticCodes.UndefinedType, "未定义的泛型类型 '" + reference.Name + "'。", reference.Span);
                return null;
            }

            if (reference.TypeArguments.Count != _genericTemplates[templateName].TypeParameters.Count)
            {
                Error(DiagnosticCodes.TypeMismatch, "泛型类型 '" + reference.Name + "' 的类型实参数量不匹配。", reference.Span);
                return null;
            }

            var openType = TypeSymbol.ReferenceType((reference with { IsArray = false }).DisplayName);
            return reference.IsArray ? TypeSymbol.MakeArray(openType) : openType;
        }

        var bindings = owner?.TypeBindings;
        if (bindings is not null && reference.TypeArguments.Count == 0 && bindings.TryGetValue(reference.Name, out var boundType))
        {
            // 泛型实例中的类型参数：直接替换为实际类型实参。
            return reference.IsArray ? TypeSymbol.MakeArray(boundType) : boundType;
        }

        var typeName = Compilation.QualifyTypeName(reference.Name, owner?.Declaration?.Namespace,
            candidate => _userTypes.ContainsKey(candidate) || _genericTemplates.ContainsKey(candidate), _compilation.Imports);
        if (reference.TypeArguments.Count > 0)
        {
            var instance = EnsureGenericInstance(typeName, reference.TypeArguments, bindings ?? EmptyBindings, owner?.Declaration?.Namespace, reference.Span);
            if (instance is null)
            {
                return null;
            }

            return reference.IsArray ? TypeSymbol.MakeArray(instance.Type) : instance.Type;
        }

        if (_genericTemplates.ContainsKey(typeName) && !_userTypes.ContainsKey(typeName))
        {
            Error(DiagnosticCodes.UndefinedType, "泛型类型 '" + reference.Name + "' 需要类型实参。", reference.Span);
            return null;
        }

        if (!_userTypes.TryGetValue(typeName, out var info))
        {
            Error(DiagnosticCodes.UndefinedType, "未定义的类型 '" + reference.Name + "'。", reference.Span);
            return null;
        }

        return reference.IsArray ? TypeSymbol.MakeArray(info.Type) : info.Type;
    }

    // ---------------------------------------------------------------- 槽位分配与虚方法表 ----------------------------------------------------------------

    private void AllocateLayout()
    {
        var activeStructs = new HashSet<ClassInfo>();
        var completedStructs = new HashSet<ClassInfo>();
        foreach (var info in _ordered.Where(type => type.IsStruct)) LayoutStruct(info);

        var staticBase = 0;
        foreach (var info in _ordered)
        {
            if (info.IsInterface)
            {
                continue;
            }

            // 继承布局：派生类的字段槽位从基类实例槽位之后开始，
            // 这样基类字段在派生类实例中保持同一偏移（访问器与构造链才能正确读写）。
            if (!info.IsStruct)
            {
                var slot = info.BaseType?.InstanceSlotCount ?? 0;
                foreach (var field in info.DeclaredInstanceFields)
                {
                    field.Slot = slot;
                    slot += field.Type.SlotCount;
                }

                info.InstanceSlotCount = info.Kind switch
                {
                    ClassKind.Delegate => 3,
                    ClassKind.Task => 2 + info.TaskResultType.SlotCount,
                    ClassKind.CancellationToken => 1,
                    _ => slot,
                };
                if (info.InstanceSlotCount > ushort.MaxValue + 1)
                    Error(DiagnosticCodes.InvalidBytecode, "实例字段槽位超过 65536。", info.Span);
            }

            var staticSlot = 0;
            foreach (var field in info.StaticFields)
            {
                field.StaticSlot = staticSlot;
                staticSlot += field.Type.SlotCount;
            }

            info.StaticSlotBase = staticBase;
            info.StaticSlotCount = staticSlot;
            staticBase += staticSlot;
            if (staticBase > ushort.MaxValue + 1)
                Error(DiagnosticCodes.InvalidBytecode, "程序静态字段槽位超过 65536。", info.Span);
        }

        AllocateVirtualSlots();

        void LayoutStruct(ClassInfo info)
        {
            if (completedStructs.Contains(info)) return;
            if (!activeStructs.Add(info))
            {
                Error(DiagnosticCodes.InvalidConversion, "结构体 '" + info.Name + "' 存在递归值类型布局。", info.Span);
                return;
            }

            var slot = 0;
            var references = new List<int>();
            foreach (var field in info.InstanceFields)
            {
                if (field.Type.ClassInfo is { IsStruct: true } nested) LayoutStruct(nested);
                field.Slot = slot;
                references.AddRange(field.Type.ReferenceSlotOffsets.Select(offset => slot + offset));
                slot += field.Type.SlotCount;
            }

            if (slot > byte.MaxValue)
                Error(DiagnosticCodes.InvalidBytecode, "结构体 '" + info.Name + "' 超过 255 个槽位。", info.Span);
            info.Type.SlotCount = Math.Max(1, slot);
            info.InstanceSlotCount = info.Type.SlotCount;
            info.ValueReferenceSlots = references;
            activeStructs.Remove(info);
            completedStructs.Add(info);
        }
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
                if (method.GenericDefinition is null)
                {
                    method.VirtualSlot = slot++;
                }
            }

            iface.InterfaceSlotCount = slot;
            iface.InterfaceSlotOffset = offset;
            foreach (var property in iface.Properties)
            {
                property.Getter = CreateAccessor(property.GetterName, property);
                property.Setter = CreateAccessor(property.SetterName, property);
                property.IsVirtual = true;
            }
            offset += slot;
        }

        static MethodSymbol? CreateAccessor(string name, PropertySymbol property)
        {
            var iface = property.DeclaringType;
            var contract = iface.InterfaceMethods.FirstOrDefault(method => method.Name == name);
            if (contract is null) return null;
            return new MethodSymbol(iface, name, contract.ReturnType, isStatic: false)
            {
                Parameters = contract.Parameters,
                IsAccessor = true,
                AccessorFor = property,
                IsVirtual = true,
                VirtualSlot = iface.InterfaceSlotOffset + contract.VirtualSlot,
                Span = property.Span,
            };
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
                    baseMethod = baseType.FindDeclaredMethods(method.Name).FirstOrDefault(candidate => SameMethodParameters(candidate, method));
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

                var sameReturnType = method.IsGenericDefinition
                    ? method.GenericReturnSignature == baseMethod.GenericReturnSignature
                    : ReferenceEquals(method.ReturnType, baseMethod.ReturnType);
                if (method.IsStatic || !sameReturnType || method.ReturnsByReference != baseMethod.ReturnsByReference)
                {
                    Error(DiagnosticCodes.TypeMismatch, "重写方法 '" + method.Name + "' 的签名必须与基类方法一致。", method.Span);
                    continue;
                }

                if (method.IsGenericDefinition && method.GenericConstraintSignatures.Count > 0 &&
                    !method.GenericConstraintSignatures.SequenceEqual(baseMethod.GenericConstraintSource.GenericConstraintSignatures))
                {
                    Error(DiagnosticCodes.TypeMismatch, "重写泛型方法 '" + method.Name + "' 的约束必须与基类方法一致。", method.Span);
                    continue;
                }

                method.OverriddenMethod = baseMethod;
                method.VirtualSlot = baseMethod.VirtualSlot;
                method.IsVirtual = true;
            }

            var nextSlot = Math.Max(
                Math.Max(baseSlots, interfacePrefix),
                info.Methods.Values.Where(m => m.VirtualSlot >= 0).Select(m => m.VirtualSlot + 1).DefaultIfEmpty(0).Max());

            // 类的虚方法排在接口槽位与基类槽位之后。
            foreach (var method in info.Methods.Values)
            {
                if (!method.IsVirtual || method.VirtualSlot >= 0 || method.IsOverride || method.IsGenericDefinition)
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
            var inheritedGeneric = info.BaseType?.GenericInterfaceImplementations;
            if (info.Interfaces.Count == 0)
            {
                info.InterfaceImplementations = inherited;
                info.GenericInterfaceImplementations = inheritedGeneric;
                continue;
            }

            var implementations = inherited is null
                ? new Dictionary<int, MethodSymbol>()
                : new Dictionary<int, MethodSymbol>(inherited);
            var genericImplementations = inheritedGeneric is null
                ? new Dictionary<MethodSymbol, MethodSymbol>()
                : new Dictionary<MethodSymbol, MethodSymbol>(inheritedGeneric);
            foreach (var iface in inherited is null ? info.AllInterfaces : CollectInterfaces(info.Interfaces))
            {
                foreach (var contract in iface.InterfaceMethods)
                {
                    var genericContract = contract.GenericDefinition;
                    var implementation = info.FindMethodsInHierarchy(contract.Name).FirstOrDefault(candidate => genericContract is not null
                        ? SameMethodParameters(candidate, genericContract)
                        : !candidate.IsGenericDefinition && SameParameterTypes(candidate.Parameters, contract.Parameters));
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

                    var matches = genericContract is not null
                        ? implementation.GenericReturnSignature == genericContract.GenericReturnSignature &&
                          implementation.GenericConstraintSource.GenericConstraintSignatures.SequenceEqual(genericContract.GenericConstraintSignatures)
                        : MatchesSignature(implementation, contract.ReturnType, contract.Parameters);
                    if (!matches || implementation.ReturnsByReference != contract.ReturnsByReference)
                    {
                        Error(
                            DiagnosticCodes.MissingInterfaceImplementation,
                            "接口方法 '" + contract.Name + "' 的参数、返回类型或泛型约束不匹配。",
                            implementation.Span);
                        continue;
                    }

                    if (genericContract is not null)
                        genericImplementations[genericContract] = implementation;
                    else
                        implementations[iface.InterfaceSlotOffset + contract.VirtualSlot] = implementation;
                }
            }

            info.InterfaceImplementations = implementations;
            info.GenericInterfaceImplementations = genericImplementations;
        }
    }

    private static bool SameMethodParameters(MethodSymbol left, MethodSymbol right) =>
        left.IsGenericDefinition == right.IsGenericDefinition && (left.IsGenericDefinition
            ? left.SignatureKey == right.SignatureKey && left.Parameters.Select(parameter => parameter.PassingMode)
                .SequenceEqual(right.Parameters.Select(parameter => parameter.PassingMode))
            : SameParameterTypes(left.Parameters, right.Parameters));

    private static bool MatchesSignature(MethodSymbol method, TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters)
    {
        return ReferenceEquals(method.ReturnType, returnType) && SameParameterTypes(method.Parameters, parameters);
    }

    private static bool SameParameterTypes(IReadOnlyList<ParameterSymbol> left, IReadOnlyList<ParameterSymbol> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < right.Count; i++)
        {
            if (!ReferenceEquals(left[i].Type, right[i].Type) || left[i].PassingMode != right[i].PassingMode)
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

    private void ValidateGenericTypeConstraints()
    {
        foreach (var type in _ordered.ToArray())
        {
            if (type.Declaration is not { } declaration) continue;
            foreach (var constraint in declaration.TypeConstraints)
            {
                if (!type.TypeBindings.TryGetValue(constraint.ParameterName, out var argument))
                {
                    Error(DiagnosticCodes.UndefinedType, "未知类型参数 '" + constraint.ParameterName + "'。", constraint.Span);
                    continue;
                }

                var requiredType = constraint.RequiredType is { } required
                    ? ResolveGenericArgument(required, type.TypeBindings, declaration.Namespace) : null;
                if (!SatisfiesConstraint(argument, constraint.Kind, requiredType))
                {
                    Error(DiagnosticCodes.TypeMismatch, "类型 '" + argument.Name + "' 不满足 '" + constraint.ParameterName + "' 的泛型约束。", constraint.Span);
                }
            }
        }
    }

    internal static bool SatisfiesConstraint(TypeSymbol argument, GenericConstraintKind kind, TypeSymbol? requiredType) => kind switch
    {
        GenericConstraintKind.ReferenceType => argument.IsReferenceLike,
        GenericConstraintKind.ValueType => argument.IsNullablePrimitive && !argument.IsErrorType(),
        GenericConstraintKind.BaseType => requiredType is not null && requiredType.IsAssignableFrom(argument),
        GenericConstraintKind.Constructor => argument.IsNullablePrimitive || argument.ClassInfo is { IsInterface: false } info &&
            info.FindConstructors().Any(constructor => constructor.Parameters.Count == 0),
        _ => false,
    };
}
