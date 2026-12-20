using MiniCLR.Core;
using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Vm;

/// <summary>
/// 把编译器产物（<see cref="CompiledProgram"/>）翻译成虚拟机可执行的映像：
/// 方法表、类型信息（对象布局 / 虚方法表 / 静态存储）、常量池与入口。
/// 方法索引直接沿用编译器分配的索引，保证任何时刻 <c>Call 索引</c> 都能解析到同一个方法。
/// </summary>
public static class ImageBuilder
{
    internal const int QueryCursorHeaderSlots = 2;

    /// <summary>构建可执行映像。</summary>
    public static ExecutableImage Build(CompiledProgram program)
    {
        var compilation = program.Compilation;
        // 1. 方法表（顺序与编译器一致，以 Image.Methods 为准——它可能比编译产物更长）。
        var methods = new List<ExecutableMethod>(program.Image.Methods.Count);
        for (var i = 0; i < program.Image.Methods.Count; i++)
        {
            var symbol = program.Image.Methods[i];
            var body = i < program.Methods.Count ? program.Methods[i] : null;
            methods.Add(new ExecutableMethod
            {
                Name = symbol.QualifiedName,
                QueryKeySlots = symbol.Intrinsic is IntrinsicKind.QueryKeyHash or IntrinsicKind.QueryKeysEqual
                    ? BuildQueryKeySlots(symbol.Parameters[0].Type) : null,
                Instructions = body is not null ? body.Instructions.ToArray() : new[] { new Instruction(OpCode.Ret, 0, 0) },
                ReturnSlotCount = symbol.ReturnSlotCount,
                AsyncTaskTypeIndex = symbol.IsAsync ? program.Image.GetTypeInfoIndex(symbol.ReturnType) : -1,
                HostTaskTypeIndex = symbol.Intrinsic is IntrinsicKind.TaskDelay or IntrinsicKind.TaskReadLine
                    ? program.Image.GetTypeInfoIndex(symbol.ReturnType) : -1,
                AsyncResultSlotCount = symbol.AsyncResultSlotCount,
                ReturnsByReference = symbol.ReturnsByReference,
                ReturnTypeName = symbol.ReturnsByReference ? "ref " + symbol.ReturnType.Name : symbol.ReturnType.Name,
                QueryElementSlotCount = symbol.QueryElementType?.SlotCount ?? 0,
                QueryElementReferences = symbol.QueryElementType?.ReferenceSlotOffsets ?? Array.Empty<int>(),
                IsStatic = symbol.IsStatic,
                InstanceReceiverSlotCount = symbol.ReceiverSlotCount,
                IsValueConstructor = symbol.IsConstructor && symbol.DeclaringType.IsStruct,
                HasManagedReceiver = symbol.HasManagedReceiver,
                ParameterSlotCounts = symbol.Parameters.Select(parameter => parameter.SlotCount).ToArray(),
                ParameterReferences = symbol.Parameters.Select(parameter => parameter.IsByReference).ToArray(),
                ParameterNames = symbol.Parameters.Select(p => p.Name).ToArray(),
                ParameterTypeNames = symbol.Parameters.Select(p => p.Type.Name).ToArray(),
                OwnerTypeName = symbol.DeclaringType.Name,
                SlotNames = body?.SlotNames ?? new Dictionary<int, string>(),
                ReferenceSlots = BuildReferenceSlots(symbol, body),
                RefLocalSlots = body?.RefLocalSlots ?? Array.Empty<int>(),
                LocalSlotCount = body?.LocalSlotCount ?? 0,
                ExceptionClauses = body?.ExceptionClauses.ToArray() ?? Array.Empty<ExceptionClause>(),
                OwnerTypeIndex = program.Image.GetTypeInfoIndex(symbol.DeclaringType.Type),
                VirtualSlot = symbol.VirtualSlot,
                Intrinsic = symbol.Intrinsic,
            });
        }

        // 2. 静态字段基址。
        var staticBase = new Dictionary<ClassInfo, int>();
        var staticReferenceSlots = new List<int>();
        var staticCursor = 0;
        foreach (var type in compilation.OrderedTypes)
        {
            staticBase[type] = staticCursor;
            staticReferenceSlots.AddRange(type.StaticFields
                .SelectMany(field => field.Type.ReferenceSlotOffsets.Select(offset => staticCursor + field.StaticSlot + offset)));
            staticCursor += type.StaticSlotCount;
        }

        // 类型索引沿用编译器映像中的登记顺序。
        foreach (var type in compilation.OrderedTypes)
        {
            program.Image.GetTypeInfoIndex(type.Type);
        }

        var stringArrayIndex = program.Image.GetTypeInfoIndex(TypeSymbol.MakeArray(compilation.StringType.Type));
        var typeInfos = program.Image.TypeInfos;
        var variantGroups = typeInfos.Select((type, index) => (Type: type, Index: index))
            .Where(entry => entry.Type.ClassInfo is { GenericTemplateName: not null, Declaration.TypeParameterVariances.Count: > 0 })
            .GroupBy(entry => entry.Type.ClassInfo!.GenericTemplateName!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var types = new List<RuntimeType>(typeInfos.Count);
        for (var i = 0; i < typeInfos.Count; i++)
        {
            var symbol = typeInfos[i];
            var classInfo = symbol.IsArray ? null : symbol.ClassInfo;

            if (classInfo is null)
            {
                // 数组类型：记录元素槽数，供 NewArr / LdElem / StElem 计算宽度。
                var elementSlots = symbol.IsArray ? Math.Max(1, symbol.ElementType?.SlotCount ?? 1) : 0;
                types.Add(new RuntimeType
                {
                    Name = symbol.Name,
                    InstanceSlotCount = 0,
                    ReferenceSlots = Array.Empty<int>(),
                    VirtualTable = Array.Empty<int>(),
                    IsArray = symbol.IsArray,
                    ElementTypeIndex = program.Image.GetTypeInfoIndex(symbol.ElementType),
                    ElementSlotCount = elementSlots,
                    ElementsAreReferences = symbol.ElementType?.IsReferenceLike == true,
                    ElementReferenceSlots = symbol.ElementType?.ReferenceSlotOffsets.ToArray() ?? Array.Empty<int>(),
                    StaticBase = 0,
                    StaticSlotCount = 0,
                });
                continue;
            }

            var baseTypeInfoIndex = program.Image.GetTypeInfoIndex(classInfo.BaseType?.Type);
            types.Add(new RuntimeType
            {
                Name = classInfo.Name,
                InstanceSlotCount = classInfo.InstanceSlotCount,
                ReferenceSlots = classInfo.IsDelegate
                    ? [1, 2]
                    : classInfo.IsTask
                        ? classInfo.TaskResultType.ReferenceSlotOffsets.Select(offset => offset + 2).Prepend(1).ToArray()
                    : classInfo.InstanceFields.SelectMany(f => f.Type.ReferenceSlotOffsets.Select(offset => f.Slot + offset)).ToArray(),
                IsTask = classInfo.IsTask,
                TaskResultSlotCount = classInfo.IsTask ? classInfo.TaskResultType.SlotCount : 0,
                TaskResultReferences = classInfo.IsTask ? classInfo.TaskResultType.ReferenceSlotOffsets : Array.Empty<int>(),
                VirtualTable = new int[classInfo.HeaderSlotCount],
                GenericVirtualTable = classInfo.GenericVirtualImplementations?.ToDictionary(
                    implementation => implementation.Key, implementation => program.Image.IndexOf(implementation.Value)),
                BaseTypeIndex = baseTypeInfoIndex,
                InterfaceIndices = classInfo.AllInterfaces.Select(i => program.Image.GetTypeInfoIndex(i.Type)).ToArray(),
                IsException = ReferenceEquals(classInfo, compilation.ExceptionType),
                IsInterface = classInfo.IsInterface,
                IsStruct = classInfo.IsStruct,
                IsDelegate = classInfo.IsDelegate,
                VariantTargets = classInfo.GenericTemplateName is { } templateName &&
                    variantGroups.TryGetValue(templateName, out var variants)
                        ? variants.Where(entry => entry.Index != i && entry.Type.IsAssignableFrom(symbol)).Select(entry => entry.Index).ToArray()
                        : Array.Empty<int>(),
                StaticBase = staticBase.TryGetValue(classInfo, out var sb) ? sb : 0,
                StaticSlotCount = classInfo.StaticSlotCount,
            });
        }

        // 按继承顺序填表，虚方法表顺序与类型索引独立。
        foreach (var classInfo in compilation.OrderedTypes)
        {
            var type = types[program.Image.GetTypeInfoIndex(classInfo.Type)];
            var table = type.VirtualTable;
            Array.Fill(table, -1);
            if (type.BaseTypeIndex >= 0)
            {
                var baseTable = types[type.BaseTypeIndex].VirtualTable;
                Array.Copy(baseTable, table, baseTable.Length);
            }

            foreach (var method in classInfo.Methods.Values)
            {
                if (method.VirtualSlot >= 0)
                {
                    table[method.VirtualSlot] = program.Image.GetMethodIndex(method);
                }
            }

            if (classInfo.InterfaceImplementations is { } implementations)
            {
                foreach (var (slot, method) in implementations)
                {
                    table[slot] = method.VirtualSlot >= 0 ? table[method.VirtualSlot] : program.Image.GetMethodIndex(method);
                }
            }

            if (!classInfo.IsInterface)
            {
                BindVariantInterfaceSlots(type, table, types, typeInfos);
            }
        }

        // 4. 静态初始化器。
        var staticInitializers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var type in compilation.OrderedTypes)
        {
            if (type.StaticInitializer is { } initializer)
            {
                staticInitializers[type.Name] = program.Image.GetMethodIndex(initializer);
            }
        }

        foreach (var method in methods.Where(method => method.QueryElementSlotCount > 0))
        {
            var frameStart = QueryCursorHeaderSlots + method.QueryElementSlotCount;
            method.QueryCursorTypeIndex = types.Count;
            types.Add(new RuntimeType
            {
                Name = method.Name + "$cursor",
                InstanceSlotCount = frameStart + method.TotalArgumentSlots + method.LocalSlotCount,
                ReferenceSlots = method.QueryElementReferences.Select(slot => slot + QueryCursorHeaderSlots)
                    .Concat(method.ReferenceSlots.Select(slot => slot + frameStart)).ToArray(),
                VirtualTable = Array.Empty<int>(),
                BaseTypeIndex = -1,
            });
        }

        return new ExecutableImage
        {
            Methods = methods,
            Types = types,
            Strings = program.Image.Strings.ToArray(),
            Doubles = program.Image.Doubles.ToArray(),
            EntryPointIndex = program.Image.GetMethodIndex(compilation.EntryPoint!),
            StaticSlotCount = staticCursor,
            StaticReferenceSlots = staticReferenceSlots,
            HasExactReferenceMaps = true,
            ObjectTypeIndex = program.Image.GetTypeInfoIndex(compilation.ObjectType.Type),
            ExceptionTypeIndex = program.Image.GetTypeInfoIndex(compilation.ExceptionType.Type),
            StringTypeIndex = program.Image.GetTypeInfoIndex(compilation.StringType.Type),
            StringArrayTypeIndex = stringArrayIndex,
            StaticInitializers = staticInitializers,
            StaticFieldNames = BuildStaticFieldNames(compilation, staticBase, staticCursor),
            MethodIndexByName = methods
                .Select((m, i) => (m.Name, i))
                .GroupBy(pair => pair.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().i, StringComparer.Ordinal),
        };
    }

