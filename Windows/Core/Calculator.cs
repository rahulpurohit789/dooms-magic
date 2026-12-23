using System.Globalization;
using System.Numerics;

namespace DoomsMagic;

/// Whole-number arithmetic with the usual precedence. The Windows half in Calculator.cs
/// presses the same keys in the Calculator app.
static partial class Calculator
{
    public static string Evaluate(string input)
    {
        string expression = Tools.Expression(input);
        return $"{expression} = {Format(Value(expression))}";
    }

    /// The value of whole numbers joined by + - * /, computed the way Foundation's Decimal does on the Mac:
    /// 38 significant digits, rounded half away from zero after each step.
    internal static Number Value(string expression)
    {
        var values = Regex.Split(expression, "[^0-9]").Where(digits => digits.Length > 0)
            .Select(digits => Number.Parse(digits)).ToList();
        if (values.Count == 0) throw new UserIssue("Enter a calculation.");
        Number term = values[0], total = Number.Zero;
        var operators = expression.Where(c => !char.IsDigit(c)).ToList();
        for (int i = 0; i < operators.Count && i + 1 < values.Count; i++)
        {
            var value = values[i + 1];
            switch (operators[i])
            {
                case '*': term = term * value; break;
                case '/':
                    if (value.IsZero) throw new UserIssue("Cannot divide by zero.");
                    term = term / value;
                    break;
                default:
                    total = total + term;
                    term = operators[i] == '-' ? -value : value;
                    break;
            }
        }
        return total + term;
    }

    /// Writes a value as the Mac prints a Decimal: plain digits, no trailing zeros.
    internal static string Format(Number value) => value.ToString();

    /// A decimal number of at most 38 significant digits: Mantissa × 10^Exponent.
    internal readonly record struct Number(BigInteger Mantissa, int Exponent)
    {
        const int Digits = 38;
        static readonly BigInteger Limit = BigInteger.Pow(10, Digits);
        public static readonly Number Zero = new(BigInteger.Zero, 0);
        public bool IsZero => Mantissa.IsZero;

        public static Number Parse(string digits) =>
            Rounded(BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture), 0);

        public static Number operator -(Number value) => new(-value.Mantissa, value.Exponent);

        public static Number operator +(Number a, Number b)
        {
            int exponent = Math.Min(a.Exponent, b.Exponent);
            return Rounded(a.Mantissa * BigInteger.Pow(10, a.Exponent - exponent)
                + b.Mantissa * BigInteger.Pow(10, b.Exponent - exponent), exponent);
        }

        public static Number operator *(Number a, Number b) => Rounded(a.Mantissa * b.Mantissa, a.Exponent + b.Exponent);

        public static Number operator /(Number a, Number b)
        {
            // Enough digits for the rounding, plus one sticky digit that records any remainder.
            int shift = Digits + 2 + Length(b.Mantissa) - Length(a.Mantissa);
            if (shift < 0) shift = 0;
            var quotient = BigInteger.DivRem(a.Mantissa * BigInteger.Pow(10, shift), b.Mantissa, out var remainder);
            var mantissa = quotient * 10 + (remainder.IsZero ? 0 : a.Mantissa.Sign * b.Mantissa.Sign);
            return Rounded(mantissa, a.Exponent - b.Exponent - shift - 1);
        }

        static int Length(BigInteger value) => value.IsZero ? 1 : BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture).Length;

        static Number Rounded(BigInteger mantissa, int exponent)
        {
            while (BigInteger.Abs(mantissa) >= Limit)
            {
                int drop = Length(mantissa) - Digits;
                var scale = BigInteger.Pow(10, drop);
                var kept = BigInteger.DivRem(mantissa, scale, out var rest);
                if (BigInteger.Abs(rest) * 2 >= scale) kept += mantissa.Sign;
                (mantissa, exponent) = (kept, exponent + drop);
            }
            if (mantissa.IsZero) return Zero;
            while (mantissa % 10 == 0) (mantissa, exponent) = (mantissa / 10, exponent + 1);
            return new(mantissa, exponent);
        }

        public override string ToString()
        {
            string sign = Mantissa.Sign < 0 ? "-" : "";
            string digits = BigInteger.Abs(Mantissa).ToString(CultureInfo.InvariantCulture);
            if (Exponent >= 0) return sign + digits + new string('0', Exponent);
            int point = digits.Length + Exponent;
            return point > 0 ? sign + digits[..point] + "." + digits[point..] : sign + "0." + new string('0', -point) + digits;
        }
    }
}
