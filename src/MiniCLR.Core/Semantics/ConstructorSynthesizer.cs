using System.Text;
using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

/// <summary>
/// 根据类声明合成编译器需要的成员（这些成员不在源码中书写，而是由编译器生成 AST 后走同一条语义分析 + 代码生成通道）：
///  - 属性访问器（get_X / set_X），自动属性的访问器直接读写后备字段；
///  - 实例初始化方法（$init）：执行字段初始化器与自动属性初始化器；
///  - 基类构造调用（.super）：以同名参数转发到基类构造函数；
///  - 默认构造函数（.ctor）：实例用户没有书写构造函数时生成。
/// 用户书写的构造函数 <c>.ctor</c> 由语义分析检查其首语句必须是 <c>base(...)</c>，并绑定为 .super 调用。
/// </summary>
internal static class ConstructorSynthesizer
{
    /// <summary>为单个类型补齐合成成员（在成员声明完成、槽位分配之前调用）。</summary>
    internal static void SynthesizeType(ClassInfo info)
    {
        if (info.IsInterface || info.Declaration is null)
        {
            return;
        }

        var methods = new Dictionary<string, MethodSymbol>(info.Methods, StringComparer.Ordinal);

        SynthesizeAccessors(info, methods);
        SynthesizeStaticInitializer(info, methods);
        if (!info.IsStruct)
        {
            SynthesizeInstanceInitializer(info, methods);
            SynthesizeBaseConstructor(info, methods);
            SynthesizeDefaultConstructor(info, methods);
            InitializeUserConstructors(info, methods);
        }

        info.Methods = methods;
    }

    private static void InitializeUserConstructors(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        foreach (var ctor in methods.Values.Where(method => method.IsConstructor && method.IsUserCode && method.Body is not null))
        {
            var body = ctor.Body!;
            if (body.Statements.FirstOrDefault() is ExpressionStatement { Expression: CallExpression { Callee: ThisConstructorCallExpression } })
            {
                continue;
            }

            var statements = body.Statements.ToList();
            var hasExplicitBase = statements.FirstOrDefault() is ExpressionStatement { Expression: CallExpression { Callee: BaseConstructorCallExpression } };
            if (!hasExplicitBase && info.BaseType?.FindConstructors().Any(baseCtor => baseCtor.Parameters.Count == 0 || baseCtor.ParamsParameter is not null && baseCtor.Parameters.Count == 1) == true)
            {
                statements.Insert(0, new ExpressionStatement
                {
                    Expression = new CallExpression { Callee = new BaseConstructorCallExpression { Span = ctor.Span }, Span = ctor.Span },
                    Span = ctor.Span,
                });
                hasExplicitBase = true;
            }

            if (info.InstanceInitializer is not null)
            {
                statements.Insert(hasExplicitBase ? 1 : 0, new ExpressionStatement
                {
                    Expression = new CallExpression
                    {
                        Callee = new IdentifierExpression { Name = MethodSymbol.InstanceInitializerName, Span = ctor.Span },
                        Span = ctor.Span,
                    },
                    Span = ctor.Span,
                });
            }

            ctor.Body = body with { Statements = statements };
        }
    }

    /// <summary>
    /// 静态初始化器 .cctor：执行静态字段的初始值。
    /// 由虚拟机在首次访问该类型前调用。
    /// </summary>
    private static void SynthesizeStaticInitializer(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        if (methods.ContainsKey(MethodSymbol.StaticInitializerName))
        {
            return;
        }

        var statements = new List<Statement>();
        var span = info.Span;
        foreach (var field in info.StaticFields)
        {
            var initializer = field.IsAutoPropertyBacking
                ? info.Properties.FirstOrDefault(property => ReferenceEquals(property.BackingField, field))?.Declaration?.Initializer
                : field.Declaration?.Initializer;
            if (initializer is null)
            {
                continue;
            }

            statements.Add(new ExpressionStatement
            {
                Expression = new AssignmentExpression
                {
                    Target = new IdentifierExpression { Name = field.Name, Span = initializer.Span },
                    Operator = AssignmentOperator.Assign,
                    Value = initializer,
                    Span = initializer.Span,
                },
                Span = initializer.Span,
            });
        }

        if (statements.Count == 0)
        {
            return;
        }

        var method = new MethodSymbol(info, MethodSymbol.StaticInitializerName, TypeSymbol.Void, isStatic: true)
        {
            Parameters = Array.Empty<ParameterSymbol>(),
            Body = new BlockStatement { Statements = statements, Span = span },
            IsUserCode = false,
            Span = span,
        };
        methods[method.Name] = method;
        info.StaticInitializer = method;
    }

