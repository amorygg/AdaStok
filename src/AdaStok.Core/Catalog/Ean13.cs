namespace AdaStok.Core.Catalog;

/// <summary>
/// Codes for labels printed by the business. They start with 20, a range reserved for use inside a shop,
/// so they never equal a manufacturer's code, and the first digit is never a zero that a scanner might drop.
/// </summary>
public static class Ean13
{
    private const string Prefix = "20";
    public const long MaxSequence = 9_999_999_999;

    private static readonly string[] Left = ["0001101", "0011001", "0010011", "0111101", "0100011", "0110001", "0101111", "0111011", "0110111", "0001011"];
    private static readonly string[] Parity = ["LLLLLL", "LLGLGG", "LLGGLG", "LLGGGL", "LGLLGG", "LGGLLG", "LGGGLL", "LGLGLG", "LGLGGL", "LGGLGL"];

    public static string FromSequence(long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sequence, MaxSequence);
        var digits = Prefix + sequence.ToString("D10");
        return digits + CheckDigit(digits);
    }

    public static long SequenceOf(string code) => long.Parse(code.AsSpan(Prefix.Length, 10));

    public static bool IsValid(string code) => code.Length == 13 && code.All(char.IsAsciiDigit) && code[12] == CheckDigit(code[..12]);

    /// <summary>95 modules, 1 for a bar and 0 for a space.</summary>
    public static string Bars(string code)
    {
        if (!IsValid(code)) throw new ArgumentException("Not an EAN-13 code.", nameof(code));
        var parity = Parity[code[0] - '0'];
        var left = string.Concat(Enumerable.Range(0, 6).Select(i => parity[i] == 'L' ? Left[code[i + 1] - '0'] : Reverse(Invert(Left[code[i + 1] - '0']))));
        var right = string.Concat(Enumerable.Range(7, 6).Select(i => Invert(Left[code[i] - '0'])));
        return $"101{left}01010{right}101";
    }

    private static char CheckDigit(string twelve) =>
        (char)('0' + (10 - twelve.Select((c, i) => (c - '0') * (i % 2 == 0 ? 1 : 3)).Sum() % 10) % 10);

    private static string Invert(string bits) => new([.. bits.Select(b => b == '0' ? '1' : '0')]);
    private static string Reverse(string bits) => new([.. bits.Reverse()]);
}
