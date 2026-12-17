using System.Text.Json;
using AdoWrite.Approval;

namespace AdoWrite.UnitTests.Approval;

/// <summary>How the window colours what a write changes: the value now in red, the new one in green.</summary>
public sealed class ApprovalPreviewTests
{
    [Fact]
    public void AStateChange_ShowsTheStateNowAsBeforeAndTheNewStateAsAfter()
    {
        ScreenLine state = Line(
            """{"results":[{"type":"Bug","workItemId":7,"title":"Drops files","previousState":"In Review","state":"Ready for Testing","changes":[{"field":"State","before":"In Review","after":"Ready for Testing"}]}]}""",
            "State:");

        Assert.Equal("State: In Review → Ready for Testing", state.Text);
        Assert.Equal(ScreenTone.Before, Tone(state, "In Review"));
        Assert.Equal(ScreenTone.After, Tone(state, "Ready for Testing"));
    }

    [Fact]
    public void AVoteChange_IsColouredLikeEveryOtherChange()
    {
        ScreenLine vote = Line("""{"results":[{"pullRequestId":42,"previousVote":"none","vote":"approve"}]}""", "Vote:");

        Assert.Equal(ScreenTone.Before, Tone(vote, "none"));
        Assert.Equal(ScreenTone.After, Tone(vote, "approve"));
    }

    [Fact]
    public void AnAutoComplete_WithoutACommitYet_StillShowsHowItMergesAndTheWarning()
    {
        using JsonDocument document = JsonDocument.Parse(
            """{"results":[{"pullRequestId":42,"pullRequestTitle":"T","status":"active","previousStatus":"active","sourceRefName":"refs/heads/f","targetRefName":"refs/heads/main","sourceCommitId":null,"mergeStrategy":"squash","deleteSourceBranch":true,"autoComplete":true}]}""");

        string[] texts = [.. ApprovalPreview.Lines(document.RootElement).Select(line => line.Text)];

        Assert.Contains("Merge strategy: squash", texts);
        Assert.Contains("Delete source branch: yes", texts);
        Assert.Contains(texts, text => text.StartsWith("Merges: the newest commit once every required review and build passes", StringComparison.Ordinal));
    }

    [Fact]
    public void AControlCharacterInAColouredPart_IsShownAsItsCode()
    {
        ScreenLine printed = new ScreenLine([new("State: "), new("Done\u001b[2J", ScreenTone.After)]).Printable();

        Assert.Equal("State: Done^[[2J", printed.Text);
        Assert.Equal(ScreenTone.After, printed.Spans[1].Tone);
    }

    private static ScreenLine Line(string envelope, string label)
    {
        using JsonDocument document = JsonDocument.Parse(envelope);
        return ApprovalPreview.Lines(document.RootElement).Single(line => line.Text.StartsWith(label, StringComparison.Ordinal));
    }

    private static ScreenTone Tone(ScreenLine line, string text) => line.Spans.Single(span => span.Text == text).Tone;
}
