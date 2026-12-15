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
    /// <summary>构建可执行映像。</summary>
    public static ExecutableImage Build(CompiledProgram program)
    {
        var compilation = program.Compilation;
        var typeIndexOf = new Dictionary<ClassInfo, int>();
        for (var i = 0; i < compilation.OrderedTypes.Count; i++)
        {
            typeIndexOf[compilation.OrderedTypes[i]] = i;
        }

        // 1. 方法表（顺序与编译器一致，以 Image.Methods 为准——它可能比编译产物更长）。
        var methods = new List<ExecutableMethod>(program.Image.Methods.Count);
        for (var i = 0; i < program.Image.Methods.Count; i++)
        {
            var symbol = program.Image.Methods[i];
            var body = i < program.Methods.Count ? program.Methods[i] : null;
            methods.Add(new ExecutableMethod
            {
                Name = symbol.QualifiedName,
                Instructions = body is not null ? body.Instructions.ToArray() : new[] { new Instruction(OpCode.Ret, 0, 0) },
                ReturnSlotCount = symbol.ReturnType.IsVoid ? 0 : symbol.ReturnType.SlotCount,
                ReturnTypeName = symbol.ReturnType.Name,
                IsStatic = symbol.IsStatic,
                ParameterSlotCounts = symbol.Parameters.Select(p => p.Type.SlotCount).ToArray(),
                ParameterNames = symbol.Parameters.Select(p => p.Name).ToArray(),
                ParameterTypeNames = symbol.Parameters.Select(p => p.Type.Name).ToArray(),
                OwnerTypeName = symbol.DeclaringType?.Name,
                SlotNames = body?.SlotNames ?? new Dictionary<int, string>(),
                LocalSlotCount = body?.LocalSlotCount ?? 0,
                ExceptionClauses = body?.ExceptionClauses.ToArray() ?? Array.Empty<ExceptionClause>(),
                OwnerTypeIndex = symbol.DeclaringType is { } owner ? program.Image.GetTypeInfoIndex(owner.Type) : -1,
                VirtualSlot = symbol.VirtualSlot,
                Intrinsic = symbol.Intrinsic,
            });
        }

        // 2. 静态字段基址。
        var staticBase = new Dictionary<ClassInfo, int>();
        var staticCursor = 0;
        foreach (var type in compilation.OrderedTypes)
        {
            staticBase[type] = staticCursor;
            staticCursor += type.StaticSlotCount;
        }

        // 3. 类型信息（对象布局 / 虚方法表 / 继承关系 / 数组元素布局）。
        // 索引必须与编译器产物 Image.TypeInfos 完全一致（字节码里的类型索引就是它），
        // 因此先把所有类与内建类型登记进 TypeInfos，再补齐按需登记的数组类型。
        foreach (var type in compilation.OrderedTypes)
        {
            program.Image.GetTypeInfoIndex(type.Type);
        }

        // 2b. 预先登记所有数组的元素类型：数组类型要记录 ElementTypeIndex，
        // 供 GC 精确扫描引用元素与类型转换判定使用；登记元素类型可能追加新的类型项（如多维数组），
        // 因此循环以实时 Count 为准。
        for (var i = 0; i < program.Image.TypeInfos.Count; i++)
        {
            var symbol = program.Image.TypeInfos[i];
            if (symbol.IsArray && symbol.ElementType is not null)
            {
                program.Image.GetTypeInfoIndex(symbol.ElementType);
            }
        }

        var typeInfos = program.Image.TypeInfos;
        var types = new List<RuntimeType>(typeInfos.Count);
        for (var i = 0; i < typeInfos.Count; i++)
        {
            var symbol = typeInfos[i];
            var classInfo = symbol.IsArray ? null : symbol.ClassInfo;

            if (classInfo is null)
            {
                // 数组类型：记录元素类型、元素槽数与元素是否为引用，
                // 供 NewArr / LdElem / StElem 计算宽度，并让 GC 精确扫描引用元素。
                var elementType = symbol.IsArray ? symbol.ElementType : null;
                var elementSlots = elementType is null ? 0 : Math.Max(1, elementType.SlotCount);
                types.Add(new RuntimeType
                {
                    Name = symbol.Name,
                    InstanceSlotCount = 0,
                    ReferenceSlots = Array.Empty<int>(),
                    VirtualTable = Array.Empty<int>(),
                    BaseTypeIndex = -1,
                    IsArray = symbol.IsArray,
                    ElementTypeIndex = elementType is null ? -1 : program.Image.GetTypeInfoIndex(elementType),
                    ElementSlotCount = elementSlots,
                    ElementsAreReferences = elementType is not null && elementType.IsReferenceLike,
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
                ReferenceSlots = classInfo.InstanceFields.Where(f => f.Type.IsReferenceLike).Select(f => f.Slot).ToArray(),
                VirtualTable = new int[classInfo.HeaderSlotCount],
                BaseTypeIndex = baseTypeInfoIndex,
                InterfaceIndices = classInfo.Interfaces.Select(i => program.Image.GetTypeInfoIndex(i.Type)).Where(x => x >= 0).ToArray(),
                IsException = ReferenceEquals(classInfo, compilation.ExceptionType),
                IsInterface = classInfo.IsInterface,
                StaticBase = staticBase.TryGetValue(classInfo, out var sb) ? sb : 0,
                StaticSlotCount = classInfo.StaticSlotCount,
            });
        }

        // 3b. 虚方法表：必须按「基类先于派生类」的顺序填充，
        // 因为派生类要复制基类已绑定的槽（类型可能以任意顺序登记在 TypeInfos 中）。
        var builtTypes = new HashSet<int>();
        var pending = new List<int>();
        for (var i = 0; i < types.Count; i++)
        {
            var classInfo = typeInfos[i].IsArray ? null : typeInfos[i].ClassInfo;
            if (classInfo is not null)
            {
                pending.Add(i);
            }
        }

        while (pending.Count > 0)
        {
            var progressed = false;
            for (var k = pending.Count - 1; k >= 0; k--)
            {
                var index = pending[k];
                var classInfo = typeInfos[index].ClassInfo!;
                var baseIndex = types[index].BaseTypeIndex;
                if (baseIndex >= 0 && !builtTypes.Contains(baseIndex) && pending.Contains(baseIndex))
                {
                    // 基类尚未构建，稍后再处理。
                    continue;
                }

                var table = types[index].VirtualTable;
                Array.Fill(table, -1);
                if (baseIndex >= 0 && baseIndex < types.Count && builtTypes.Contains(baseIndex))
                {
                    var baseTable = types[baseIndex].VirtualTable;
                    Array.Copy(baseTable, table, Math.Min(baseTable.Length, table.Length));
                }

                foreach (var method in classInfo.Methods.Values)
                {
                    if (method.VirtualSlot >= 0 && method.VirtualSlot < table.Length)
                    {
                        table[method.VirtualSlot] = program.Image.GetMethodIndex(method);
                    }
                }

                builtTypes.Add(index);
                pending.RemoveAt(k);
                progressed = true;
            }

            if (!progressed)
            {
                // 存在环（不应发生）：直接按剩余顺序填充，避免死循环。
                foreach (var index in pending)
                {
                    var table = types[index].VirtualTable;
                    Array.Fill(table, -1);
                    foreach (var method in typeInfos[index].ClassInfo!.Methods.Values)
                    {
                        if (method.VirtualSlot >= 0 && method.VirtualSlot < table.Length)
                        {
                            table[method.VirtualSlot] = program.Image.GetMethodIndex(method);
                        }
                    }

                    builtTypes.Add(index);
                }

                pending.Clear();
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

        return new ExecutableImage
        {
            Methods = methods,
            Types = types,
            Strings = program.Image.Strings.ToArray(),
            Doubles = program.Image.Doubles.ToArray(),
            EntryPointIndex = program.Image.GetMethodIndex(compilation.EntryPoint!),
            StaticSlotCount = staticCursor,
            ObjectTypeIndex = typeIndexOf.TryGetValue(compilation.ObjectType, out var objectIndex) ? objectIndex : 0,
            ExceptionTypeIndex = typeIndexOf.TryGetValue(compilation.ExceptionType, out var exceptionIndex) ? exceptionIndex : -1,
            StringTypeIndex = typeIndexOf.TryGetValue(compilation.StringType, out var stringIndex) ? stringIndex : -1,
            StaticInitializers = staticInitializers,
            StaticFieldNames = BuildStaticFieldNames(compilation, staticBase),
            MethodIndexByName = methods
                .Select((m, i) => (m.Name, i))
                .GroupBy(pair => pair.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().i, StringComparer.Ordinal),
        };
    }

    /// <summary>静态槽位 → "类名.字段名"。</summary>
    private static string[] BuildStaticFieldNames(Compilation compilation, Dictionary<ClassInfo, int> staticBase)
    {
        var names = new string[staticBase.Values.DefaultIfEmpty(0).Max() + compilation.OrderedTypes.Sum(t => t.StaticSlotCount)];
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
