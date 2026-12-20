using System.Globalization;
using System.Text;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Lexing;

/// <summary>
/// 词法分析器：以确定有限状态机（FSM）的方式扫描源码，把字符流切分成 <see cref="Token"/> 序列。
/// 词法错误不会中断扫描（跳过非法字符继续），而是记录到 <see cref="DiagnosticBag"/>。
/// </summary>
public sealed class Lexer
{
    private static readonly Dictionary<string, TokenKind> Keywords = new(StringComparer.Ordinal)
    {
        ["class"] = TokenKind.KwClass,
        ["enum"] = TokenKind.KwEnum,
        ["struct"] = TokenKind.KwStruct,
        ["delegate"] = TokenKind.KwDelegate,
        ["interface"] = TokenKind.KwInterface,
        ["extends"] = TokenKind.KwExtends,
        ["implements"] = TokenKind.KwImplements,
        ["public"] = TokenKind.KwPublic,
        ["private"] = TokenKind.KwPrivate,
        ["protected"] = TokenKind.KwProtected,
        ["static"] = TokenKind.KwStatic,
        ["const"] = TokenKind.KwConst,
        ["void"] = TokenKind.KwVoid,
        ["bool"] = TokenKind.KwBool,
        ["int"] = TokenKind.KwInt,
        ["float"] = TokenKind.KwFloat,
        ["string"] = TokenKind.KwString,
        ["char"] = TokenKind.KwChar,
        ["new"] = TokenKind.KwNew,
        ["this"] = TokenKind.KwThis,
        ["base"] = TokenKind.KwBase,
        ["if"] = TokenKind.KwIf,
        ["else"] = TokenKind.KwElse,
        ["switch"] = TokenKind.KwSwitch,
        ["case"] = TokenKind.KwCase,
        ["default"] = TokenKind.KwDefault,
        ["params"] = TokenKind.KwParams,
        ["ref"] = TokenKind.KwRef,
        ["out"] = TokenKind.KwOut,
        ["while"] = TokenKind.KwWhile,
        ["for"] = TokenKind.KwFor,
        ["foreach"] = TokenKind.KwForeach,
        ["in"] = TokenKind.KwIn,
        ["return"] = TokenKind.KwReturn,
        ["break"] = TokenKind.KwBreak,
        ["continue"] = TokenKind.KwContinue,
        ["true"] = TokenKind.KwTrue,
        ["false"] = TokenKind.KwFalse,
        ["null"] = TokenKind.KwNull,
        ["virtual"] = TokenKind.KwVirtual,
        ["override"] = TokenKind.KwOverride,
        ["is"] = TokenKind.KwIs,
        ["as"] = TokenKind.KwAs,
        ["throw"] = TokenKind.KwThrow,
        ["try"] = TokenKind.KwTry,
        ["catch"] = TokenKind.KwCatch,
        ["finally"] = TokenKind.KwFinally,
        ["async"] = TokenKind.KwAsync,
        ["await"] = TokenKind.KwAwait,
        ["namespace"] = TokenKind.KwNamespace,
        ["using"] = TokenKind.KwUsing,
    };

    private readonly string _text;
    private readonly DiagnosticBag _diagnostics;
    private readonly List<Token> _tokens = new();
    private int _position;
    private int _line = 1;
    private int _column = 1;

    private Lexer(string text, DiagnosticBag diagnostics)
    {
        _text = text;
        _diagnostics = diagnostics;
    }

    /// <summary>扫描源码，返回以 <see cref="TokenKind.EndOfFile"/> 结尾的 token 列表。</summary>
    public static IReadOnlyList<Token> Tokenize(string text, DiagnosticBag diagnostics)
    {
        var lexer = new Lexer(text, diagnostics);
        lexer.Run();
        return lexer._tokens;
    }

    private bool IsAtEnd => _position >= _text.Length;

    private char Peek(int offset = 0)
    {
        var index = _position + offset;
        return index < _text.Length ? _text[index] : '\0';
    }

    private char Advance()
    {
        var c = _text[_position++];
        if (c == '\n')
        {
            _line++;
            _column = 1;
        }
        else if (c != '\r')
        {
            _column++;
        }

        return c;
    }