    private static QueryKeySlot[] BuildQueryKeySlots(TypeSymbol keyType)
    {
        var slots = new List<QueryKeySlot>();
        AddSlots(keyType, 0);
        return slots.ToArray();

        void AddSlots(TypeSymbol type, int offset)
        {
            if (type.IsStruct)
            {
                foreach (var field in type.ClassInfo!.InstanceFields)
                    AddSlots(field.Type, offset + field.Slot);
                return;
            }

            var kind = type.IsFloat ? QueryKeyKind.Float : type.IsReferenceLike ? QueryKeyKind.Reference : QueryKeyKind.Int;
            slots.Add(new QueryKeySlot(offset, kind));
        }
    }

    private static void BindVariantInterfaceSlots(RuntimeType owner, int[] table,
        IReadOnlyList<RuntimeType> types, IReadOnlyList<TypeSymbol> symbols)
    {
        if (!owner.InterfaceIndices.Any(index => types[index].VariantTargets.Length > 0)) return;

        // 精确契约优先。没有精确契约时，按已实现接口的声明顺序选择兼容契约。
        var mapped = new HashSet<int>(owner.InterfaceIndices);
        foreach (var sourceIndex in owner.InterfaceIndices)
        {
            var source = symbols[sourceIndex].ClassInfo!;
            foreach (var targetIndex in types[sourceIndex].VariantTargets)
            {
                if (!mapped.Add(targetIndex)) continue;
                var target = symbols[targetIndex].ClassInfo!;
                if (target.InterfaceSlotCount == 0) continue;
                Array.Copy(table, source.InterfaceSlotOffset, table, target.InterfaceSlotOffset, target.InterfaceSlotCount);
            }
        }
    }

