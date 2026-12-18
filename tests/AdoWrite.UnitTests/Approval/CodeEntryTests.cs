namespace AdoWrite.UnitTests.Approval;

/// <summary>What each key does to the code entry, with keys as a real console reports them.</summary>
public sealed class CodeEntryTests
{
    [Fact]
    public void TheCodeTypedAsCharacters_ThenEnter_Posts()
    {
        Assert.True(Type(Key('4', ConsoleKey.D4), Key('7', ConsoleKey.D7), Key('\r', ConsoleKey.Enter)));
    }

    [Fact]
    public void ShiftedNumberKeys_AreNoDigits()
    {
        Assert.Null(Type(Key('$', ConsoleKey.D4, shift: true), Key('&', ConsoleKey.D7, shift: true), Key('\r', ConsoleKey.Enter)));
    }

    [Fact]
    public void AKeyWithoutACharacter_CountsOnlyWithoutModifiers()
    {
        Assert.True(Type(Key('\0', ConsoleKey.NumPad4), Key('\0', ConsoleKey.NumPad7), Key('\r', ConsoleKey.Enter)));
        Assert.Null(Type(Key('\0', ConsoleKey.D4, control: true), Key('\0', ConsoleKey.D7, control: true), Key('\r', ConsoleKey.Enter)));
    }

    [Fact]
    public void EscThenEnter_Cancels_ButEscThenAnotherKeyGoesBack()
    {
        Assert.False(Type(Key('\u001b', ConsoleKey.Escape), Key('\r', ConsoleKey.Enter)));
        Assert.True(Type(Key('\u001b', ConsoleKey.Escape), Key('4', ConsoleKey.D4), Key('7', ConsoleKey.D7), Key('\r', ConsoleKey.Enter)));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(100)]
    public void ACodeHasTwoDigits(int code)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CodeEntry.New(code));
    }

    /// <summary>The decision the keys make toward code 47: true posts, false cancels, null none yet.</summary>
    private static bool? Type(params ConsoleKeyInfo[] keys)
    {
        CodeEntry entry = CodeEntry.New(47);
        foreach (ConsoleKeyInfo key in keys)
        {
            (entry, bool? decision) = entry.Press(key);
            if (decision is not null)
            {
                return decision;
            }
        }

        return null;
    }

    private static ConsoleKeyInfo Key(char character, ConsoleKey key, bool shift = false, bool control = false) =>
        new(character, key, shift, alt: false, control);
}
