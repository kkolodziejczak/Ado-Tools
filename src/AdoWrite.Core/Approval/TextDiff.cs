namespace AdoWrite.Approval;

/// <summary>
/// The lines an edit takes out and puts in, for the window: removed lines in red with <c>-</c>, added
/// lines in green with <c>+</c>, <see cref="Context"/> unchanged lines around each change, and longer
/// unchanged stretches folded into one line.
/// </summary>
public sealed class TextDiff
{
    /// <summary>Unchanged lines kept above and below each change.</summary>
    public const int Context = 2;

    /// <summary>Texts longer than this many lines are compared as one block, so a huge edit can't stall the window.</summary>
    private const int MaxLines = 2000;

    private readonly IReadOnlyList<(char Mark, string Line)> _edits;

    private TextDiff(int before, int after, IReadOnlyList<(char Mark, string Line)> edits)
    {
        BeforeLines = before;
        AfterLines = after;
        _edits = edits;
    }

    public int BeforeLines { get; }

    public int AfterLines { get; }

    public int Removed => _edits.Count(edit => edit.Mark == '-');

    public int Added => _edits.Count(edit => edit.Mark == '+');

    /// <summary>Runs of removed or added lines with no unchanged line between them.</summary>
    public int Changes => _edits.Where((edit, index) => edit.Mark != ' ' && (index == 0 || _edits[index - 1].Mark == ' ')).Count();

    public static TextDiff Of(string before, string after)
    {
        string[] old = Split(before);
        string[] now = Split(after);
        return new TextDiff(old.Length, now.Length, old.Length > MaxLines || now.Length > MaxLines ? Replaced(old, now) : Compare(old, now));
    }

    /// <summary>What the window says before the lines: how long the text was and is, and how many changes.</summary>
    public string Size(string label) =>
        $"{label}: {Count(BeforeLines)} before, {AfterLines} after · {Plural(Changes, "change")}";

    /// <summary>The counts the window repeats next to the code.</summary>
    public string Summary => $"{Plural(Changes, "change")}: {Plural(Removed, "line")} removed, {Added} added";

    /// <summary>The changed lines with their context, unchanged stretches folded.</summary>
    public IReadOnlyList<ScreenLine> Lines()
    {
        var lines = new List<ScreenLine>();
        int index = 0;
        while (index < _edits.Count)
        {
            if (_edits[index].Mark != ' ')
            {
                (char mark, string line) = _edits[index];
                lines.Add(new ScreenLine($"{mark} {line}", mark == '-' ? ScreenTone.Removed : ScreenTone.Added));
                index++;
                continue;
            }

            int end = index;
            while (end < _edits.Count && _edits[end].Mark == ' ')
            {
                end++;
            }

            // Context after the change before this stretch, and before the change after it.
            int keepAbove = index == 0 ? 0 : Context;
            int keepBelow = end == _edits.Count ? 0 : Context;
            if (end - index <= keepAbove + keepBelow + 1)
            {
                lines.AddRange(_edits.Skip(index).Take(end - index).Select(Unchanged));
            }
            else
            {
                lines.AddRange(_edits.Skip(index).Take(keepAbove).Select(Unchanged));
                lines.Add(new ScreenLine($"  … {Plural(end - index - keepAbove - keepBelow, "unchanged line")} …", ScreenTone.Dim));
                lines.AddRange(_edits.Skip(end - keepBelow).Take(keepBelow).Select(Unchanged));
            }

            index = end;
        }

        return lines;
    }

    private static ScreenLine Unchanged((char Mark, string Line) edit) => new($"  {edit.Line}");

    private static string Count(int lines) => Plural(lines, "line");

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string[] Split(string text) => text.Length == 0 ? [] : text.ReplaceLineEndings("\n").Split('\n');

    private static List<(char, string)> Replaced(string[] old, string[] now) =>
        [.. old.Select(line => ('-', line)), .. now.Select(line => ('+', line))];

    /// <summary>A longest common subsequence of lines; what is not in it was removed or added, removals first.</summary>
    private static List<(char, string)> Compare(string[] old, string[] now)
    {
        int[,] common = new int[old.Length + 1, now.Length + 1];
        for (int i = old.Length - 1; i >= 0; i--)
        {
            for (int j = now.Length - 1; j >= 0; j--)
            {
                common[i, j] = old[i] == now[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        var edits = new List<(char, string)>(old.Length + now.Length);
        int a = 0;
        int b = 0;
        while (a < old.Length || b < now.Length)
        {
            if (a < old.Length && b < now.Length && old[a] == now[b])
            {
                edits.Add((' ', old[a++]));
                b++;
            }
            else if (b == now.Length || (a < old.Length && common[a + 1, b] >= common[a, b + 1]))
            {
                edits.Add(('-', old[a++]));
            }
            else
            {
                edits.Add(('+', now[b++]));
            }
        }

        return edits;
    }
}