    private static int[] BuildReferenceSlots(MethodSymbol method, MiniCLR.Core.Bytecode.MethodBody? body)
    {
        var slots = new HashSet<int>(body?.ReferenceSlots ?? Array.Empty<int>());
        var slot = method.ReceiverSlotCount;
        if (!method.IsStatic)
        {
            if (method.HasManagedReceiver) slots.Add(0);
            else slots.UnionWith(method.DeclaringType.Type.ReferenceSlotOffsets);
        }

        foreach (var parameter in method.Parameters)
        {
            if (parameter.IsByReference) slots.Add(slot);
            else foreach (var offset in parameter.Type.ReferenceSlotOffsets)
            {
                slots.Add(slot + offset);
            }

            slot += parameter.SlotCount;
        }

        return slots.Order().ToArray();
    }

    /// <summary>静态槽位 → "类名.字段名"。</summary>
    private static string[] BuildStaticFieldNames(Compilation compilation, Dictionary<ClassInfo, int> staticBase, int slotCount)
    {
        var names = new string[slotCount];
        foreach (var type in compilation.OrderedTypes)
        {
            foreach (var field in type.StaticFields)
            {
                var index = staticBase[type] + field.StaticSlot;
                if (index >= 0 && index < names.Length)
                {
                    names[index] = type.Name + "." + field.Name;
                }
            }
        }

        return names;
    }
}