    private static void SynthesizeAccessors(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        foreach (var property in info.Properties)
        {
            var declaration = property.Declaration;
            if (declaration is null)
            {
                continue;
            }

            if (declaration.Getter is not null)
            {
                var body = declaration.IsAuto
                    ? CreateAutoAccessorBody(property, isSetter: false)
                    : declaration.Getter;
                var getter = new MethodSymbol(info, property.GetterName, property.Type, property.IsStatic)
                {
                    IsAccessor = true,
                    AccessorFor = property,
                    IsVirtual = property.IsVirtual,
                    IsOverride = property.IsOverride,
                    IsUserCode = !declaration.IsAuto,
                    Body = body,
                    Span = declaration.Getter.Span,
                };
                property.Getter = getter;
                methods[getter.Name] = getter;
            }

            if (declaration.Setter is not null)
            {
                var body = declaration.IsAuto
                    ? CreateAutoAccessorBody(property, isSetter: true)
                    : declaration.Setter;
                var setter = new MethodSymbol(info, property.SetterName, TypeSymbol.Void, property.IsStatic)
                {
                    IsAccessor = true,
                    AccessorFor = property,
                    IsVirtual = property.IsVirtual,
                    IsOverride = property.IsOverride,
                    IsUserCode = !declaration.IsAuto,
                    // setter 的隐式参数 value。
                    Parameters = new[] { new ParameterSymbol("value", property.Type, declaration.Setter.Span) },
                    Body = body,
                    Span = declaration.Setter.Span,
                };
                property.Setter = setter;
                methods[setter.Name] = setter;
            }
        }
    }

    /// <summary>自动属性访问器体：get 返回后备字段，set 把 value 写入后备字段。</summary>
    private static BlockStatement CreateAutoAccessorBody(PropertySymbol property, bool isSetter)
    {
        var backing = property.BackingField!;
        var span = property.Span;
        Expression fieldAccess = property.IsStatic
            ? new IdentifierExpression { Name = backing.Name, Span = span }
            : new MemberAccessExpression
            {
                Target = new ThisExpression { Span = span },
                Member = backing.Name,
                Span = span,
            };

        Statement statement = isSetter
            ? new ExpressionStatement
            {
                Expression = new AssignmentExpression
                {
                    Target = fieldAccess,
                    Operator = AssignmentOperator.Assign,
                    Value = new IdentifierExpression { Name = "value", Span = span },
                    Span = span,
                },
                Span = span,
            }
            : new ReturnStatement { Value = fieldAccess, Span = span };

        return new BlockStatement { Statements = new[] { statement }, Span = span };
    }

