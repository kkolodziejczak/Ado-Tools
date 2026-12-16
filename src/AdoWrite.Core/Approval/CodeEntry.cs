using System.Globalization;

namespace AdoWrite.Approval;

/// <summary>
/// What the person has typed toward the code that posts one write. Typing the code and pressing Enter
/// posts it; Esc and then Enter cancels it; every other key only edits the entry, so no single stray key
/// decides anything. A wrong code clears the entry and cancels nothing. Pure, so it is tested without a
/// console.
/// </summary>
/// <param name="Code">The two digits to type, made fresh for every write the window shows.</param>
/// <param name="Typed">The digits typed so far.</param>
/// <param name="Wrong">The last code typed that was not <paramref name="Code"/>, shown until the next digit.</param>
/// <param name="CancelArmed">Esc was pressed, so Enter now cancels.</param>
public sealed record CodeEntry(string Code, string Typed = "", string? Wrong = null, bool CancelArmed = false)
{
    /// <summary>A two-digit code from 10 to 99, so it never starts with a zero that could be left out.</summary>
    public static CodeEntry New(int code) =>
        code is >= 10 and <= 99
            ? new(code.ToString(CultureInfo.InvariantCulture))
            : throw new ArgumentOutOfRangeException(nameof(code), code, "The code has two digits, from 10 to 99.");

    /// <summary>The entry after <paramref name="key"/>, and the decision it makes: true posts, false cancels, null reads on.</summary>
    public (CodeEntry Next, bool? Decision) Press(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Enter && CancelArmed)
        {
            return (this, false);
        }

        if (key.Key == ConsoleKey.Escape)
        {
            return (this with { CancelArmed = true }, null);
        }

        CodeEntry next = this with { CancelArmed = false };
        if (DigitOf(key) is { } digit)
        {
            return (Typed.Length < Code.Length ? next with { Typed = Typed + digit, Wrong = null } : next, null);
        }

        return key.Key switch
        {
            ConsoleKey.Backspace when Typed.Length > 0 => (next with { Typed = Typed[..^1] }, null),
            ConsoleKey.Enter when Typed == Code => (next, true),
            ConsoleKey.Enter when Typed.Length > 0 => (next with { Typed = string.Empty, Wrong = Typed }, null),
            _ => (next, null)
        };
    }

    /// <summary>
    /// The digit a key types. When the console gives the character, only a digit character counts, so
    /// Shift+4 (<c>$</c>) is no 4; a console that gives none counts a number-row or keypad key pressed
    /// without Shift, Alt or Ctrl.
    /// </summary>
    private static char? DigitOf(ConsoleKeyInfo key)
    {
        if (key.KeyChar != '\0')
        {
            return char.IsAsciiDigit(key.KeyChar) ? key.KeyChar : null;
        }

        if (key.Modifiers != 0)
        {
            return null;
        }

        return key.Key switch
        {
            >= ConsoleKey.D0 and <= ConsoleKey.D9 => (char)('0' + (key.Key - ConsoleKey.D0)),
            >= ConsoleKey.NumPad0 and <= ConsoleKey.NumPad9 => (char)('0' + (key.Key - ConsoleKey.NumPad0)),
            _ => null
        };
    }
}