    private SourceSpan CurrentSpan(int start, int startLine, int startColumn) =>
        new(start, _position - start, startLine, startColumn);

    private void Run()
    {
        while (!IsAtEnd)
        {
            SkipTrivia();
            if (IsAtEnd)
            {
                break;
            }

            LexToken();
        }

        _tokens.Add(new Token(TokenKind.EndOfFile, string.Empty, new SourceSpan(_position, 0, _line, _column), 0, 0));
    }

    private void LexToken()
    {
        var start = _position;
        var startLine = _line;
        var startColumn = _column;
        var c = Peek();

        if (c == '_' || char.IsLetter(c)) LexIdentifier(start, startLine, startColumn);
        else if (char.IsDigit(c)) LexNumber(start, startLine, startColumn);
        else if (c == '$' && Peek(1) == '"') LexInterpolatedString(start, startLine, startColumn);
        else if (c == '@' && Peek(1) == '"') LexVerbatimString(start, startLine, startColumn);
        else if (c == '"') LexString(start, startLine, startColumn);
        else if (c == '\'') LexChar(start, startLine, startColumn);
        else LexPunctuationOrOperator(start, startLine, startColumn);
    }

    /// <summary>跳过空白、行注释（//）与块注释（/* */）。</summary>
    private void SkipTrivia()
    {
        while (!IsAtEnd)
        {
            var c = Peek();
            if (c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v' or '\uFEFF')
            {
                Advance();
            }
            else if (c == '/' && Peek(1) == '/')
            {
                while (!IsAtEnd && Peek() != '\n')
                {
                    Advance();
                }
            }
            else if (c == '/' && Peek(1) == '*')
            {
                var start = _position;
                var startLine = _line;
                var startColumn = _column;
                Advance();
                Advance();
                while (!IsAtEnd && !(Peek() == '*' && Peek(1) == '/'))
                {
                    Advance();
                }

                if (IsAtEnd)
                {
                    _diagnostics.ReportError(
                        DiagnosticCodes.UnterminatedComment,
                        "块注释没有闭合的 '*/'。",
                        CurrentSpan(start, startLine, startColumn),
                        CompilationStage.Lexing);
                    return;
                }

                Advance();
                Advance();
            }
            else
            {
                return;
            }
        }
    }

    // ---- 标识符 / 关键字 ----
    private void LexIdentifier(int start, int startLine, int startColumn)
    {
        while (!IsAtEnd && (Peek() == '_' || char.IsLetterOrDigit(Peek())))
        {
            Advance();
        }

        var text = _text[start.._position];
        var kind = Keywords.TryGetValue(text, out var keyword) ? keyword : TokenKind.Identifier;
        _tokens.Add(new Token(kind, text, CurrentSpan(start, startLine, startColumn), 0, 0));
    }

    // ---- 数字：整数 / 浮点（十进制或 0x 十六进制；允许 1_000 分隔） ----
    private void LexNumber(int start, int startLine, int startColumn)
    {
        if (Peek() == '0' && (Peek(1) == 'x' || Peek(1) == 'X'))
        {
            Advance();
            Advance();
            var digitsStart = _position;
            while (!IsAtEnd && (Uri.IsHexDigit(Peek()) || Peek() == '_'))
            {
                Advance();
            }

            var digits = _text[digitsStart.._position].Replace("_", string.Empty);
            var span = CurrentSpan(start, startLine, startColumn);
            if (digits.Length == 0)
            {
                _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, "十六进制字面量缺少数字。", span, CompilationStage.Lexing);
                _tokens.Add(new Token(TokenKind.IntLiteral, _text[start.._position], span, 0, 0));
                return;
            }

            if (!long.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexValue) || hexValue > uint.MaxValue)
            {
                _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, $"十六进制字面量超出范围：'{_text[start.._position]}'。", span, CompilationStage.Lexing);
                hexValue = 0;
            }

