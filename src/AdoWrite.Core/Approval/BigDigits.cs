namespace AdoWrite.Approval;

/// <summary>
/// Digits three text rows tall, so the approval code is easy to read: each digit is a 3×5 pixel
/// pattern, two pixels high per row drawn with full and half blocks, and two characters per pixel wide.
/// </summary>
internal static class BigDigits
{
    private const int Height = 5;

    /// <summary>The pixels of each digit, top to bottom; <c>#</c> is lit.</summary>
    private static readonly string[][] Patterns =
    [
        ["###", "# #", "# #", "# #", "###"],
        ["  #", "  #", "  #", "  #", "  #"],
        ["###", "  #", "###", "#  ", "###"],
        ["###", "  #", "###", "  #", "###"],
        ["# #", "# #", "###", "  #", "  #"],
        ["###", "#  ", "###", "  #", "###"],
        ["###", "#  ", "###", "# #", "###"],
        ["###", "  #", "  #", "  #", "  #"],
        ["###", "# #", "###", "# #", "###"],
        ["###", "# #", "###", "  #", "###"]
    ];

    /// <summary>The three rows that draw <paramref name="digits"/>, with two spaces between digits.</summary>
    public static IReadOnlyList<string> Rows(string digits) =>
    [
        .. Enumerable.Range(0, (Height + 1) / 2)
            .Select(row => string.Join("  ", digits.Select(digit => Row(Patterns[digit - '0'], row))))
    ];

    /// <summary>One text row: the pixel rows <c>2·row</c> (upper half) and <c>2·row + 1</c> (lower half).</summary>
    private static string Row(string[] pattern, int row) =>
        string.Concat(Enumerable.Range(0, 3).Select(column =>
        {
            bool upper = Lit(pattern, 2 * row, column);
            bool lower = Lit(pattern, (2 * row) + 1, column);
            string pixel = (upper, lower) switch
            {
                (true, true) => "█",
                (true, false) => "▀",
                (false, true) => "▄",
                _ => " "
            };
            return pixel + pixel;
        }));

    private static bool Lit(string[] pattern, int pixelRow, int column) => pixelRow < Height && pattern[pixelRow][column] == '#';
}
