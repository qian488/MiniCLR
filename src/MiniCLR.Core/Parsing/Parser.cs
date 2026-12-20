using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;

namespace MiniCLR.Core.Parsing;

/// <summary>
/// 递归下降解析器（表达式部分使用 Pratt 解析）。
/// 错误恢复：语句级在分号、右花括号或语句关键字处同步；声明级在成员边界处同步。
/// </summary>
public sealed partial class Parser
{
    private static readonly (TokenKind Kind, BinaryOperator Op, int Precedence)[] BinaryOperators =
    {
        (TokenKind.QuestionQuestion, BinaryOperator.Coalesce, 1),
        (TokenKind.PipePipe, BinaryOperator.LogicalOr, 2),
        (TokenKind.AmpAmp, BinaryOperator.LogicalAnd, 3),
        (TokenKind.Pipe, BinaryOperator.BitwiseOr, 4),
        (TokenKind.Caret, BinaryOperator.BitwiseXor, 5),
        (TokenKind.Amp, BinaryOperator.BitwiseAnd, 6),
        (TokenKind.EqualEqual, BinaryOperator.Equal, 7),
        (TokenKind.BangEqual, BinaryOperator.NotEqual, 7),
        (TokenKind.Less, BinaryOperator.Less, 8),
        (TokenKind.LessEqual, BinaryOperator.LessEqual, 8),
        (TokenKind.Greater, BinaryOperator.Greater, 8),
        (TokenKind.GreaterEqual, BinaryOperator.GreaterEqual, 8),
        (TokenKind.LessLess, BinaryOperator.ShiftLeft, 9),
        (TokenKind.GreaterGreater, BinaryOperator.ShiftRight, 9),
        (TokenKind.Plus, BinaryOperator.Add, 10),
        (TokenKind.Minus, BinaryOperator.Subtract, 10),
        (TokenKind.Star, BinaryOperator.Multiply, 11),
        (TokenKind.Slash, BinaryOperator.Divide, 11),
        (TokenKind.Percent, BinaryOperator.Modulo, 11),
        (TokenKind.StarStar, BinaryOperator.Power, 12),
    };

    /// <summary>右结合的二元运算符：幂运算与空值合并。</summary>
    private static readonly HashSet<TokenKind> RightAssociative = new() { TokenKind.StarStar, TokenKind.QuestionQuestion };

    private readonly List<Token> _tokens;
    private readonly DiagnosticBag _diagnostics;
    private int _index;

    /// <summary>当前正在解析的类型名（用于识别构造函数声明）。</summary>
    private string _declaringTypeName = string.Empty;

    /// <summary>当前正在解析的类型是否为类。</summary>
    private bool _declaringTypeIsClass;

    private Parser(IReadOnlyList<Token> tokens, DiagnosticBag diagnostics)
    {
        // 使用可变列表：解析嵌套泛型实参（如 Box<Box<int>>）时需要拆分 ">>" 记号。
        _tokens = new List<Token>(tokens);
        _diagnostics = diagnostics;
    }

    /// <summary>解析整个编译单元（类型声明 + 顶层语句）。</summary>
    public static ProgramNode Parse(IReadOnlyList<Token> tokens, DiagnosticBag diagnostics)
    {
        var parser = new Parser(tokens, diagnostics);
        return parser.ParseProgram();
    }

    // =========================================================== token 访问 ===========================================================

    private Token Current => _tokens[Math.Min(_index, _tokens.Count - 1)];

    private Token Peek(int ahead = 1) => _tokens[Math.Min(_index + ahead, _tokens.Count - 1)];

    private bool Check(TokenKind kind) => Current.Kind == kind;

    private bool CheckAny(params TokenKind[] kinds) => kinds.Contains(Current.Kind);

    private Token Advance()
    {
        var token = Current;
        if (_index < _tokens.Count - 1)
        {
            _index++;
        }

        return token;
    }

    private bool Match(TokenKind kind)
    {
        if (!Check(kind))
        {
            return false;
        }

        Advance();
        return true;
    }

    private Token Expect(TokenKind kind, string what)
    {
        if (Check(kind))
        {
            return Advance();
        }

        Report(DiagnosticCodes.ExpectedToken, "应为 " + what + "，但遇到 " + Current.Describe() + "。", Current.Span);
        throw new ParseFailedException();
    }

    private void Report(string code, string message, SourceSpan span) =>
        _diagnostics.ReportError(code, message, span, CompilationStage.Parsing);

    /// <summary>消费一个 "&gt;"：遇到 "&gt;&gt;" 时拆成两个 "&gt;"（用于嵌套泛型实参）。</summary>
    private bool MatchGreater()
    {
        if (Check(TokenKind.Greater))
        {
            Advance();
            return true;
        }

        if (Check(TokenKind.GreaterGreater))
        {
            var token = Current;
            _tokens[_index] = token with { Kind = TokenKind.Greater, Text = ">" };
            _tokens.Insert(_index + 1, token with
            {
                Kind = TokenKind.Greater,
                Text = ">",
                Span = new SourceSpan(token.Span.Start + 1, 1, token.Span.Line, token.Span.Column + 1),
            });
            Advance();
            return true;
        }

        return false;
    }

    /// <summary>语句级错误恢复：跳过 token 直到遇见分号、右花括号、语句关键字或文件结束。</summary>
    private void SynchronizeStatement()
    {
        while (!Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.Semicolon))
            {
                Advance();
                return;
            }

            if (Check(TokenKind.RightBrace))
            {
                return;
            }

            if (CheckAny(
                TokenKind.KwIf, TokenKind.KwWhile, TokenKind.KwFor, TokenKind.KwForeach, TokenKind.KwReturn,
                TokenKind.KwBreak, TokenKind.KwContinue, TokenKind.KwThrow, TokenKind.KwTry, TokenKind.LeftBrace))
            {
                return;
            }