    private static void SynthesizeInstanceInitializer(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        // 依次执行：字段初始化器、自动属性初始化器（按声明顺序），最后调用基类的 $init。
        var statements = new List<Statement>();
        var span = info.Span;

        foreach (var field in info.DeclaredInstanceFields)
        {
            Expression? initializer = null;
            string memberName;
            if (field.IsAutoPropertyBacking)
            {
                var property = info.Properties.FirstOrDefault(p => ReferenceEquals(p.BackingField, field));
                initializer = property?.Declaration?.Initializer;
                memberName = property?.Name ?? field.Name;
            }
            else
            {
                initializer = field.Declaration?.Initializer;
                memberName = field.Name;
            }

            if (initializer is null)
            {
                continue;
            }

            var target = new MemberAccessExpression
            {
                Target = new ThisExpression { Span = initializer.Span },
                Member = memberName,
                Span = initializer.Span,
            };
            statements.Add(new ExpressionStatement
            {
                Expression = new AssignmentExpression
                {
                    Target = target,
                    Operator = AssignmentOperator.Assign,
                    Value = initializer,
                    Span = initializer.Span,
                },
                Span = initializer.Span,
            });
        }

        var method = new MethodSymbol(info, MethodSymbol.InstanceInitializerName, TypeSymbol.Void, isStatic: false)
        {
            Body = new BlockStatement { Statements = statements, Span = span },
            IsUserCode = false,
            Span = span,
        };
        info.InstanceInitializer = method;
        methods[method.Name] = method;
    }

    private static void SynthesizeBaseConstructor(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        var baseType = info.BaseType;
        if (baseType is null)
        {
            return;
        }

        var baseCtor = baseType.FindConstructors().OrderBy(ctor => ctor.Parameters.Count).FirstOrDefault() ?? baseType.Constructor ?? BuiltInLibrary.FindBaseConstructor(baseType);
        if (baseCtor is null)
        {
            return;
        }

        // 转发时使用同名参数：子类必须以完全同名、同类型的参数书写构造函数。
        var arguments = baseCtor.Parameters
            .Select(p =>
            {
                Expression target = new IdentifierExpression { Name = p.Name, Span = info.Span };
                return p.IsByReference ? new ReferenceArgumentExpression { Target = target, PassingMode = p.PassingMode, Span = info.Span } : target;
            })
            .ToList();

        var span = info.Span;
        var body = new BlockStatement
        {
            Statements = new Statement[]
            {
                new ExpressionStatement
                {
                    Expression = new CallExpression
                    {
                        Callee = new BaseConstructorCallExpression { Span = span },
                        Arguments = arguments,
                        Span = span,
                    },
                    Span = span,
                },
            },
            Span = span,
        };

        var method = new MethodSymbol(info, MethodSymbol.BaseConstructorName, TypeSymbol.Void, isStatic: false)
        {
            Parameters = baseCtor.Parameters,
            Body = body,
            IsUserCode = false,
            Span = span,
        };
        info.BaseConstructor = method;
        methods[method.SignatureKey] = method;
    }

    private static void SynthesizeDefaultConstructor(ClassInfo info, Dictionary<string, MethodSymbol> methods)
    {
        if (methods.Values.Any(method => method.IsConstructor))
        {
            return;
        }

        var span = info.Span;
        var statements = new List<Statement>();

        // 默认构造函数：无参时先调用基类构造函数（若有），再执行本类实例初始化器。
        if (info.BaseConstructor is { } baseCtor && (baseCtor.Parameters.Count == 0 || baseCtor.ParamsParameter is not null && baseCtor.Parameters.Count == 1))
        {
            statements.Add(new ExpressionStatement
            {
                Expression = new CallExpression
                {
                    Callee = new BaseConstructorCallExpression { Span = span },
                    Arguments = Array.Empty<Expression>(),
                    Span = span,
                },
                Span = span,
            });
        }

        if (info.InstanceInitializer is { } initializer)
        {
            statements.Add(new ExpressionStatement
            {
                Expression = new CallExpression
                {
                    Callee = new IdentifierExpression { Name = MethodSymbol.InstanceInitializerName, Span = span },
                    Arguments = Array.Empty<Expression>(),
                    Span = span,
                },
                Span = span,
            });
        }

        var body = new BlockStatement { Statements = statements, Span = span };
        var method = new MethodSymbol(info, MethodSymbol.ConstructorName, TypeSymbol.Void, isStatic: false)
        {
            Parameters = Array.Empty<ParameterSymbol>(),
            Body = body,
            IsUserCode = false,
            Span = span,
        };
        info.Constructor = method;
        methods[method.SignatureKey] = method;
    }
}
