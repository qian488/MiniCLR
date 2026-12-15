namespace MiniCLR.Core.Lexing;

/// <summary>MiniCLR 语言的词法单元种类。</summary>
public enum TokenKind
{
    // 字面量与标识符
    EndOfFile,
    Identifier,
    IntLiteral,
    FloatLiteral,
    StringLiteral,
    CharLiteral,

    // 关键字
    KwClass,
    KwInterface,
    KwExtends,
    KwImplements,
    KwPublic,
    KwPrivate,
    KwProtected,
    KwStatic,
    KwConst,
    KwVoid,
    KwBool,
    KwInt,
    KwFloat,
    KwString,
    KwChar,
    KwNew,
    KwThis,
    KwBase,
    KwIf,
    KwElse,
    KwSwitch,
    KwCase,
    KwDefault,
    KwParams,
    KwWhile,
    KwFor,
    KwForeach,
    KwIn,
    KwReturn,
    KwBreak,
    KwContinue,
    KwTrue,
    KwFalse,
    KwNull,
    KwVirtual,
    KwOverride,
    KwIs,
    KwAs,
    KwThrow,
    KwTry,
    KwCatch,
    KwFinally,

    // 标点
    LeftParen,
    RightParen,
    LeftBrace,
    RightBrace,
    LeftBracket,
    RightBracket,
    Semicolon,
    Comma,
    Dot,
    Colon,

    // 运算符
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    Bang,
    Tilde,
    Amp,
    Pipe,
    Caret,
    Less,
    Greater,
    StarStar,
    PlusPlus,
    MinusMinus,
    AmpAmp,
    PipePipe,
    EqualEqual,
    BangEqual,
    LessEqual,
    GreaterEqual,
    Equal,
    PlusEqual,
    MinusEqual,
    StarEqual,
    SlashEqual,
    PercentEqual,
    AmpEqual,
    PipeEqual,
    CaretEqual,
    LessLess,
    GreaterGreater,
    QuestionQuestion,
    Question,
}

/// <summary>一个词法单元。</summary>
public readonly record struct Token(TokenKind Kind, string Text, MiniCLR.Core.Diagnostics.SourceSpan Span, int IntValue, double FloatValue)
{
    /// <summary>该 token 的显示名（用于错误信息）。</summary>
    public string Describe() => Kind switch
    {
        TokenKind.EndOfFile => "end of file",
        TokenKind.Identifier => $"identifier '{Text}'",
        TokenKind.IntLiteral or TokenKind.FloatLiteral or TokenKind.StringLiteral or TokenKind.CharLiteral => $"literal '{Text}'",
        _ => $"'{Text}'",
    };

    /// <inheritdoc />
    public override string ToString() => $"{Kind} '{Text}' @{Span.Start}";
}