            Advance();
        }
    }

    /// <summary>成员级错误恢复：跳到分号，或跳过一对配对的成员体花括号。</summary>
    private void SynchronizeMember()
    {
        while (!Check(TokenKind.EndOfFile) && !Check(TokenKind.RightBrace))
        {
            if (Check(TokenKind.Semicolon))
            {
                Advance();
                return;
            }

            if (Check(TokenKind.LeftBrace))
            {
                SkipBalanced(TokenKind.LeftBrace, TokenKind.RightBrace);
                return;
            }

            Advance();
        }
    }

    private void SkipBalanced(TokenKind open, TokenKind close)
    {
        while (!Check(TokenKind.EndOfFile))
        {
            if (Check(open))
            {
                Advance();
                SkipBalanced(open, close);
            }
            else if (Check(close))
            {
                Advance();
                return;
            }
            else
            {
                Advance();
            }
        }
    }

    // =========================================================== 程序与类型 ===========================================================

    private ProgramNode ParseProgram()
    {
        var start = Current.Span;
        var types = new List<TypeDeclaration>();
        var statements = new List<Statement>();
        var topLevelFunctions = new List<MethodDeclaration>();
        var imports = new List<string>();

        while (!Check(TokenKind.EndOfFile))
        {
            var before = _index;
            if (Match(TokenKind.KwUsing))
            {
                try
                {
                    var name = Expect(TokenKind.Identifier, "命名空间名").Text;
                    while (Match(TokenKind.Dot)) name += "." + Expect(TokenKind.Identifier, "命名空间名").Text;
                    Expect(TokenKind.Semicolon, "分号");
                    if (!imports.Contains(name, StringComparer.Ordinal)) imports.Add(name);
                }
                catch (ParseFailedException)
                {
                    SynchronizeStatement();
                }
            }
            else if (Check(TokenKind.KwNamespace))
            {
                try
                {
                    ParseNamespace(types, null);
                }
                catch (ParseFailedException)
                {
                    SynchronizeTopLevel();
                }
            }
            else if (IsTypeDeclarationStart())
            {
                try
                {
                    types.Add(ParseTypeDeclaration());
                }
                catch (ParseFailedException)
                {
                    SynchronizeTopLevel();
                }
            }
            else
            {
                if (LooksLikeTopLevelFunction())
                {
                    try
                    {
                        topLevelFunctions.Add(ParseTopLevelFunction());
                    }
                    catch (ParseFailedException)
                    {
                        SynchronizeStatement();
                    }
                    continue;
                }

                try
                {
                    var statement = ParseStatement();
                    if (statement != null)
                    {
                        statements.Add(statement);
                    }
                }
                catch (ParseFailedException)
                {
                    SynchronizeStatement();
                }
            }

            if (_index == before)
            {
                // 解析器没有前进：强制推进一步，避免无限循环。
                Advance();
            }
        }

        if (topLevelFunctions.Count > 0)
        {
            types.Insert(0, new TypeDeclaration
            {
                Name = ProgramTypeNames.TopLevelFunctions,
                Members = topLevelFunctions,
                Span = topLevelFunctions[0].Span.To(topLevelFunctions[^1].Span),
            });
        }

        return new ProgramNode { Types = types, TopLevelStatements = statements, Imports = imports, Span = start.To(Current.Span) };
    }

    private void ParseNamespace(List<TypeDeclaration> types, string? parentNamespace)
    {
        Expect(TokenKind.KwNamespace, "namespace");
        var name = Expect(TokenKind.Identifier, "命名空间名").Text;
        while (Match(TokenKind.Dot))
        {
            name += "." + Expect(TokenKind.Identifier, "命名空间名").Text;
        }

        var fullName = parentNamespace is null ? name : parentNamespace + "." + name;
        Expect(TokenKind.LeftBrace, "左花括号");
        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.KwNamespace))
            {
                ParseNamespace(types, fullName);
            }
            else if (IsTypeDeclarationStart())
            {
                types.Add(ParseTypeDeclaration(fullName));
            }
            else
            {
                Report(DiagnosticCodes.ExpectedToken, "命名空间中应声明类型或子命名空间。", Current.Span);
                throw new ParseFailedException();
            }
        }

        Expect(TokenKind.RightBrace, "右花括号");
    }

    private MethodDeclaration ParseTopLevelFunction()
    {
        var start = Current.Span;
        var isAsync = Match(TokenKind.KwAsync);
        var returnsByReference = Match(TokenKind.KwRef);
        var returnType = ParseTypeReference();
        var name = Expect(TokenKind.Identifier, "顶层函数名");
        var typeParameters = ParseTypeParameters();
        var parameters = ParseParameters();
        var constraints = ParseGenericConstraints();
        var body = ParseBlock();
        return new MethodDeclaration
        {
            Name = name.Text,
            IsStatic = true,
            IsAsync = isAsync,
            ReturnsByReference = returnsByReference,
            ReturnType = returnType,
            TypeParameters = typeParameters,
            TypeConstraints = constraints,
            Parameters = parameters,
            Body = body,
            Span = start.To(body.Span),
        };
    }

    private void SynchronizeTopLevel()
    {
        while (!Check(TokenKind.EndOfFile))
        {
            if (IsTypeDeclarationStart())
            {
                return;
            }

            if (Check(TokenKind.RightBrace))
            {
                Advance();
                return;
            }

            Advance();
        }
    }

    private bool IsTypeDeclarationStart()
    {
        var i = 0;
        while (IsModifier(Peek(i).Kind))
        {
            i++;
        }

        return Peek(i).Kind is TokenKind.KwClass or TokenKind.KwInterface or TokenKind.KwEnum or TokenKind.KwDelegate or TokenKind.KwStruct;
    }

    private static bool IsModifier(TokenKind kind) =>
        kind is TokenKind.KwPublic or TokenKind.KwPrivate or TokenKind.KwProtected or TokenKind.KwStatic;

    private MemberVisibility ParseVisibility(bool allowProtected, out bool isStatic)
    {
        var visibility = MemberVisibility.Default;
        isStatic = false;
        while (IsModifier(Current.Kind))
        {
            var token = Advance();
            if (token.Kind == TokenKind.KwStatic)
            {
                if (isStatic)
                {
                    Report(DiagnosticCodes.DuplicateModifier, "重复的 static 修饰符。", token.Span);
                }

                isStatic = true;
                continue;
            }

            if (visibility != MemberVisibility.Default)
            {
                Report(DiagnosticCodes.DuplicateModifier, "重复或冲突的可见性修饰符。", token.Span);
            }

            switch (token.Kind)
            {
                case TokenKind.KwPublic:
                    visibility = MemberVisibility.Public;
                    break;
                case TokenKind.KwPrivate:
                    visibility = MemberVisibility.Private;
                    break;
                case TokenKind.KwProtected when allowProtected:
                    visibility = MemberVisibility.Protected;
                    break;
                case TokenKind.KwProtected:
                    Report(DiagnosticCodes.DuplicateModifier, "该位置不允许使用 protected 修饰符。", token.Span);
                    visibility = MemberVisibility.Public;
                    break;
            }
        }

        return visibility;
    }

    private TypeDeclaration ParseTypeDeclaration(string? namespaceName = null)
    {
        var start = Current.Span;
        var visibility = ParseVisibility(allowProtected: false, out _);
        if (Match(TokenKind.KwEnum))
        {
            return ParseEnumDeclaration(start, visibility, namespaceName);
        }
        if (Match(TokenKind.KwDelegate))
        {
            return ParseDelegateDeclaration(start, visibility, namespaceName);
        }
        var isInterface = false;
        var isStruct = Match(TokenKind.KwStruct);
        if (!isStruct && Match(TokenKind.KwInterface))
        {
            isInterface = true;
        }
        else if (!isStruct && !Match(TokenKind.KwClass))
        {
            Report(DiagnosticCodes.ExpectedToken, "应为 class 或 interface。", Current.Span);
            throw new ParseFailedException();
        }

        var nameToken = Expect(TokenKind.Identifier, "类型名");
        _declaringTypeName = nameToken.Text;
        _declaringTypeIsClass = !isInterface;

        var variances = isInterface ? new List<TypeParameterVariance>() : null;
        var typeParameters = ParseTypeParameters(variances);

        TypeReference? baseClass = null;
        var interfaces = new List<TypeReference>();

        if (isInterface)
        {
            if (Match(TokenKind.KwExtends) || Match(TokenKind.KwImplements))
            {
                interfaces.Add(ParseTypeReference());
                while (Match(TokenKind.Comma))
                {
                    interfaces.Add(ParseTypeReference());
                }
            }
        }
        else
        {
            if (Match(TokenKind.KwExtends))
            {
                baseClass = ParseTypeReference();
            }

            if (Match(TokenKind.KwImplements))
            {
                interfaces.Add(ParseTypeReference());
                while (Match(TokenKind.Comma))
                {
                    interfaces.Add(ParseTypeReference());
                }
            }
        }

        var typeConstraints = ParseGenericConstraints();
        Expect(TokenKind.LeftBrace, "左花括号");
        var members = new List<MemberDeclaration>();
        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            var before = _index;
            try
            {
                var member = ParseMember(isInterface);
                if (member != null)
                {
                    members.Add(member);
                }
            }
            catch (ParseFailedException)
            {
                SynchronizeMember();
            }

            if (_index == before)
            {
                Advance();
            }
        }

        var end = Current.Span;
        Match(TokenKind.RightBrace);
        return new TypeDeclaration
        {
            Name = namespaceName is null ? nameToken.Text : namespaceName + "." + nameToken.Text,
            Namespace = namespaceName,
            Visibility = visibility,
            IsInterface = isInterface,
            IsStruct = isStruct,
            TypeParameters = typeParameters,
            TypeParameterVariances = variances is null ? Array.Empty<TypeParameterVariance>() : variances,
            TypeConstraints = typeConstraints,
            BaseClass = baseClass,
            Interfaces = interfaces,
            Members = members,
            Span = start.To(end),
        };
    }

    private TypeDeclaration ParseDelegateDeclaration(SourceSpan start, MemberVisibility visibility, string? namespaceName)
    {
        var returnsByReference = Match(TokenKind.KwRef);
        var returnType = ParseTypeReference();
        var name = Expect(TokenKind.Identifier, "委托类型名");
        var variances = new List<TypeParameterVariance>();
        var typeParameters = ParseTypeParameters(variances);
        var parameters = ParseParameters();
        var typeConstraints = ParseGenericConstraints();
        var end = Expect(TokenKind.Semicolon, "分号");
        var span = start.To(end.Span);
        return new TypeDeclaration
        {
            Name = namespaceName is null ? name.Text : namespaceName + "." + name.Text,
            Namespace = namespaceName,
            Visibility = visibility,
            TypeParameters = typeParameters,
            TypeParameterVariances = variances,
            TypeConstraints = typeConstraints,
            DelegateSignature = new MethodDeclaration
            {
                Name = name.Text,
                ReturnsByReference = returnsByReference,
                ReturnType = returnType,
                Parameters = parameters,
                Span = span,
            },
            Span = span,
        };
    }

    private TypeDeclaration ParseEnumDeclaration(SourceSpan start, MemberVisibility visibility, string? namespaceName)
    {
        var name = Expect(TokenKind.Identifier, "枚举名");
        if (Match(TokenKind.Colon)) Expect(TokenKind.KwInt, "枚举基础类型 int");
        Expect(TokenKind.LeftBrace, "左花括号");
        var members = new List<EnumMemberDeclaration>();
        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            var member = Expect(TokenKind.Identifier, "枚举成员名");
            var value = Match(TokenKind.Equal) ? ParseExpression() : null;
            members.Add(new EnumMemberDeclaration { Name = member.Text, Value = value, Span = member.Span.To(value?.Span ?? member.Span) });
            if (!Match(TokenKind.Comma)) break;
        }

        var end = Expect(TokenKind.RightBrace, "右花括号");
        Match(TokenKind.Semicolon);
        return new TypeDeclaration
        {
            Name = namespaceName is null ? name.Text : namespaceName + "." + name.Text,
            Namespace = namespaceName,
            Visibility = visibility,
            IsEnum = true,
            EnumMembers = members,
            Span = start.To(end.Span),
        };
    }

    private MemberDeclaration? ParseMember(bool inInterface)
    {
        var start = Current.Span;
        var visibility = ParseVisibility(allowProtected: !inInterface, out var isStaticMember);
        var isVirtual = false;
        var isOverride = false;
        while (CheckAny(TokenKind.KwVirtual, TokenKind.KwOverride))
        {
            var token = Advance();
            if (token.Kind == TokenKind.KwVirtual)
            {
                if (isVirtual)
                {
                    Report(DiagnosticCodes.DuplicateModifier, "重复的 virtual 修饰符。", token.Span);
                }

                isVirtual = true;
            }
            else
            {
                if (isOverride)
                {
                    Report(DiagnosticCodes.DuplicateModifier, "重复的 override 修饰符。", token.Span);
                }

                isOverride = true;
            }
        }

        if (isVirtual && isOverride)
        {
            Report(DiagnosticCodes.DuplicateModifier, "virtual 与 override 不能同时使用。", start);
        }

        var isAsync = Match(TokenKind.KwAsync);
        var isConst = Match(TokenKind.KwConst);
        if (isConst && inInterface)
        {
            Report(DiagnosticCodes.DuplicateModifier, "接口中不能声明 const 成员。", start);
        }

        // 构造函数：`ClassName(...) { ... }`，没有返回类型。把它解析成返回 void 的 MethodDeclaration，
        // 语义分析阶段再按「名字 == 类型名」识别为构造函数。
        if (!inInterface && _declaringTypeIsClass && Check(TokenKind.Identifier) && Peek().Kind == TokenKind.LeftParen && Current.Text == _declaringTypeName)
        {
            var ctorName = Advance();
            var ctorParameters = ParseParameters();

            Expression? initializerTarget = null;
            IReadOnlyList<Expression> initializerArguments = Array.Empty<Expression>();
            if (Match(TokenKind.Colon))
            {
                if (Match(TokenKind.KwBase))
                {
                    initializerTarget = new BaseConstructorCallExpression { Span = start };
                }
                else if (Match(TokenKind.KwThis))
                {
                    initializerTarget = new ThisConstructorCallExpression { Span = start };
                }
                else
                {
                    Report(DiagnosticCodes.UnexpectedToken, "构造函数初始化器应为 base(...) 或 this(...)。", Current.Span);
                    throw new ParseFailedException();
                }
                initializerArguments = ParseArguments();
            }

            BlockStatement? ctorBody = null;
            if (Check(TokenKind.LeftBrace))
            {
                ctorBody = ParseBlock();
            }
            else
            {
                Report(DiagnosticCodes.ExpectedToken, "构造函数必须有方法体。", Current.Span);
                throw new ParseFailedException();
            }

            var ctorStatements = new List<Statement>();
            if (initializerTarget is not null)
            {
                ctorStatements.Add(new ExpressionStatement
                {
                    Expression = new CallExpression
                    {
                        Callee = initializerTarget,
                        Arguments = initializerArguments,
                        Span = start,
                    },
                    Span = start,
                });
            }

            if (ctorBody is not null)
            {
                ctorStatements.AddRange(ctorBody.Statements);
            }

            ctorBody = new BlockStatement { Statements = ctorStatements, Span = start.To(Current.Span) };

            return new MethodDeclaration
            {
                Name = ctorName.Text,
                IsAsync = isAsync,
                Visibility = visibility,
                ReturnType = new TypeReference { BuiltIn = BuiltInType.Void, Span = start },
                Parameters = ctorParameters,
                Body = ctorBody,
                Span = start.To(Current.Span),
            };
        }

        var returnsByReference = Match(TokenKind.KwRef);
        var type = ParseTypeReference();

        if (Check(TokenKind.Identifier) &&
            (Peek().Kind == TokenKind.LeftParen || Peek().Kind == TokenKind.Less))
        {
            var nameToken = Advance();
            var methodTypeParameters = ParseTypeParameters();
            var parameters = ParseParameters();
            var methodConstraints = ParseGenericConstraints();
            BlockStatement? body = null;
            if (inInterface)
            {
                Match(TokenKind.Semicolon);
            }
            else if (Check(TokenKind.LeftBrace))
            {
                body = ParseBlock();
            }
            else
            {
                Report(DiagnosticCodes.ExpectedToken, "类中的方法必须有方法体。", Current.Span);
                throw new ParseFailedException();
            }

            return new MethodDeclaration
            {
                Name = nameToken.Text,
                IsAsync = isAsync,
                ReturnsByReference = returnsByReference,
                Visibility = visibility,
                IsStatic = isStaticMember,
                IsVirtual = isVirtual,
                IsOverride = isOverride,
                ReturnType = type,
                TypeParameters = methodTypeParameters,
                TypeConstraints = methodConstraints,
                Parameters = parameters,
                Body = body,
                Span = start.To(Current.Span),
            };
        }

        if (!Check(TokenKind.Identifier))
        {
            Report(DiagnosticCodes.UnexpectedToken, "无法解析的成员声明：遇到 " + Current.Describe() + "。", Current.Span);
            throw new ParseFailedException();
        }

        var memberName = Advance();
        if (returnsByReference)
        {
            Report(DiagnosticCodes.UnexpectedToken, "此处的 ref 只能修饰方法返回值。", start);
        }
        if (isAsync)
        {
            Report(DiagnosticCodes.UnexpectedToken, "async 只能修饰有方法体的方法。", start);
        }

        if (Check(TokenKind.LeftBrace))
        {
            return ParseProperty(start, memberName.Text, type, visibility, isConst, isVirtual, isOverride, isStaticMember);
        }

        Expression? initializer = null;
        if (Match(TokenKind.Equal))
        {
            initializer = ParseExpression();
        }

        var end = Expect(TokenKind.Semicolon, "分号");
        return new FieldDeclaration
        {
            Name = memberName.Text,
            Visibility = visibility,
            IsStatic = isStaticMember,
            Type = type,
            Initializer = initializer,
            IsConst = isConst,
            Span = start.To(end.Span),
        };
    }

    private PropertyDeclaration ParseProperty(
        SourceSpan start,
        string name,
        TypeReference type,
        MemberVisibility visibility,
        bool isConst,
        bool isVirtual,
        bool isOverride,
        bool isStaticMember)
    {
        if (isConst)
        {
            Report(DiagnosticCodes.DuplicateModifier, "属性不能声明为 const。", start);
        }

        Expect(TokenKind.LeftBrace, "左花括号");
        BlockStatement? getter = null;
        BlockStatement? setter = null;
        var isAuto = false;
        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            var accessorStart = Current.Span;
            if (!Check(TokenKind.Identifier) || (Current.Text != "get" && Current.Text != "set"))
            {
                Report(DiagnosticCodes.UnexpectedToken, "属性访问器只能是 get 或 set。", Current.Span);
                throw new ParseFailedException();
            }

            var accessorName = Advance();
            var isGet = accessorName.Text == "get";
            BlockStatement body;
            if (Check(TokenKind.LeftBrace))
            {
                body = ParseBlock();
            }
            else
            {
                isAuto = true;
                Expect(TokenKind.Semicolon, "分号");
                body = new BlockStatement { Span = accessorStart };
            }

            if (isGet)
            {
                if (getter != null)
                {
                    Report(DiagnosticCodes.DuplicateDeclaration, "重复定义了 get 访问器。", accessorStart);
                }

                getter = body;
            }
            else
            {
                if (setter != null)
                {
                    Report(DiagnosticCodes.DuplicateDeclaration, "重复定义了 set 访问器。", accessorStart);
                }

                setter = body;
            }
        }

        var end = Current.Span;
        Match(TokenKind.RightBrace);

        Expression? initializer = null;
        if (Match(TokenKind.Equal))
        {
            initializer = ParseExpression();
            end = Expect(TokenKind.Semicolon, "分号").Span;
        }

        if (getter == null && setter == null)
        {
            Report(DiagnosticCodes.UnexpectedToken, "属性至少需要一个 get 或 set 访问器。", start);
        }

        return new PropertyDeclaration
        {
            Name = name,
            Visibility = visibility,
            IsStatic = isStaticMember,
            IsVirtual = isVirtual,
            IsOverride = isOverride,
            Type = type,
            Getter = getter,
            Setter = setter,
            IsAuto = isAuto,
            Initializer = initializer,
            Span = start.To(end),
        };
    }

    private IReadOnlyList<ParameterDeclaration> ParseParameters()
    {
        Expect(TokenKind.LeftParen, "左圆括号");
        var parameters = new List<ParameterDeclaration>();
        if (!Check(TokenKind.RightParen))
        {
            do
            {
                var start = Current.Span;
                var isParams = Match(TokenKind.KwParams);
                var passingMode = ParsePassingMode();
                var type = ParseTypeReference();
                var nameToken = Expect(TokenKind.Identifier, "参数名");
                parameters.Add(new ParameterDeclaration { Name = nameToken.Text, Type = type, IsParams = isParams,
                    PassingMode = passingMode, Span = start.To(nameToken.Span) });
            }
            while (Match(TokenKind.Comma));
        }

        Expect(TokenKind.RightParen, "右圆括号");
        return parameters;
    }

    private IReadOnlyList<GenericConstraint> ParseGenericConstraints()
    {
        var result = new List<GenericConstraint>();
        while (Check(TokenKind.Identifier) && Current.Text == "where")
        {
            Advance();
            var parameter = Expect(TokenKind.Identifier, "类型参数名");
            Expect(TokenKind.Colon, "冒号");
            do
            {
                var start = Current.Span;
                GenericConstraintKind kind;
                TypeReference? requiredType = null;
                if (Match(TokenKind.KwClass)) kind = GenericConstraintKind.ReferenceType;
                else if (Match(TokenKind.KwStruct))
                {
                    kind = GenericConstraintKind.ValueType;
                }
                else if (Match(TokenKind.KwNew))
                {
                    Expect(TokenKind.LeftParen, "左圆括号");
                    Expect(TokenKind.RightParen, "右圆括号");
                    kind = GenericConstraintKind.Constructor;
                }
                else
                {
                    requiredType = ParseTypeReference();
                    kind = GenericConstraintKind.BaseType;
                }

                result.Add(new GenericConstraint { ParameterName = parameter.Text, Kind = kind, RequiredType = requiredType, Span = start });
            }
            while (Match(TokenKind.Comma));
        }

        return result;
    }

    private TypeReference ParseTypeReference()
    {
        var start = Current.Span;
        BuiltInType? builtIn = Current.Kind switch
        {
            TokenKind.KwInt => BuiltInType.Int,
            TokenKind.KwFloat => BuiltInType.Float,
            TokenKind.KwBool => BuiltInType.Bool,
            TokenKind.KwString => BuiltInType.String,
            TokenKind.KwChar => BuiltInType.Char,
            TokenKind.KwVoid => BuiltInType.Void,
            _ => null,
        };

        TypeReference result;
        if (builtIn != null)
        {
            Advance();
            result = new TypeReference { BuiltIn = builtIn, Span = start };
        }
        else if (Check(TokenKind.Identifier))
        {
            var nameToken = Advance();
            var qualifiedName = nameToken.Text;
            while (Match(TokenKind.Dot))
            {
                qualifiedName += "." + Expect(TokenKind.Identifier, "类型名").Text;
            }

            if (Check(TokenKind.Less))
            {
                // 泛型实参：Box<int> / Pair<int, string> / Box<Box<int>>
                var typeArguments = ParseTypeArguments();
                result = new TypeReference { Name = qualifiedName, TypeArguments = typeArguments, Span = start.To(Current.Span) };
            }
            else
            {
                result = new TypeReference { Name = qualifiedName, Span = start.To(Current.Span) };
            }
        }
        else
        {
            Report(DiagnosticCodes.ExpectedToken, "应为类型名，但遇到 " + Current.Describe() + "。", Current.Span);
            throw new ParseFailedException();
        }

        if (Check(TokenKind.LeftBracket) && Peek().Kind == TokenKind.RightBracket)
        {
            Advance();
            var end = Advance();
            result = result with { IsArray = true, Span = start.To(end.Span) };
        }

        return result;
    }

    /// <summary>解析泛型实参列表 <c>&lt;T1, T2&gt;</c>（当前记号必须是 '&lt;'）。</summary>
    private IReadOnlyList<TypeReference> ParseTypeArguments()
    {
        var args = new List<TypeReference>();
        Advance(); // '<'
        do
        {
            args.Add(ParseTypeReference());
        }
        while (Match(TokenKind.Comma));

        if (!MatchGreater())
        {
            Report(DiagnosticCodes.ExpectedToken, "应为 '>' 结束泛型实参列表，但遇到 " + Current.Describe() + "。", Current.Span);
            throw new ParseFailedException();
        }

        return args;
    }

    // =========================================================== 语句 ===========================================================

    private BlockStatement ParseBlock()
    {
        var start = Current.Span;
        Expect(TokenKind.LeftBrace, "左花括号");
        var statements = new List<Statement>();
        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            var before = _index;
            try
            {
                var statement = ParseStatement();
                if (statement != null)
                {
                    statements.Add(statement);
                }
            }
            catch (ParseFailedException)
            {
                SynchronizeStatement();
            }

            if (_index == before)
            {
                Advance();
            }
        }

        var end = Current.Span;
        Match(TokenKind.RightBrace);
        return new BlockStatement { Statements = statements, Span = start.To(end) };
    }

    private Statement? ParseStatement()
    {
        var start = Current.Span;
        switch (Current.Kind)
        {
            case TokenKind.LeftBrace:
                return ParseBlock();
            case TokenKind.Semicolon:
                Advance();
                return new EmptyStatement { Span = start };
            case TokenKind.KwIf:
                return ParseIf();
            case TokenKind.KwSwitch:
                return ParseSwitch();
            case TokenKind.KwWhile:
                return ParseWhile();
            case TokenKind.KwFor:
                return ParseFor();
            case TokenKind.KwForeach:
                return ParseForeach();
            case TokenKind.KwReturn:
                return ParseReturn();
            case TokenKind.KwBreak:
                Advance();
                Expect(TokenKind.Semicolon, "分号");
                return new BreakStatement { Span = start };
            case TokenKind.KwContinue:
                Advance();
                Expect(TokenKind.Semicolon, "分号");
                return new ContinueStatement { Span = start };
            case TokenKind.KwThrow:
                Advance();
                var thrown = ParseExpression();
                var throwEnd = Expect(TokenKind.Semicolon, "分号");
                return new ThrowStatement { Value = thrown, Span = start.To(throwEnd.Span) };
            case TokenKind.KwTry:
                return ParseTry();
        }

        if (LooksLikeDeclaration())
        {
            return ParseDeclarationStatement();
        }

        var expression = ParseExpression();
        var end = Expect(TokenKind.Semicolon, "分号");
        return new ExpressionStatement { Expression = expression, Span = start.To(end.Span) };
    }

    /// <summary>
    /// 是否为「顶层函数声明」的形态：`类型名 名称 ( ... )`。
    /// 可包含数组或限定名称的返回类型，以及方法级类型参数。
    /// </summary>
    private bool LooksLikeTopLevelFunction()
    {
        if (Check(TokenKind.KwAsync)) return true;
        var typeOffset = Check(TokenKind.KwRef) ? 1 : 0;
        var kind = Peek(typeOffset).Kind;
        var isTypeKeyword = kind is TokenKind.KwInt or TokenKind.KwFloat or TokenKind.KwBool or TokenKind.KwString or TokenKind.KwChar or TokenKind.KwVoid;
        if (!isTypeKeyword && kind != TokenKind.Identifier)
        {
            return false;
        }

        var offset = typeOffset + 1;
        while (Peek(offset).Kind == TokenKind.Dot && Peek(offset + 1).Kind == TokenKind.Identifier)
        {
            offset += 2;
        }

        if (Peek(offset).Kind == TokenKind.Less)
        {
            if (!SkipTypeArgumentList(ref offset)) return false;
        }

        if (Peek(offset).Kind == TokenKind.LeftBracket && Peek(offset + 1).Kind == TokenKind.RightBracket)
        {
            offset += 2;
        }

        if (Peek(offset).Kind != TokenKind.Identifier) return false;
        offset++;
        if (Peek(offset).Kind == TokenKind.Less && !SkipTypeArgumentList(ref offset)) return false;
        return Peek(offset).Kind == TokenKind.LeftParen;
    }

    private bool SkipTypeArgumentList(ref int offset)
    {
        var depth = 0;
        do
        {
            var kind = Peek(offset++).Kind;
            if (kind == TokenKind.Less) depth++;
            else if (kind == TokenKind.Greater) depth--;
            else if (kind == TokenKind.GreaterGreater) depth -= 2;
            else if (kind is TokenKind.EndOfFile or TokenKind.Semicolon or TokenKind.LeftBrace or TokenKind.RightBrace) return false;
        }
        while (depth > 0);

        return depth == 0;
    }

    private bool LooksLikeDeclaration()
    {
        var kind = Current.Kind;

        // const 声明：const int N = 3;
        if (kind is TokenKind.KwConst or TokenKind.KwRef)
        {
            return true;
        }

        var isTypeKeyword = kind is TokenKind.KwInt or TokenKind.KwFloat or TokenKind.KwBool or TokenKind.KwString or TokenKind.KwChar;
        if (!isTypeKeyword && kind != TokenKind.Identifier)
        {
            return false;
        }

        if (kind == TokenKind.Identifier && Peek().Kind == TokenKind.Dot)
        {
            var offset = 1;
            while (Peek(offset).Kind == TokenKind.Dot && Peek(offset + 1).Kind == TokenKind.Identifier)
            {
                offset += 2;
            }

            if (Peek(offset).Kind == TokenKind.Less && !SkipTypeArgumentList(ref offset)) return false;

            if (Peek(offset).Kind == TokenKind.LeftBracket && Peek(offset + 1).Kind == TokenKind.RightBracket)
            {
                offset += 2;
            }

            return Peek(offset).Kind == TokenKind.Identifier;
        }

        // 数组类型声明：`int[] a = ...`，类型名后跟 `[` `]`，再跟变量名。
        if (Peek().Kind == TokenKind.LeftBracket && Peek(2).Kind == TokenKind.RightBracket)
        {
            return Peek(3).Kind == TokenKind.Identifier;
        }

        // 泛型类型声明：`Box<int> a = ...`
        if (kind == TokenKind.Identifier && Peek().Kind == TokenKind.Less)
        {
            return LooksLikeGenericDeclaration();
        }

        return Peek().Kind == TokenKind.Identifier;
    }

    /// <summary>前瞻判断当前位置是否为一个泛型类型的变量声明（如 <c>Box&lt;int&gt; a = ...;</c>）。</summary>
    private bool LooksLikeGenericDeclaration()
    {
        var i = _index + 1;
        if (i >= _tokens.Count || _tokens[i].Kind != TokenKind.Less)
        {
            return false;
        }

        var depth = 0;
        while (i < _tokens.Count)
        {
            var kind = _tokens[i].Kind;
            if (kind == TokenKind.Less)
            {
                depth++;
            }
            else if (kind == TokenKind.Greater)
            {
                depth--;
            }
            else if (kind == TokenKind.GreaterGreater)
            {
                depth -= 2;
            }
            else if (kind == TokenKind.EndOfFile)
            {
                return false;
            }

            i++;
            if (depth <= 0)
            {
                break;
            }
        }

        if (depth != 0 || i >= _tokens.Count)
        {
            return false;
        }

        if (_tokens[i].Kind == TokenKind.LeftBracket && i + 1 < _tokens.Count && _tokens[i + 1].Kind == TokenKind.RightBracket)
        {
            i += 2;
        }

        if (i >= _tokens.Count || _tokens[i].Kind != TokenKind.Identifier)
        {
            return false;
        }

        i++;
        return i < _tokens.Count && _tokens[i].Kind is TokenKind.Equal or TokenKind.Semicolon;
    }

    private Statement ParseDeclarationStatement()
    {
        var start = Current.Span;
        var isConst = Match(TokenKind.KwConst);
        var isReference = Match(TokenKind.KwRef);
        var type = ParseTypeReference();
        var nameToken = Expect(TokenKind.Identifier, "变量名");
        Expression? initializer = null;
        var hasReferenceInitializer = false;
        if (Match(TokenKind.Equal))
        {
            hasReferenceInitializer = Match(TokenKind.KwRef);
            initializer = ParseExpression();
        }

        var end = Expect(TokenKind.Semicolon, "分号");
        return new VariableDeclarationStatement
        {
            Name = nameToken.Text,
            Type = type,
            IsConst = isConst,
            IsReference = isReference,
            HasReferenceInitializer = hasReferenceInitializer,
            Initializer = initializer,
            Span = start.To(end.Span),
        };
    }

    private Statement ParseIf()
    {
        var start = Current.Span;
        Advance();
        Expect(TokenKind.LeftParen, "左圆括号");
        var condition = ParseExpression();
        Expect(TokenKind.RightParen, "右圆括号");
        var then = ParseStatement() ?? new EmptyStatement { Span = Current.Span };
        Statement? otherwise = null;
        if (Match(TokenKind.KwElse))
        {
            otherwise = ParseStatement() ?? new EmptyStatement { Span = Current.Span };
        }

        return new IfStatement { Condition = condition, Then = then, Else = otherwise, Span = start.To(Current.Span) };
    }

    private Statement ParseSwitch()
    {
        var start = Current.Span;
        Advance();
        Expect(TokenKind.LeftParen, "左圆括号");
        var value = ParseExpression();
        Expect(TokenKind.RightParen, "右圆括号");
        Expect(TokenKind.LeftBrace, "左花括号");

        var sections = new List<SwitchSection>();
        var pendingLabels = new List<Expression>();
        var pendingDefault = false;
        var pendingStart = start;

        while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
        {
            var sectionStart = Current.Span;
            if (Match(TokenKind.KwCase))
            {
                if (pendingLabels.Count == 0 && !pendingDefault)
                {
                    pendingStart = sectionStart;
                }

                pendingLabels.Add(ParseExpression());
                Expect(TokenKind.Colon, "冒号");
                continue;
            }

            if (Match(TokenKind.KwDefault))
            {
                if (pendingLabels.Count == 0 && !pendingDefault)
                {
                    pendingStart = sectionStart;
                }

                pendingDefault = true;
                Expect(TokenKind.Colon, "冒号");
                continue;
            }

            var statements = new List<Statement>();
            while (!Check(TokenKind.KwCase) && !Check(TokenKind.KwDefault) && !Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
            {
                var before = _index;
                try
                {
                    var statement = ParseStatement();
                    if (statement != null)
                    {
                        statements.Add(statement);
                    }
                }
                catch (ParseFailedException)
                {
                    SynchronizeStatement();
                }

                if (_index == before)
                {
                    Advance();
                }
            }

            if (pendingLabels.Count > 0 || pendingDefault)
            {
                sections.Add(new SwitchSection
                {
                    Labels = pendingLabels,
                    IsDefault = pendingDefault,
                    Statements = statements,
                    Span = pendingStart.To(Current.Span),
                });
                pendingLabels = new List<Expression>();
                pendingDefault = false;
            }
            else if (statements.Count > 0)
            {
                Report(DiagnosticCodes.ExpectedToken, "switch 体中的语句必须写在 case 或 default 标签之后。", statements[0].Span);
            }
        }

        if (pendingLabels.Count > 0 || pendingDefault)
        {
            sections.Add(new SwitchSection
            {
                Labels = pendingLabels,
                IsDefault = pendingDefault,
                Statements = Array.Empty<Statement>(),
                Span = pendingStart.To(Current.Span),
            });
        }

        var close = Expect(TokenKind.RightBrace, "右花括号");
        return new SwitchStatement { Value = value, Sections = sections, Span = start.To(close.Span) };
    }

    private Statement ParseWhile()
    {
        var start = Current.Span;
        Advance();
        Expect(TokenKind.LeftParen, "左圆括号");
        var condition = ParseExpression();
        Expect(TokenKind.RightParen, "右圆括号");
        var body = ParseStatement() ?? new EmptyStatement { Span = Current.Span };
        return new WhileStatement { Condition = condition, Body = body, Span = start.To(Current.Span) };
    }

    private Statement ParseFor()
    {
        var start = Current.Span;
        Advance();
        Expect(TokenKind.LeftParen, "左圆括号");
        Statement? initializer = null;
        if (Check(TokenKind.Semicolon))
        {
            Advance();
        }
        else if (LooksLikeDeclaration())
        {
            initializer = ParseDeclarationStatement();
        }
        else
        {
            var exprStart = Current.Span;
            var expr = ParseExpression();
            var end = Expect(TokenKind.Semicolon, "分号");
            initializer = new ExpressionStatement { Expression = expr, Span = exprStart.To(end.Span) };
        }

        Expression? condition = null;
        if (!Check(TokenKind.Semicolon))
        {
            condition = ParseExpression();
        }

        Expect(TokenKind.Semicolon, "分号");

        Expression? increment = null;
        if (!Check(TokenKind.RightParen))
        {
            increment = ParseExpression();
        }

        Expect(TokenKind.RightParen, "右圆括号");
        var body = ParseStatement() ?? new EmptyStatement { Span = Current.Span };
        return new ForStatement
        {
            Initializer = initializer,
            Condition = condition,
            Increment = increment,
            Body = body,
            Span = start.To(Current.Span),
        };
    }

    private Statement ParseForeach()
    {
        var start = Current.Span;
        Advance();
        Expect(TokenKind.LeftParen, "左圆括号");
        var type = ParseTypeReference();
        var nameToken = Expect(TokenKind.Identifier, "迭代变量名");
        Expect(TokenKind.KwIn, "in");
        var iterable = ParseExpression();
        Expect(TokenKind.RightParen, "右圆括号");
        var body = ParseStatement() ?? new EmptyStatement { Span = Current.Span };
        return new ForeachStatement
        {
            ElementType = type,
            Variable = nameToken.Text,
            Iterable = iterable,
            Body = body,
            Span = start.To(Current.Span),
        };
    }

    private Statement ParseReturn()
    {
        var start = Current.Span;
        Advance();
        var isReference = Match(TokenKind.KwRef);
        Expression? value = null;
        if (!Check(TokenKind.Semicolon))
        {
            value = ParseExpression();
        }

        var end = Expect(TokenKind.Semicolon, "分号");
        return new ReturnStatement { Value = value, IsReferenceReturn = isReference, Span = start.To(end.Span) };
    }

    private Statement ParseTry()
    {
        var start = Current.Span;
        Advance();
        var tryBlock = ParseBlock();
        string? catchVariable = null;
        BlockStatement? catchBlock = null;
        BlockStatement? finallyBlock = null;

        if (Check(TokenKind.KwCatch))
        {
            Advance();
            if (Match(TokenKind.LeftParen))
            {
                Expect(TokenKind.Identifier, "exception");
                if (Check(TokenKind.Identifier))
                {
                    catchVariable = Advance().Text;
                }

                Expect(TokenKind.RightParen, "右圆括号");
            }

            catchBlock = ParseBlock();
        }

        if (Check(TokenKind.KwFinally))
        {
            Advance();
            finallyBlock = ParseBlock();
        }

        if (catchBlock == null && finallyBlock == null)
        {
            Report(DiagnosticCodes.ExpectedToken, "try 语句必须至少包含一个 catch 或 finally 块。", start);
        }

        return new TryStatement
        {
            TryBlock = tryBlock,
            CatchVariable = catchVariable,
            CatchBlock = catchBlock,
            FinallyBlock = finallyBlock,
            Span = start.To(Current.Span),
        };
    }

    // =========================================================== 表达式（Pratt） ===========================================================

    private Expression ParseExpression()
    {
        if (LooksLikeLambda()) return ParseLambda();
        if (IsQueryStart()) return ParseQuery();
        var left = ParseTernary();
        var assignment = Current.Kind switch
        {
            TokenKind.Equal => AssignmentOperator.Assign,
            TokenKind.PlusEqual => AssignmentOperator.AddAssign,
            TokenKind.MinusEqual => AssignmentOperator.SubtractAssign,
            TokenKind.StarEqual => AssignmentOperator.MultiplyAssign,
            TokenKind.SlashEqual => AssignmentOperator.DivideAssign,
            TokenKind.PercentEqual => AssignmentOperator.ModuloAssign,
            TokenKind.AmpEqual => AssignmentOperator.AndAssign,
            TokenKind.PipeEqual => AssignmentOperator.OrAssign,
            TokenKind.CaretEqual => AssignmentOperator.XorAssign,
            _ => (AssignmentOperator?)null,
        };

        if (assignment == null)
        {
            return left;
        }

        Advance();
        var isReferenceAssignment = Match(TokenKind.KwRef);
        var right = ParseExpression();
        if (left is not (IdentifierExpression or MemberAccessExpression or IndexExpression or CallExpression))
        {
            Report(DiagnosticCodes.InvalidAssignmentTarget, "赋值目标必须是变量、字段或数组元素。", left.Span);
        }

        return new AssignmentExpression
        {
            Target = left,
            Operator = assignment.Value,
            IsReferenceAssignment = isReferenceAssignment,
            Value = right,
            Span = left.Span.To(right.Span),
        };
    }

    private bool LooksLikeLambda()
    {
        var offset = Check(TokenKind.KwAsync) ? 1 : 0;
        if (Peek(offset).Kind == TokenKind.Identifier && Peek(offset + 1).Kind == TokenKind.FatArrow) return true;
        if (Peek(offset).Kind != TokenKind.LeftParen) return false;
        for (var index = _index + offset + 1; index < _tokens.Count; index++)
        {
            var kind = _tokens[index].Kind;
            if (kind == TokenKind.RightParen)
                return index + 1 < _tokens.Count && _tokens[index + 1].Kind == TokenKind.FatArrow;
            if (kind is TokenKind.LeftParen or TokenKind.EndOfFile or TokenKind.Semicolon) return false;
        }
        return false;
    }

    private Expression ParseLambda()
    {
        var start = Current.Span;
        var isAsync = Match(TokenKind.KwAsync);
        var parameters = new List<LambdaParameter>();
        if (Match(TokenKind.LeftParen))
        {
            if (!Check(TokenKind.RightParen))
            {
                do
                {
                    var parameterStart = Current.Span;
                    var mode = ParsePassingMode();
                    TypeReference? type = null;
                    if (!(Check(TokenKind.Identifier) && Peek().Kind is TokenKind.Comma or TokenKind.RightParen))
                        type = ParseTypeReference();
                    var name = Expect(TokenKind.Identifier, "Lambda 参数名");
                    parameters.Add(new LambdaParameter { Name = name.Text, Type = type, PassingMode = mode, Span = parameterStart.To(name.Span) });
                }
                while (Match(TokenKind.Comma));
            }
            Expect(TokenKind.RightParen, "右圆括号");
        }
        else
        {
            var name = Expect(TokenKind.Identifier, "Lambda 参数名");
            parameters.Add(new LambdaParameter { Name = name.Text, Span = name.Span });
        }
        Expect(TokenKind.FatArrow, "Lambda 箭头 =>");
        if (Check(TokenKind.LeftBrace))
        {
            var body = ParseBlock();
            return new LambdaExpression { IsAsync = isAsync, Parameters = parameters, BlockBody = body, Span = start.To(body.Span) };
        }
        var isReferenceBody = Match(TokenKind.KwRef);
        var expression = ParseExpression();
        return new LambdaExpression { IsAsync = isAsync, Parameters = parameters, ExpressionBody = expression,
            IsReferenceExpressionBody = isReferenceBody, Span = start.To(expression.Span) };
    }

    private Expression ParseTernary()
    {
        var condition = ParseBinary(1);
        if (!Check(TokenKind.Question))
        {
            return condition;
        }

        Advance();
        var whenTrue = ParseExpression();
        Expect(TokenKind.Colon, "冒号");
        var whenFalse = ParseExpression();
        var span = condition.Span.To(whenFalse.Span);
        return new ConditionalExpression
        {
            Condition = condition,
            WhenTrue = whenTrue,
            WhenFalse = whenFalse,
            Span = span,
        };
    }

    private Expression ParseBinary(int minPrecedence)
    {
        var left = ParseUnary();
        while (true)
        {
            var (kind, op, precedence) = FindBinaryOperator(Current.Kind);
            if (kind == TokenKind.EndOfFile || precedence < minPrecedence)
            {
                return left;
            }

            Advance();
            var nextMin = RightAssociative.Contains(kind) ? precedence : precedence + 1;
            var right = ParseBinary(nextMin);
            left = new BinaryExpression
            {
                Operator = op,
                Left = left,
                Right = right,
                Span = left.Span.To(right.Span),
            };
        }
    }

    private static (TokenKind Kind, BinaryOperator Op, int Precedence) FindBinaryOperator(TokenKind kind)
    {
        foreach (var entry in BinaryOperators)
        {
            if (entry.Kind == kind)
            {
                return entry;
            }
        }

        return (TokenKind.EndOfFile, BinaryOperator.Add, -1);
    }

    private Expression ParseUnary()
    {
        var start = Current.Span;
        if (Match(TokenKind.KwAwait))
        {
            var awaited = ParseUnary();
            return new AwaitExpression { Operand = awaited, Span = start.To(awaited.Span) };
        }
        var op = Current.Kind switch
        {
            TokenKind.Bang => UnaryOperator.LogicalNot,
            TokenKind.Minus => UnaryOperator.Negate,
            TokenKind.Plus => UnaryOperator.Plus,
            TokenKind.Tilde => UnaryOperator.BitwiseNot,
            TokenKind.PlusPlus => UnaryOperator.PreIncrement,
            TokenKind.MinusMinus => UnaryOperator.PreDecrement,
            _ => (UnaryOperator?)null,
        };

        if (op == null)
        {
            return ParsePostfix();
        }

        Advance();

        // int.MinValue 字面量：lexer 可能把 2147483648 原样保留，这里把「负号 + 该字面量」折叠成一个字面量。
        if (op == UnaryOperator.Negate && Check(TokenKind.IntLiteral) && Current.FloatValue == 0 && Current.IntValue == unchecked((int)2147483648L))
        {
            var literal = Advance();
            return new IntLiteralExpression { Value = int.MinValue, Span = start.To(literal.Span) };
        }

        var operand = ParseUnary();
        if (op is UnaryOperator.PreIncrement or UnaryOperator.PreDecrement &&
            operand is not (IdentifierExpression or MemberAccessExpression or IndexExpression or CallExpression))
        {
            Report(DiagnosticCodes.InvalidAssignmentTarget, "++/-- 的目标必须是变量、字段或数组元素。", operand.Span);
        }

        return new UnaryExpression { Operator = op.Value, Operand = operand, Span = start.To(operand.Span) };
    }

    private Expression ParsePostfix()
    {
        var expression = ParsePrimary();
        while (true)
        {
            switch (Current.Kind)
            {
                case TokenKind.LeftParen:
                    var args = ParseArguments();
                    expression = new CallExpression { Callee = expression, Arguments = args, Span = expression.Span.To(Current.Span) };
                    break;
                case TokenKind.Less when IsCallTypeArgumentsAhead():
                    var typeArguments = ParseTypeArguments();
                    var callArgs = ParseArguments();
                    expression = new CallExpression
                    {
                        Callee = expression,
                        TypeArguments = typeArguments,
                        Arguments = callArgs,
                        Span = expression.Span.To(Current.Span),
                    };
                    break;
                case TokenKind.Dot:
                    Advance();
                    var nameToken = Expect(TokenKind.Identifier, "成员名");
                    expression = new MemberAccessExpression { Target = expression, Member = nameToken.Text, Span = expression.Span.To(nameToken.Span) };
                    break;
                case TokenKind.LeftBracket:
                    Advance();
                    var index = ParseExpression();
                    var close = Expect(TokenKind.RightBracket, "右方括号");
                    expression = new IndexExpression { Target = expression, Index = index, Span = expression.Span.To(close.Span) };
                    break;
                case TokenKind.PlusPlus:
                case TokenKind.MinusMinus:
                    var token = Advance();
                    if (expression is not (IdentifierExpression or MemberAccessExpression or IndexExpression or CallExpression))
                    {
                        Report(DiagnosticCodes.InvalidAssignmentTarget, "++/-- 的目标必须是变量、字段或数组元素。", expression.Span);
                    }

                    expression = new PostfixExpression
                    {
                        IsIncrement = token.Kind == TokenKind.PlusPlus,
                        Operand = expression,
                        Span = expression.Span.To(token.Span),
                    };
                    break;
                case TokenKind.KwIs:
                    Advance();
                    var isType = ParseTypeReference();
                    expression = new IsExpression { Operand = expression, TargetType = isType, Span = expression.Span.To(isType.Span) };
                    break;
                case TokenKind.KwAs:
                    Advance();
                    var asType = ParseTypeReference();
                    expression = new CastExpression
                    {
                        Operand = expression,
                        TargetType = asType,
                        IsAsCast = true,
                        Span = expression.Span.To(asType.Span),
                    };
                    break;
                default:
                    return expression;
            }
        }
    }

    private IReadOnlyList<Expression> ParseArguments()
    {
        Expect(TokenKind.LeftParen, "左圆括号");
        var arguments = new List<Expression>();
        if (!Check(TokenKind.RightParen))
        {
            do
            {
                var start = Current.Span;
                var mode = ParsePassingMode();
                if (mode == ParameterPassingMode.Out && LooksLikeDeclaration() && !Check(TokenKind.KwConst))
                {
                    var type = ParseTypeReference();
                    var local = Expect(TokenKind.Identifier, "out 变量名");
                    arguments.Add(new OutVariableExpression { Name = local.Text, Type = type, Span = start.To(local.Span) });
                    continue;
                }
                var target = ParseExpression();
                arguments.Add(mode == ParameterPassingMode.Value ? target : new ReferenceArgumentExpression
                {
                    Target = target, PassingMode = mode, Span = start.To(target.Span),
                });
            }
            while (Match(TokenKind.Comma));
        }

        Expect(TokenKind.RightParen, "右圆括号");
        return arguments;
    }

    private ParameterPassingMode ParsePassingMode() => Match(TokenKind.KwRef) ? ParameterPassingMode.Ref
        : Match(TokenKind.KwOut) ? ParameterPassingMode.Out : ParameterPassingMode.Value;

    private bool IsCallTypeArgumentsAhead()
    {
        var index = _index;
        if (_tokens[index].Kind != TokenKind.Less) return false;
        var depth = 0;
        while (index < _tokens.Count)
        {
            var kind = _tokens[index].Kind;
            if (kind == TokenKind.Less) depth++;
            else if (kind == TokenKind.Greater) depth--;
            else if (kind == TokenKind.GreaterGreater) depth -= 2;
            index++;
            if (depth <= 0) return index < _tokens.Count && _tokens[index].Kind == TokenKind.LeftParen;
        }
        return false;
    }

    private IReadOnlyList<string> ParseTypeParameters(List<TypeParameterVariance>? variances = null)
    {
        var parameters = new List<string>();
        if (!Match(TokenKind.Less)) return parameters;
        do
        {
            if (variances is not null)
            {
                var variance = TypeParameterVariance.Invariant;
                if (Match(TokenKind.KwIn))
                    variance = TypeParameterVariance.Contravariant;
                else if (Match(TokenKind.KwOut))
                {
                    variance = TypeParameterVariance.Covariant;
                }
                variances.Add(variance);
            }
            parameters.Add(Expect(TokenKind.Identifier, "类型参数名").Text);
        }
        while (Match(TokenKind.Comma));
        if (!MatchGreater())
        {
            Report(DiagnosticCodes.ExpectedToken, "应为 '>' 结束类型参数列表。", Current.Span);
            throw new ParseFailedException();
        }
        if (variances is not null && variances.All(variance => variance == TypeParameterVariance.Invariant))
        {
            variances.Clear();
        }
        return parameters;
    }

    private Expression ParsePrimary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case TokenKind.IntLiteral:
                Advance();
                return new IntLiteralExpression { Value = token.IntValue, Span = token.Span };
            case TokenKind.FloatLiteral:
                Advance();
                return new FloatLiteralExpression { Value = token.FloatValue, Span = token.Span };
            case TokenKind.StringLiteral:
                Advance();
                return new StringLiteralExpression { Value = token.Text, Span = token.Span };
            case TokenKind.InterpolatedStringStart:
                return ParseInterpolatedString();
            case TokenKind.CharLiteral:
                Advance();
                return new CharLiteralExpression { Value = (char)token.IntValue, Span = token.Span };
            case TokenKind.KwTrue:
                Advance();
                return new BoolLiteralExpression { Value = true, Span = token.Span };
            case TokenKind.KwFalse:
                Advance();
                return new BoolLiteralExpression { Value = false, Span = token.Span };
            case TokenKind.KwNull:
                Advance();
                return new NullLiteralExpression { Span = token.Span };
            case TokenKind.KwThis:
                Advance();
                return new ThisExpression { Span = token.Span };
            case TokenKind.KwBase:
                Advance();
                return new BaseExpression { Span = token.Span };
            case TokenKind.Identifier:
                Advance();
                return new IdentifierExpression { Name = token.Text, Span = token.Span };
            case TokenKind.KwNew:
                return ParseNew();
            case TokenKind.LeftParen:
                return ParseParenthesizedOrCast();
            default:
                Report(DiagnosticCodes.UnexpectedToken, "应为表达式，但遇到 " + token.Describe() + "。", token.Span);
                throw new ParseFailedException();
        }
    }

    private Expression ParseInterpolatedString()
    {
        var start = Expect(TokenKind.InterpolatedStringStart, "插值字符串");
        var parts = new List<Expression>();
        while (!Check(TokenKind.InterpolatedStringEnd) && !Check(TokenKind.EndOfFile))
        {
            if (Check(TokenKind.InterpolatedStringText))
            {
                var text = Advance();
                parts.Add(new StringLiteralExpression { Value = text.Text, Span = text.Span });
                continue;
            }

            Expect(TokenKind.LeftBrace, "左花括号");
            parts.Add(ParseExpression());
            Expect(TokenKind.RightBrace, "右花括号");
        }

        var end = Expect(TokenKind.InterpolatedStringEnd, "插值字符串结束引号");
        return new InterpolatedStringExpression { Parts = parts, Span = start.Span.To(end.Span) };
    }

    private Expression ParseNew()
    {
        var start = Current.Span;
        Advance();
        var type = ParseTypeReference();

        if (Match(TokenKind.LeftBracket))
        {
            Expression length;
            if (Check(TokenKind.RightBracket))
            {
                Report(DiagnosticCodes.ExpectedToken, "数组创建必须指定长度，例如 new int[10]。", Current.Span);
                length = new IntLiteralExpression { Value = 0, Span = Current.Span };
            }
            else
            {
                length = ParseExpression();
            }

            var close = Expect(TokenKind.RightBracket, "右方括号");
            return new NewExpression { Type = type with { IsArray = true }, ArrayLength = length, Span = start.To(close.Span) };
        }

        var arguments = new List<Expression>();
        if (Check(TokenKind.LeftParen))
        {
            arguments.AddRange(ParseArguments());
        }
        else
        {
            Report(DiagnosticCodes.ExpectedToken, "类型名之后应为左圆括号。", Current.Span);
        }

        var initializers = new List<MemberInitializer>();
        if (Check(TokenKind.LeftBrace))
        {
            Advance();
            while (!Check(TokenKind.RightBrace) && !Check(TokenKind.EndOfFile))
            {
                var memberStart = Current.Span;
                var nameToken = Expect(TokenKind.Identifier, "成员名");
                Expect(TokenKind.Equal, "等号");
                var value = ParseExpression();
                initializers.Add(new MemberInitializer { MemberName = nameToken.Text, Value = value, Span = memberStart.To(value.Span) });
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            Expect(TokenKind.RightBrace, "右花括号");
        }

        return new NewExpression
        {
            Type = type,
            Arguments = arguments,
            Initializers = initializers,
            Span = start.To(Current.Span),
        };
    }

    private Expression ParseParenthesizedOrCast()
    {
        if (IsCastAhead())
        {
            var start = Current.Span;
            Advance(); // 左圆括号
            var type = ParseTypeReference();
            Expect(TokenKind.RightParen, "右圆括号");
            var operand = ParseUnary();
            return new CastExpression { Operand = operand, TargetType = type, IsAsCast = false, Span = start.To(operand.Span) };
        }

        Advance(); // 左圆括号
        var inner = ParseExpression();
        Expect(TokenKind.RightParen, "右圆括号");
        return inner;
    }

    /// <summary>前瞻判断当前位置的左圆括号是否开启一个类型转换，而不是括号表达式。</summary>
    private bool IsCastAhead()
    {
        var i = _index + 1;
        var startKind = _tokens[Math.Min(i, _tokens.Count - 1)].Kind;
        var isTypeStart = startKind is TokenKind.KwInt or TokenKind.KwFloat or TokenKind.KwBool or TokenKind.KwString
            or TokenKind.KwChar or TokenKind.KwVoid or TokenKind.Identifier;
        if (!isTypeStart)
        {
            return false;
        }

        if (startKind == TokenKind.Identifier && i + 1 < _tokens.Count && _tokens[i + 1].Kind == TokenKind.Less)
        {
            // 泛型类型转换：(Box<int>)x
            var depth = 0;
            i++;
            while (i < _tokens.Count)
            {
                var kind = _tokens[i].Kind;
                if (kind == TokenKind.Less)
                {
                    depth++;
                }
                else if (kind == TokenKind.Greater)
                {
                    depth--;
                }
                else if (kind == TokenKind.GreaterGreater)
                {
                    depth -= 2;
                }
                else if (kind == TokenKind.EndOfFile)
                {
                    return false;
                }

                i++;
                if (depth <= 0)
                {
                    break;
                }
            }

            if (depth != 0)
            {
                return false;
            }
        }
        else
        {
            i++;
        }

        if (i + 1 < _tokens.Count && _tokens[i].Kind == TokenKind.LeftBracket && _tokens[i + 1].Kind == TokenKind.RightBracket)
        {
            i += 2;
        }

        if (i >= _tokens.Count || _tokens[i].Kind != TokenKind.RightParen)
        {
            return false;
        }

        i++;
        if (i >= _tokens.Count)
        {
            return false;
        }

        return _tokens[i].Kind is
            TokenKind.Identifier or TokenKind.IntLiteral or TokenKind.FloatLiteral or TokenKind.StringLiteral or
            TokenKind.CharLiteral or TokenKind.KwTrue or TokenKind.KwFalse or TokenKind.KwNull or TokenKind.KwThis or
            TokenKind.KwNew or TokenKind.LeftParen or TokenKind.Bang or TokenKind.Minus or TokenKind.Plus or
            TokenKind.Tilde or TokenKind.PlusPlus or TokenKind.MinusMinus or TokenKind.KwBase;
    }
}

/// <summary>内部解析失败信号：由语句 / 成员级别的错误恢复捕获，不对外暴露。</summary>
internal sealed class ParseFailedException : Exception
{
    public ParseFailedException()
        : base("解析失败")
    {
    }
}
