namespace MiniCLR.Core.Semantics;

/// <summary>
/// 常量折叠：对操作数都是字面量的运算在编译期直接求值。
/// 只折叠编译器能精确定义的运算（整数 / 浮点 / 布尔），字符串拼接、引用相等不折叠。
/// </summary>
internal static class ConstantFolder
{
    /// <summary>尽力折叠；不能折叠时原样返回。</summary>
    internal static BoundExpression Fold(BoundExpression expression, Compilation compilation)
    {
        switch (expression)
        {
            case BoundUnaryExpression unary when unary.Operand is BoundLiteralExpression operand:
                return FoldUnary(unary, operand) ?? expression;

            case BoundBinaryExpression binary when binary.Left is BoundLiteralExpression left && binary.Right is BoundLiteralExpression right:
                return FoldBinary(binary, left, right) ?? expression;

            case BoundConversionExpression conversion when conversion.Operand is BoundLiteralExpression operand:
                return FoldConversion(conversion, operand) ?? expression;

            case BoundPrintExpression print when print.Value is BoundStringLiteralExpression:
                return expression;

            default:
                _ = compilation;
                return expression;
        }
    }

    private static BoundExpression? FoldUnary(BoundUnaryExpression unary, BoundLiteralExpression operand)
    {
        switch (unary.Operator)
        {
            case UnaryKind.NegateInt when operand.Value is int i:
                return Literal(unchecked(-i), TypeSymbol.Int, unary.Span);

            case UnaryKind.NegateFloat when operand.Value is double d:
                return Literal(-d, TypeSymbol.Float, unary.Span);

            case UnaryKind.BitwiseNotInt when operand.Value is int i:
                return Literal(~i, unary.Type, unary.Span);

            case UnaryKind.LogicalNot when operand.Value is bool b:
                return Literal(!b, TypeSymbol.Bool, unary.Span);

            case UnaryKind.Identity:
                return operand;

            default:
                return null;
        }
    }

    private static BoundExpression? FoldBinary(BoundBinaryExpression binary, BoundLiteralExpression left, BoundLiteralExpression right)
    {
        var kind = binary.Operator.Kind;
        var span = binary.Span;

        if (left.Value is int li && right.Value is int ri)
        {
            switch (kind)
            {
                case BinaryKind.AddInt: return Literal(unchecked(li + ri), TypeSymbol.Int, span);
                case BinaryKind.SubtractInt: return Literal(unchecked(li - ri), TypeSymbol.Int, span);
                case BinaryKind.MultiplyInt: return Literal(unchecked(li * ri), TypeSymbol.Int, span);
                case BinaryKind.DivideInt: return ri == 0 ? null : Literal(ri == -1 ? unchecked(-li) : li / ri, TypeSymbol.Int, span);
                case BinaryKind.ModuloInt: return ri == 0 ? null : Literal(ri == -1 ? 0 : li % ri, TypeSymbol.Int, span);
                case BinaryKind.BitwiseAndInt: return Literal(li & ri, binary.Type, span);
                case BinaryKind.BitwiseOrInt: return Literal(li | ri, binary.Type, span);
                case BinaryKind.BitwiseXorInt: return Literal(li ^ ri, binary.Type, span);
                case BinaryKind.ShiftLeftInt: return Literal(li << (ri & 31), TypeSymbol.Int, span);
                case BinaryKind.ShiftRightInt: return Literal(li >> (ri & 31), TypeSymbol.Int, span);
                case BinaryKind.EqualInt: return Literal(li == ri, TypeSymbol.Bool, span);
                case BinaryKind.NotEqualInt: return Literal(li != ri, TypeSymbol.Bool, span);
                case BinaryKind.LessInt: return Literal(li < ri, TypeSymbol.Bool, span);
                case BinaryKind.LessEqualInt: return Literal(li <= ri, TypeSymbol.Bool, span);
                case BinaryKind.GreaterInt: return Literal(li > ri, TypeSymbol.Bool, span);
                case BinaryKind.GreaterEqualInt: return Literal(li >= ri, TypeSymbol.Bool, span);
                default: return null;
            }
        }

        if (left.Value is double ld && right.Value is double rd)
        {
            switch (kind)
            {
                case BinaryKind.AddFloat: return Literal(ld + rd, TypeSymbol.Float, span);
                case BinaryKind.SubtractFloat: return Literal(ld - rd, TypeSymbol.Float, span);
                case BinaryKind.MultiplyFloat: return Literal(ld * rd, TypeSymbol.Float, span);
                case BinaryKind.DivideFloat: return Literal(ld / rd, TypeSymbol.Float, span);
                case BinaryKind.ModuloFloat: return Literal(ld % rd, TypeSymbol.Float, span);
                case BinaryKind.PowerFloat: return Literal(System.Math.Pow(ld, rd), TypeSymbol.Float, span);
                case BinaryKind.EqualFloat: return Literal(ld == rd, TypeSymbol.Bool, span);
                case BinaryKind.NotEqualFloat: return Literal(ld != rd, TypeSymbol.Bool, span);
                case BinaryKind.LessFloat: return Literal(ld < rd, TypeSymbol.Bool, span);
                case BinaryKind.LessEqualFloat: return Literal(ld <= rd, TypeSymbol.Bool, span);
                case BinaryKind.GreaterFloat: return Literal(ld > rd, TypeSymbol.Bool, span);
                case BinaryKind.GreaterEqualFloat: return Literal(ld >= rd, TypeSymbol.Bool, span);
                default: return null;
            }
        }

        if (left.Value is bool lb && right.Value is bool rb)
        {
            return kind switch
            {
                BinaryKind.EqualBool => Literal(lb == rb, TypeSymbol.Bool, span),
                BinaryKind.NotEqualBool => Literal(lb != rb, TypeSymbol.Bool, span),
                BinaryKind.LogicalAnd => Literal(lb && rb, TypeSymbol.Bool, span),
                BinaryKind.LogicalOr => Literal(lb || rb, TypeSymbol.Bool, span),
                _ => null,
            };
        }

        return null;
    }

    private static BoundExpression? FoldConversion(BoundConversionExpression conversion, BoundLiteralExpression operand)
    {
        switch (conversion.Kind)
        {
            case ConversionKind.EnumConversion when operand.Value is int i:
                return Literal(i, conversion.Type, conversion.Span);

            case ConversionKind.IntToFloat when operand.Value is int i:
                return Literal((double)i, TypeSymbol.Float, conversion.Span);

            case ConversionKind.FloatToInt when operand.Value is double d:
                return double.IsFinite(d) && d is >= int.MinValue and <= int.MaxValue
                    ? Literal((int)d, TypeSymbol.Int, conversion.Span)
                    : null;

            case ConversionKind.CharToInt when operand.Value is char c:
                return Literal((int)c, TypeSymbol.Int, conversion.Span);

            case ConversionKind.IntToChar when operand.Value is int i:
                return Literal((char)(ushort)i, TypeSymbol.Char, conversion.Span);

            default:
                return null;
        }
    }

    private static BoundLiteralExpression Literal(object value, TypeSymbol type, Diagnostics.SourceSpan span) =>
        new() { Value = value, Type = type, Span = span };
}
