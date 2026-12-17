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
            foreach (ScreenSpan span in line.Spans)
            {
                Write(span.Text, span.Tone);
            }

            // A removed or added line is a band across the window, so it reads as one block even when it wraps.
            int width = Math.Max(Console.WindowWidth, 1);
            if (line.Spans[^1].Tone is ScreenTone.Removed or ScreenTone.Added && line.Text.Length % width is > 0 and int used && used < width - 1)
            {
                // One column short of the edge, which would start a new row of its own.
                Write(new string(' ', width - 1 - used), line.Spans[^1].Tone);
            }

            Console.WriteLine();
        }
    }

    private static void Write(string text, ScreenTone tone)
    {
        if (tone is ScreenTone.Removed or ScreenTone.Added)
        {
            Console.BackgroundColor = tone == ScreenTone.Removed ? ConsoleColor.DarkRed : ConsoleColor.DarkGreen;
        }

        if (tone != ScreenTone.Normal)
        {
            Console.ForegroundColor = tone switch
            {
                ScreenTone.Dim => ConsoleColor.DarkGray,
                ScreenTone.Warning => ConsoleColor.Yellow,
                ScreenTone.Posted or ScreenTone.After => ConsoleColor.Green,
                ScreenTone.Code => ConsoleColor.Cyan,
                ScreenTone.Removed or ScreenTone.Added => ConsoleColor.White,
                _ => ConsoleColor.Red
            };
        }

        Console.Write(text);
        Console.ResetColor();
    }
}
