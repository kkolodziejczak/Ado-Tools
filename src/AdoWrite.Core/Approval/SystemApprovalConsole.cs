using System.Text;

namespace AdoWrite.Approval;

/// <summary>The real console. Keys come only from it: with redirected input it is not interactive.</summary>
public sealed class SystemApprovalConsole : IApprovalConsole
{
    public bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);

    public IReadOnlyList<ConsoleKey> DiscardTypedKeys()
    {
        var typed = new List<ConsoleKey>();
        while (Console.KeyAvailable)
        {
            typed.Add(Console.ReadKey(intercept: true).Key);
        }

        return typed;
    }

    public void Wait(TimeSpan duration) => Thread.Sleep(duration);

    public void Draw(IReadOnlyList<ScreenLine> lines)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "ado-write approval";
        Console.Clear();
        foreach (ScreenLine line in lines)
        {
            int accent = line.Accent is { Length: > 0 } part ? line.Text.IndexOf(part, StringComparison.Ordinal) : -1;
            if (accent < 0)
            {
                Write(line.Text, line.Tone);
            }
            else
            {
                Write(line.Text[..accent], line.Tone);
                Write(line.Accent!, line.AccentTone);
                Write(line.Text[(accent + line.Accent!.Length)..], line.Tone);
            }

            Console.WriteLine();
        }
    }

    private static void Write(string text, ScreenTone tone)
    {
        if (tone != ScreenTone.Normal)
        {
            Console.ForegroundColor = tone switch
            {
                ScreenTone.Dim => ConsoleColor.DarkGray,
                ScreenTone.Warning => ConsoleColor.Yellow,
                ScreenTone.Posted => ConsoleColor.Green,
                ScreenTone.Code => ConsoleColor.Cyan,
                _ => ConsoleColor.Red
            };
        }

        Console.Write(text);
        Console.ResetColor();
    }
}