            _tokens.Add(new Token(TokenKind.IntLiteral, _text[start.._position], span, unchecked((int)hexValue), 0));
            return;
        }

        var isFloat = false;
        while (!IsAtEnd && (char.IsDigit(Peek()) || Peek() == '_'))
        {
            Advance();
        }

        if (Peek() == '.' && char.IsDigit(Peek(1)))
        {
            isFloat = true;
            Advance();
            while (!IsAtEnd && (char.IsDigit(Peek()) || Peek() == '_'))
            {
                Advance();
            }
        }

        if ((Peek() == 'e' || Peek() == 'E') &&
            (char.IsDigit(Peek(1)) || ((Peek(1) == '+' || Peek(1) == '-') && char.IsDigit(Peek(2)))))
        {
            isFloat = true;
            Advance();
            if (Peek() == '+' || Peek() == '-')
            {
                Advance();
            }

            while (!IsAtEnd && char.IsDigit(Peek()))
            {
                Advance();
            }
        }

        var raw = _text[start.._position];
        var normalized = raw.Replace("_", string.Empty);
        var numberSpan = CurrentSpan(start, startLine, startColumn);
        if (isFloat)
        {
            if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) || !double.IsFinite(dv))
            {
                _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, $"浮点字面量超出范围：'{raw}'。", numberSpan, CompilationStage.Lexing);
                dv = 0;
            }

            _tokens.Add(new Token(TokenKind.FloatLiteral, raw, numberSpan, 0, dv));
            return;
        }

        if (!long.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var lv))
        {
            _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, $"整数字面量超出范围：'{raw}'。", numberSpan, CompilationStage.Lexing);
            lv = 0;
        }
        else if (lv > int.MaxValue && lv != (long)int.MaxValue + 1)
        {
            // 2147483648 保留下来供一元负号折叠成 int.MinValue。
            _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, $"整数字面量超出 int 范围：'{raw}'。", numberSpan, CompilationStage.Lexing);
            lv = 0;
        }

        _tokens.Add(new Token(TokenKind.IntLiteral, raw, numberSpan, unchecked((int)lv), lv > int.MaxValue ? lv : 0));
    }

    private void LexString(int start, int startLine, int startColumn)
    {
        Advance(); // 开头的引号
        var builder = new StringBuilder();
        while (!IsAtEnd && Peek() != '"' && Peek() != '\n')
        {
            if (Peek() == '\\')
            {
                ReadEscape(builder);
            }
            else
            {
                builder.Append(Advance());
            }
        }

        var span = CurrentSpan(start, startLine, startColumn);
        if (IsAtEnd || Peek() != '"')
        {
            _diagnostics.ReportError(DiagnosticCodes.UnterminatedString, "字符串字面量没有闭合的 '\"'。", span, CompilationStage.Lexing);
        }
        else
        {
            Advance();
        }

        _tokens.Add(new Token(TokenKind.StringLiteral, builder.ToString(), span, 0, 0));
    }

    private void LexVerbatimString(int start, int startLine, int startColumn)
    {
        Advance();
        Advance();
        var text = new StringBuilder();
        while (!IsAtEnd)
        {
            var c = Advance();
            if (c == '"')
            {
                if (Peek() != '"')
                {
                    _tokens.Add(new Token(TokenKind.StringLiteral, text.ToString(), CurrentSpan(start, startLine, startColumn), 0, 0));
                    return;
                }

                Advance();
            }

            text.Append(c);
        }

        _diagnostics.ReportError(DiagnosticCodes.UnterminatedString, "逐字字符串没有闭合的引号。", CurrentSpan(start, startLine, startColumn), CompilationStage.Lexing);
    }

    private void LexInterpolatedString(int start, int startLine, int startColumn)
    {
        Advance(); // $
        Advance(); // opening quote
        _tokens.Add(new Token(TokenKind.InterpolatedStringStart, "$\"", CurrentSpan(start, startLine, startColumn), 0, 0));

        var textStart = _position;
        var textLine = _line;
        var textColumn = _column;
        var text = new StringBuilder();
        while (!IsAtEnd)
        {
            if (Peek() == '"')
            {
                EmitInterpolatedText(text, textStart, textLine, textColumn);
                var endStart = _position;
                Advance();
                _tokens.Add(new Token(TokenKind.InterpolatedStringEnd, "\"", CurrentSpan(endStart, _line, _column - 1), 0, 0));
                return;
            }

            if (Peek() == '\\')
            {
                ReadEscape(text);
                continue;
            }

            if (Peek() == '{' && Peek(1) == '{')
            {
                text.Append('{');
                Advance();
                Advance();
                continue;
            }

            if (Peek() == '}' && Peek(1) == '}')
            {
                text.Append('}');
                Advance();
                Advance();
                continue;
            }

            if (Peek() == '}')
            {
                _diagnostics.ReportError(DiagnosticCodes.UnexpectedCharacter, "插值字符串中的 '}' 必须写成 '}}'。", new SourceSpan(_position, 1, _line, _column), CompilationStage.Lexing);
                Advance();
                continue;
            }

            if (Peek() is '\r' or '\n') break;

            if (Peek() != '{')
            {
                text.Append(Advance());
                continue;
            }

            EmitInterpolatedText(text, textStart, textLine, textColumn);
            var openStart = _position;
            Advance();
            _tokens.Add(new Token(TokenKind.LeftBrace, "{", CurrentSpan(openStart, _line, _column - 1), 0, 0));

            var depth = 1;
            while (!IsAtEnd && depth > 0)
            {
                SkipTrivia();
                if (IsAtEnd) break;
                var current = Peek();
                if (current == '{') depth++;
                else if (current == '}') depth--;
                LexToken();
            }

            if (depth != 0)
            {
                _diagnostics.ReportError(DiagnosticCodes.UnterminatedString, "插值字符串中的表达式没有闭合的 '}'。", CurrentSpan(start, startLine, startColumn), CompilationStage.Lexing);
                return;
            }

            text.Clear();
            textStart = _position;
            textLine = _line;
            textColumn = _column;
        }

        _diagnostics.ReportError(DiagnosticCodes.UnterminatedString, "插值字符串字面量没有闭合的 '\"'。", CurrentSpan(start, startLine, startColumn), CompilationStage.Lexing);
    }

    private void EmitInterpolatedText(StringBuilder text, int start, int line, int column)
    {
        if (text.Length == 0) return;
        _tokens.Add(new Token(TokenKind.InterpolatedStringText, text.ToString(), new SourceSpan(start, _position - start, line, column), 0, 0));
        text.Clear();
    }

    private void LexChar(int start, int startLine, int startColumn)
    {
        Advance(); // 开头的单引号
        var builder = new StringBuilder();
        if (!IsAtEnd && Peek() == '\\')
        {
            ReadEscape(builder);
        }
        else if (!IsAtEnd && Peek() != '\'' && Peek() != '\n')
        {
            builder.Append(Advance());
        }

        var span = CurrentSpan(start, startLine, startColumn);
        if (IsAtEnd || Peek() != '\'')
        {
            _diagnostics.ReportError(DiagnosticCodes.UnterminatedString, "字符字面量没有闭合的单引号。", span, CompilationStage.Lexing);
        }
        else
        {
            Advance();
        }

        if (builder.Length != 1)
        {
            _diagnostics.ReportError(DiagnosticCodes.InvalidNumber, "字符字面量必须恰好包含一个字符。", span, CompilationStage.Lexing);
        }

        var value = builder.Length == 1 ? builder[0] : '\0';
        _tokens.Add(new Token(TokenKind.CharLiteral, _text[start.._position], span, value, 0));
    }

    private void ReadEscape(StringBuilder builder)
    {
        var escapeStart = _position;
        var escapeLine = _line;
        var escapeColumn = _column;
        Advance(); // 反斜杠
        if (IsAtEnd)
        {
            return;
        }

        var e = Advance();
        switch (e)
        {
            case 'n': builder.Append('\n'); break;
            case 't': builder.Append('\t'); break;
            case 'r': builder.Append('\r'); break;
            case '0': builder.Append('\0'); break;
            case '\\': builder.Append('\\'); break;
            case '"': builder.Append('"'); break;
            case '\'': builder.Append('\''); break;
            case 'u':
                var hex = new StringBuilder();
                for (var i = 0; i < 4 && Uri.IsHexDigit(Peek()); i++)
                {
                    hex.Append(Advance());
                }

                if (hex.Length == 4 && ushort.TryParse(hex.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                {
                    builder.Append((char)code);
                }
                else
                {
                    _diagnostics.ReportError(
                        DiagnosticCodes.InvalidEscapeSequence,
                        "无效的 Unicode 转义序列，应为 \\uXXXX。",
                        CurrentSpan(escapeStart, escapeLine, escapeColumn),
                        CompilationStage.Lexing);
                }

                break;
            default:
                _diagnostics.ReportError(
                    DiagnosticCodes.InvalidEscapeSequence,
                    $"无效的转义序列 '\\{e}'。",
                    CurrentSpan(escapeStart, escapeLine, escapeColumn),
                    CompilationStage.Lexing);
                builder.Append(e);
                break;
        }
    }

    // ---- 标点与运算符（最长匹配优先） ----
    private void LexPunctuationOrOperator(int start, int startLine, int startColumn)
    {
        var c = Advance();
        TokenKind kind;
        switch (c)
        {
            case '(': kind = TokenKind.LeftParen; break;
            case ')': kind = TokenKind.RightParen; break;
            case '{': kind = TokenKind.LeftBrace; break;
            case '}': kind = TokenKind.RightBrace; break;
            case '[': kind = TokenKind.LeftBracket; break;
            case ']': kind = TokenKind.RightBracket; break;
            case ';': kind = TokenKind.Semicolon; break;
            case ',': kind = TokenKind.Comma; break;
            case '.': kind = TokenKind.Dot; break;
            case ':': kind = TokenKind.Colon; break;
            case '+':
                if (Match('+')) { kind = TokenKind.PlusPlus; }
                else if (Match('=')) { kind = TokenKind.PlusEqual; }
                else { kind = TokenKind.Plus; }
                break;
            case '-':
                if (Match('-')) { kind = TokenKind.MinusMinus; }
                else if (Match('=')) { kind = TokenKind.MinusEqual; }
                else { kind = TokenKind.Minus; }
                break;
            case '*':
                if (Match('*')) { kind = TokenKind.StarStar; }
                else if (Match('=')) { kind = TokenKind.StarEqual; }
                else { kind = TokenKind.Star; }
                break;
            case '/':
                if (Match('=')) { kind = TokenKind.SlashEqual; }
                else { kind = TokenKind.Slash; }
                break;
            case '%':
                if (Match('=')) { kind = TokenKind.PercentEqual; }
                else { kind = TokenKind.Percent; }
                break;
            case '!':
                if (Match('=')) { kind = TokenKind.BangEqual; }
                else { kind = TokenKind.Bang; }
                break;
            case '~': kind = TokenKind.Tilde; break;
            case '&':
                if (Match('&')) { kind = TokenKind.AmpAmp; }
                else if (Match('=')) { kind = TokenKind.AmpEqual; }
                else { kind = TokenKind.Amp; }
                break;
            case '|':
                if (Match('|')) { kind = TokenKind.PipePipe; }
                else if (Match('=')) { kind = TokenKind.PipeEqual; }
                else { kind = TokenKind.Pipe; }
                break;
            case '^':
                if (Match('=')) { kind = TokenKind.CaretEqual; }
                else { kind = TokenKind.Caret; }
                break;
            case '<':
                if (Match('=')) { kind = TokenKind.LessEqual; }
                else if (Match('<')) { kind = TokenKind.LessLess; }
                else { kind = TokenKind.Less; }
                break;
            case '>':
                if (Match('=')) { kind = TokenKind.GreaterEqual; }
                else if (Match('>')) { kind = TokenKind.GreaterGreater; }
                else { kind = TokenKind.Greater; }
                break;
            case '=':
                if (Match('=')) { kind = TokenKind.EqualEqual; }
                else if (Match('>')) { kind = TokenKind.FatArrow; }
                else { kind = TokenKind.Equal; }
                break;
            case '?':
                if (Match('?')) { kind = TokenKind.QuestionQuestion; }
                else { kind = TokenKind.Question; }
                break;
            default:
                _diagnostics.ReportError(
                    DiagnosticCodes.UnexpectedCharacter,
                    $"无法识别的字符 '{c}'。",
                    CurrentSpan(start, startLine, startColumn),
                    CompilationStage.Lexing);
                return;
        }

        _tokens.Add(new Token(kind, _text[start.._position], CurrentSpan(start, startLine, startColumn), 0, 0));
    }

    private bool Match(char expected)
    {
        if (Peek() != expected)
        {
            return false;
        }

        Advance();
        return true;
    }
}
