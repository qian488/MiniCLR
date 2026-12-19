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
                OwnerTypeName = symbol.DeclaringType.Name,
                SlotNames = body?.SlotNames ?? new Dictionary<int, string>(),
                LocalSlotCount = body?.LocalSlotCount ?? 0,
                ExceptionClauses = body?.ExceptionClauses.ToArray() ?? Array.Empty<ExceptionClause>(),
                OwnerTypeIndex = program.Image.GetTypeInfoIndex(symbol.DeclaringType.Type),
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

        // 类型索引沿用编译器映像中的登记顺序。
        foreach (var type in compilation.OrderedTypes)
        {
            program.Image.GetTypeInfoIndex(type.Type);
        }

        var stringArrayIndex = program.Image.GetTypeInfoIndex(TypeSymbol.MakeArray(compilation.StringType.Type));
        var typeInfos = program.Image.TypeInfos;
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
                InterfaceIndices = classInfo.AllInterfaces.Select(i => program.Image.GetTypeInfoIndex(i.Type)).ToArray(),
                IsException = ReferenceEquals(classInfo, compilation.ExceptionType),
                IsInterface = classInfo.IsInterface,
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
