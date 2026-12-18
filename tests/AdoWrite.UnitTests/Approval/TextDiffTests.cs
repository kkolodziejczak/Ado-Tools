using AdoWrite.Approval;

namespace AdoWrite.UnitTests.Approval;

/// <summary>What the window shows of an edited text: the changed lines, two lines around each, the rest folded.</summary>
public sealed class TextDiffTests
{
    [Fact]
    public void AChangedLine_IsRemovedInRedAndAddedInGreen()
    {
        TextDiff diff = TextDiff.Of("Retry once.\nSee the tests.", "Retry three times.\nSee the tests.");

        Assert.Equal(["- Retry once.", "+ Retry three times.", "  See the tests."], Texts(diff));
        Assert.Equal(ScreenTone.Removed, diff.Lines()[0].Spans[0].Tone);
        Assert.Equal(ScreenTone.Added, diff.Lines()[1].Spans[0].Tone);
        Assert.Equal(ScreenTone.Normal, diff.Lines()[2].Spans[0].Tone);
    }

    [Fact]
    public void LongUnchangedStretches_AreFoldedAndTwoLinesAroundEachChangeStay()
    {
        string[] before = [.. Enumerable.Range(1, 20).Select(line => $"line {line}")];
        string[] after = [.. before];
        after[9] = "line 10, edited";
        after[17] = "line 18, edited";

        TextDiff diff = TextDiff.Of(string.Join('\n', before), string.Join('\n', after));

        Assert.Equal(
        [
            "  … 7 unchanged lines …",
            "  line 8",
            "  line 9",
            "- line 10",
            "+ line 10, edited",
            "  line 11",
            "  line 12",
            "  … 3 unchanged lines …",
            "  line 16",
            "  line 17",
            "- line 18",
            "+ line 18, edited",
            "  line 19",
            "  line 20"
        ], Texts(diff));
        Assert.Equal("Comment: 20 lines before, 20 after · 2 changes", diff.Size("Comment"));
        Assert.Equal("2 changes: 2 lines removed, 2 added", diff.Summary);
    }

    [Fact]
    public void AShortStretchBetweenChanges_IsShownWhole()
    {
        TextDiff diff = TextDiff.Of("a\nb\nc\nd\ne\nf\ng", "A\nb\nc\nd\ne\nf\nG");

        Assert.Equal(["- a", "+ A", "  b", "  c", "  d", "  e", "  f", "- g", "+ G"], Texts(diff));
    }

    [Fact]
    public void AnAddedLine_CountsAsOneChange()
    {
        TextDiff diff = TextDiff.Of("## Rollback\nNo migration.", "## Rollback\nSet the flag to false.\nNo migration.");

        Assert.Equal(["  ## Rollback", "+ Set the flag to false.", "  No migration."], Texts(diff));
        Assert.Equal("1 change: 0 lines removed, 1 added", diff.Summary);
    }

    private static string[] Texts(TextDiff diff) => [.. diff.Lines().Select(line => line.Text)];
}
